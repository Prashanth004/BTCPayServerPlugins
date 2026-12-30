using System.Net;
using BTCPayServer.Plugins.Bringin.Core;
using Xunit;

namespace BTCPayServer.Plugins.Bringin.Tests;

public class EngineTests
{
    private readonly FakeStore _store = new();
    private readonly FakePayouts _payouts = new();
    private readonly FakeBringin _bringin = new();
    private DateTimeOffset _now = new(2027, 1, 10, 12, 0, 0, TimeSpan.Zero);
    private ForwardPlanner.Rules? _rules = new(0m);

    public EngineTests()
    {
        _store.Clock = _bringin.Clock = () => _now;
    }

    // A new engine each time, as after a restart: it keeps nothing in memory.
    private Task<StoreReport> Run()
    {
        _store.Server = _payouts.Server = new CancellationTokenSource();
        return new ForwardEngine(_store, _payouts, () => _now).Run(new StoreConfig("shop", "Web shop",
            new BringinApi(new HttpClient(_bringin) { BaseAddress = new Uri("https://bringin.test") }, "k"), _rules, "wallet"),
            _store.Server.Token);
    }

    private Task<StoreReport> RunLater(double minutes = 1)
    {
        _now = _now.AddMinutes(minutes);
        return Run();
    }

    private Task Stop() => new ForwardEngine(_store, _payouts, () => _now).Stop(new StoreConfig("shop", "Web shop",
        new BringinApi(new HttpClient(_bringin) { BaseAddress = new Uri("https://bringin.test") }, "k"), null, null));

    private void OnlyOnchain()
    {
        _payouts.Wallets.Clear();
        _payouts.Wallets[Method.Onchain] = 100_000_000;
    }

    private Forward Only => Assert.Single(_store.Forwards);

    /// <summary>What must hold whatever happens: no payment in two forwards, no more paid than came in.</summary>
    private void NothingTwice()
    {
        var paid = _payouts.All.Where(p => p.Progress is not PayoutProgress.Cancelled).ToList();
        Assert.Equal(paid.Count, paid.Select(p => p.ForwardId).Distinct().Count());
        foreach (var payout in paid)
        {
            var covered = _store.Credits.Values.Where(c => c.Forward == payout.ForwardId).Sum(c => c.Credit.AmountSats);
            Assert.True(payout.Sats <= covered, $"{payout.Sats} sats paid for {covered} received");
        }
    }

    [Fact]
    public async Task Threshold0_every_payment_becomes_euros()
    {
        _store.Add("a", 50_000);
        await Run();
        Assert.Equal(ForwardState.Sending, Only.State);
        Assert.Equal(49_500, Assert.Single(_payouts.All).Sats);
        _payouts.All[0].Progress = PayoutProgress.InProgress;
        await Run();
        Assert.Equal(ForwardState.Sending, Only.State);
        _payouts.All[0].Progress = PayoutProgress.Paid;
        await Run();
        Assert.Equal(ForwardState.Sent, Only.State);
        (_bringin.DepositStatus, _bringin.Euros) = ("converted", "49.12");
        await RunLater();
        Assert.Equal((ForwardState.Converted, "49.12"), (Only.State, Only.Euros));
        await RunLater();
        Assert.Single(_payouts.All);
        NothingTwice();
    }

    [Fact]
    public async Task Waits_for_the_threshold_and_then_sends_all_of_it()
    {
        _rules = new(100m);
        _store.Add("a", 60_000);
        var report = await Run();
        Assert.Empty(_store.Forwards);
        Assert.Equal(60_000, report.WaitingSats);
        _store.Add("b", 40_000);
        await Run();
        Assert.Equal(99_000, Only.AmountSats);
        Assert.All(_store.Credits.Values, c => Assert.Equal(Only.Id, c.Forward));
    }

    [Fact]
    public async Task Forward_now_does_not_wait_for_the_threshold()
    {
        _rules = new(500m, Now: true);
        _store.Add("a", 60_000);
        await Run();
        Assert.Equal(ForwardState.Sending, Only.State);
    }

    [Fact]
    public async Task Groups_whole_payments_up_to_950_euros_and_never_splits_one()
    {
        _store.Add("a", 600_000, minutesAgo: 3);
        _store.Add("b", 600_000, minutesAgo: 2);
        _store.Add("c", 300_000, minutesAgo: 1);
        _store.Add("large", 2_000_000);
        var report = await Run();
        Assert.Equal(new long[] { 891_000, 594_000 }, _store.Forwards.Select(f => f.AmountSats));
        Assert.Null(_store.Credits["large"].Forward);
        Assert.Contains("stays in your Lightning wallet", report.Problem);
        NothingTwice();
    }

    [Fact]
    public async Task Wherever_the_server_stops_the_payment_goes_out_once()
    {
        for (var stop = 1; stop <= 6; stop++)
        {
            var test = new EngineTests();
            test._store.Add("a", 50_000);
            test._store.CrashAfter = stop;
            for (var round = 0; round < 6; round++)
            {
                try { await test.RunLater(); }
                catch (ServerStopped) { }
                foreach (var payout in test._payouts.All)
                    payout.Progress = PayoutProgress.Paid;
                test._bringin.DepositStatus = "converted";
            }
            Assert.Equal(ForwardState.Converted, test.Only.State);
            Assert.Single(test._payouts.All);
            Assert.Equal(1, test._bringin.Invoices);
        }
    }

    [Fact]
    public async Task Stopping_between_creating_a_payout_and_saving_it_makes_no_second_one()
    {
        _store.Add("a", 50_000);
        _payouts.CrashAfterCreate = true;
        await Assert.ThrowsAsync<ServerStopped>(Run);
        Assert.Equal(ForwardState.Created, Only.State);
        await Run();
        Assert.Equal((ForwardState.Sending, "payout_0"), (Only.State, Only.PayoutId));
        Assert.Single(_payouts.All);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.BadGateway, "<html>proxy</html>")]
    [InlineData(HttpStatusCode.TooManyRequests, """{"errorCode":"429","errorMessage":"Too many requests."}""")]
    [InlineData(HttpStatusCode.Conflict, """{"errorCode":"1374","errorMessage":"x","errorDetails":{"reason":"in_progress"}}""")]
    public async Task Bringin_is_away_and_the_same_request_is_repeated_later(HttpStatusCode status, string body)
    {
        _store.Add("a", 50_000);
        _store.CrashAfter = 1;
        await Assert.ThrowsAsync<ServerStopped>(Run);
        _bringin.Answer = (status, body);
        var report = await Run();
        Assert.NotNull(report.Problem);
        Assert.Equal(ForwardState.Planned, Only.State);
        _bringin.Answer = null;
        await Run();
        Assert.Equal(ForwardState.Sending, Only.State);
        Assert.Equal(Only.Id, Assert.Single(_bringin.Deposits).Key);
    }

    [Theory]
    [InlineData("1382", "This API key does not work from this IP address.")]
    [InlineData("1382", "This API key has expired.")]
    public async Task A_refused_key_stops_everything_and_loses_nothing(string code, string message)
    {
        _store.Add("a", 50_000);
        _bringin.Answer = (HttpStatusCode.Forbidden, $$$"""{"errorCode":"{{{code}}}","errorMessage":"{{{message}}}","errorDetails":{"reason":"X"}}""");
        Assert.Equal(new StoreReport(message, 50_000), await Run());
        Assert.Empty(_store.Forwards);
        _bringin.Answer = null;
        await Run();
        Assert.Equal(ForwardState.Sending, Only.State);
    }

    [Fact]
    public async Task An_expired_invoice_is_cancelled_and_replaced()
    {
        _store.Add("a", 50_000);
        await Run();
        await RunLater(16);
        Assert.Equal(PayoutProgress.Cancelled, _payouts.All[0].Progress);
        Assert.Equal(ForwardState.Sending, Only.State); // One that was just paid may still arrive.
        await RunLater(3);
        Assert.Equal(ForwardState.Released, _store.Forwards[0].State);
        Assert.Single(_store.Forwards); // Not at once: something is wrong with the wallet.
        _now = _now.AddMinutes(6);
        await Run();
        Assert.Equal(2, _store.Forwards.Count);
        Assert.Equal(ForwardState.Sending, _store.Forwards[1].State);
        NothingTwice();
    }

    [Fact]
    public async Task A_payment_in_flight_is_never_replaced_even_long_after_the_invoice_expired()
    {
        _store.Add("a", 50_000);
        await Run();
        _payouts.All[0].Progress = PayoutProgress.InProgress;
        _now = _now.AddDays(2);
        _bringin.DepositStatus = "expired";
        await Run();
        Assert.Equal(ForwardState.Sending, Only.State);
        _payouts.All[0].Progress = PayoutProgress.Paid;
        await Run();
        Assert.Equal(ForwardState.Sent, Only.State);
        await Run();
        Assert.Single(_store.Forwards);
    }

    [Fact]
    public async Task A_payout_that_cannot_be_cancelled_keeps_its_payments()
    {
        _store.Add("a", 50_000);
        await Run();
        _payouts.CancelWorks = false;
        _now = _now.AddHours(1);
        await Run();
        Assert.Equal(ForwardState.Sending, Only.State);
    }

    [Fact]
    public async Task A_payout_that_disappeared_is_not_sent_again()
    {
        _store.Add("a", 50_000);
        await Run();
        _payouts.All.Clear();
        _now = _now.AddHours(3);
        await Run();
        await Run();
        Assert.Equal(ForwardState.Sending, Only.State);
        Assert.Contains("not found", Only.Error);
        Assert.Empty(_payouts.All);
    }

    [Fact]
    public async Task After_failures_it_waits_longer_each_time()
    {
        _store.Add("a", 50_000);
        var tries = new List<double>();
        for (var minute = 0; minute < 180; minute++)
        {
            var before = _payouts.All.Count;
            var report = await Run();
            if (_payouts.All.Count > before)
            {
                tries.Add(minute);
                _payouts.All[^1].Progress = PayoutProgress.Cancelled;
            }
            if (tries.Count >= 4 && _payouts.All.Count == before && report.WaitingSats > 0)
                Assert.Contains("failed", report.Problem);
            _now = _now.AddMinutes(1);
        }
        Assert.InRange(tries.Count, 4, 7);
        NothingTwice();
    }

    [Fact]
    public async Task Another_amount_than_ordered_is_never_paid()
    {
        _store.Add("a", 50_000);
        _bringin.WrongAmount = 5_000_000;
        await Run();
        Assert.Equal(ForwardState.Released, Only.State);
        Assert.Empty(_payouts.All);
    }

    [Fact]
    public async Task Without_auto_swap_nothing_leaves_the_wallet()
    {
        _store.Add("a", 50_000);
        _bringin.AutoSwap = false;
        Assert.Contains("Turn on auto-swap", (await Run()).Problem);
        Assert.Empty(_store.Forwards);
    }

    [Fact]
    public async Task Without_a_wallet_that_can_send_nothing_is_ordered()
    {
        _store.Add("a", 50_000);
        _payouts.Wallets.Clear();
        Assert.Contains("Add a Lightning node or a hot wallet", (await Run()).Problem);
        Assert.Empty(_store.Forwards);
        // Also when it changes after planning.
        _payouts.Wallets[Method.Lightning] = 100_000_000;
        _store.CrashAfter = 2;
        await Assert.ThrowsAsync<ServerStopped>(Run);
        _payouts.Wallets.Clear();
        await Run();
        Assert.Empty(_payouts.All);
    }

    [Fact]
    public async Task Each_wallet_sends_only_what_came_into_it()
    {
        _payouts.Wallets[Method.Onchain] = 100_000_000;
        _rules = new(2m);
        _store.Add("light", 50_000);
        _store.Add("chain", 2_100, Method.Onchain);
        await Run();
        Assert.Equal(new[] { (Method.Lightning, 49_500L), (Method.Onchain, 2_079L) }, _store.Forwards.Select(f => (f.Method, f.AmountSats)));
        NothingTwice();
    }

    [Fact]
    public async Task The_network_fee_comes_out_of_small_onchain_payments()
    {
        _payouts.Fee = 1_000;
        _payouts.Wallets.Clear();
        _payouts.Wallets[Method.Onchain] = 2_500;
        _store.Add("a", 2_500, Method.Onchain);
        // 1,500 sats would be left, less than Bringin takes. It waits for more.
        await Run();
        Assert.Empty(_store.Forwards);
        _payouts.Wallets[Method.Onchain] = 12_500;
        _store.Add("b", 10_000, Method.Onchain);
        await Run();
        Assert.Equal(11_500, Only.AmountSats);
        // With enough in the wallet the usual 99% goes.
        var test = new EngineTests();
        (test._payouts.Fee, test._payouts.Wallets[Method.Onchain]) = (1_000, 100_000);
        test._store.Add("a", 2_500, Method.Onchain);
        await test.Run();
        Assert.Equal(2_475, test.Only.AmountSats);
        NothingTwice();
    }

    [Fact]
    public async Task The_threshold_counts_for_each_wallet()
    {
        _payouts.Wallets[Method.Onchain] = 100_000_000;
        _rules = new(1_200m);
        _store.Add("chain", 1_300_000, Method.Onchain);
        _store.Add("light", 700_000);
        await Run();
        Assert.Equal((Method.Onchain, 1_287_000L), (Only.Method, Only.AmountSats));
    }

    [Fact]
    public async Task Says_why_nothing_goes()
    {
        _store.Add("a", 50_000, minutesAgo: 1);
        _store.Add("b", 50_000);
        _payouts.Wallets[Method.Lightning] = 60_000;
        await Run();
        Assert.Equal(49_500, Only.AmountSats);
        _payouts.All[0].Progress = PayoutProgress.Paid;
        _payouts.Wallets[Method.Lightning] = 10_000;
        await Run();
        Assert.Contains("holds less than what is waiting", (await Run()).Problem);

        var test = new EngineTests { _rules = new(100m) };
        test._store.Add("small", 500);
        Assert.Null((await test.Run()).Problem);
        test._rules = new(100m, Now: true);
        Assert.Contains("too little to convert", (await test.Run()).Problem);

        // A wallet that was added after the settings were saved.
        test = new EngineTests();
        test._store.Add("a", 50_000);
        test._payouts.Wallets.Clear();
        test._payouts.New.Add(Method.Lightning);
        Assert.Contains("Save the settings again", (await test.Run()).Problem);
    }

    [Fact]
    public async Task What_came_into_a_wallet_that_cannot_send_is_not_paid_by_the_other_one()
    {
        _store.Add("cold", 100_000, Method.Onchain);
        var report = await Run();
        Assert.Equal(100_000, report.WaitingSats);
        Assert.Contains("hot wallet", report.Problem);
        Assert.Empty(_store.Forwards);
        _store.Add("a", 50_000);
        report = await Run();
        Assert.Equal(49_500, Only.AmountSats);
        Assert.Equal(100_000, report.WaitingSats);
    }

    [Fact]
    public async Task A_node_that_does_not_answer_does_not_hold_up_the_other_wallet()
    {
        _payouts.Wallets[Method.Onchain] = 100_000_000;
        _payouts.Silent = Method.Lightning;
        _store.Add("chain", 2_000_000, Method.Onchain);
        Assert.Contains("doesn't answer", (await Run()).Problem);
        Assert.Equal(Method.Onchain, Only.Method);
    }

    [Fact]
    public async Task Once_the_threshold_is_reached_all_of_it_goes()
    {
        _rules = new ForwardPlanner.Rules(1_500m);
        for (var i = 0; i < 4; i++)
            _store.Add("p" + i, 400_000);
        await Run();
        Assert.Equal(1_584_000, _store.Forwards.Sum(f => f.AmountSats));
    }

    [Fact]
    public async Task Switched_off_a_payout_that_still_waits_is_cancelled()
    {
        _store.Add("a", 50_000);
        await Run();
        _rules = null;
        await Run();
        Assert.Equal(ForwardState.Released, Only.State);
        Assert.Equal(PayoutProgress.Cancelled, _payouts.All[0].Progress);
        NothingTwice();
    }

    [Fact]
    public async Task Switched_off_a_planned_forward_is_dropped()
    {
        _store.Add("a", 50_000);
        _store.CrashAfter = 1;
        await Assert.ThrowsAsync<ServerStopped>(Run);
        _rules = null;
        await Run();
        Assert.Equal(ForwardState.Released, Only.State);
        Assert.Empty(_payouts.All);
    }

    [Fact]
    public async Task Onchain_one_at_a_time_and_with_its_transaction()
    {
        OnlyOnchain();
        // As much as Bringin asks for.
        _bringin.OnchainMinimum = 950;
        _store.Add("a", 900_000, Method.Onchain);
        await Run();
        Assert.Empty(_store.Forwards);
        _store.Add("b", 100_000, Method.Onchain);
        await Run();
        Assert.Equal(990_000, Only.AmountSats);
        _store.Add("c", 2_000_000, Method.Onchain);
        await Run();
        Assert.Single(_store.Forwards);
        (_payouts.All[0].Progress, _payouts.All[0].Txid) = (PayoutProgress.InProgress, new string('a', 64));
        await Run();
        Assert.Contains("POST deposits/deposit_1/transaction", _bringin.Calls);
        Assert.Equal(new string('a', 64), Only.Txid);
        _payouts.All[0].Progress = PayoutProgress.Paid;
        await Run();
        Assert.Equal(2, _store.Forwards.Count);
        NothingTwice();
    }

    [Fact]
    public async Task A_held_deposit_is_shown_and_does_not_stop_the_shop()
    {
        _store.Add("a", 50_000);
        await Run();
        _payouts.All[0].Progress = PayoutProgress.Paid;
        await Run();
        _bringin.DepositStatus = "on_hold";
        await RunLater();
        Assert.Equal(ForwardState.Sent, Only.State);
        Assert.Contains("On hold", Only.Error);
        _store.Add("b", 30_000);
        await Run();
        Assert.Equal(2, _payouts.All.Count);
    }

    [Fact]
    public async Task Disconnecting_cancels_what_has_not_been_paid()
    {
        _store.Add("a", 50_000);
        await Run();
        await Stop();
        Assert.Equal(ForwardState.Released, Only.State);
        Assert.Equal(PayoutProgress.Cancelled, Assert.Single(_payouts.All).Progress);
    }

    [Fact]
    public async Task Disconnecting_lets_a_payment_under_way_arrive()
    {
        _store.Add("a", 50_000);
        await Run();
        _payouts.All[0].Progress = PayoutProgress.InProgress;
        await Stop();
        Assert.Equal(ForwardState.Sending, Only.State);
        Assert.Empty(await _store.GetWaiting("shop"));
    }

    [Fact]
    public async Task A_payment_made_with_an_earlier_key_does_not_disturb_the_new_connection()
    {
        _store.Add("a", 50_000);
        await Run();
        _payouts.All[0].Progress = PayoutProgress.Paid;
        await Run();
        _bringin.UnknownDeposits = true;
        var report = await RunLater();
        Assert.Equal(ForwardState.Sent, Only.State);
        Assert.Contains("another API key", Only.Error);
        Assert.Null(report.Problem);
        _store.Add("b", 50_000);
        await Run();
        Assert.Equal(2, _payouts.All.Count);
        NothingTwice();
    }

    [Fact]
    public async Task A_payment_that_arrived_is_never_sent_again_whatever_BTCPay_says()
    {
        // Paid by hand and then cancelled, or marked as unpaid after a crash of the node.
        foreach (var progress in new[] { PayoutProgress.Cancelled, PayoutProgress.Waiting })
        {
            var test = new EngineTests();
            test._store.Add("a", 50_000);
            await test.Run();
            test._payouts.All[0].Progress = progress;
            test._bringin.DepositStatus = "received";
            await test.RunLater(20);
            Assert.Equal(ForwardState.Sent, test.Only.State);
            await test.RunLater(20);
            Assert.Single(test._payouts.All);
        }
    }

    [Fact]
    public async Task Nothing_is_released_while_Bringin_cannot_say_whether_it_arrived()
    {
        _store.Add("a", 50_000);
        await Run();
        _payouts.All[0].Progress = PayoutProgress.Cancelled;
        _bringin.Answer = (HttpStatusCode.BadGateway, "");
        await RunLater();
        Assert.Equal(ForwardState.Sending, Only.State);
        _bringin.Answer = null;
        await RunLater();
        Assert.Equal(ForwardState.Released, _store.Forwards[0].State);
    }

    [Fact]
    public async Task Payments_that_hang_on_the_node_are_shown_and_do_not_stop_new_ones()
    {
        for (var i = 0; i < 5; i++)
        {
            _store.Add("old" + i, 50_000);
            await Run();
            _payouts.All[i].Progress = PayoutProgress.InProgress;
        }
        Assert.Equal(5, _payouts.All.Count);
        _store.Add("new", 50_000);
        await Run();
        Assert.Equal(5, _payouts.All.Count);
        var report = await RunLater(60);
        Assert.Equal(6, _payouts.All.Count);
        Assert.Contains("still pending on your node", report.Problem);
        _bringin.DepositStatus = "converted";
        report = await RunLater();
        Assert.Null(report.Problem);
        Assert.Equal(6, _payouts.All.Count);
        NothingTwice();
    }

    [Fact]
    public async Task An_onchain_payment_that_does_not_go_out_is_shown_and_tried_again_after_a_day()
    {
        OnlyOnchain();
        _store.Add("a", 1_000_000, Method.Onchain);
        Assert.Null((await Run()).Problem);
        Assert.Contains("enough Bitcoin", (await RunLater(121)).Problem);
        Assert.Equal(ForwardState.Sending, Only.State);
        await RunLater(24 * 60);
        Assert.Equal(ForwardState.Released, _store.Forwards[0].State);
        Assert.Equal(PayoutProgress.Cancelled, _payouts.All[0].Progress);
        await RunLater(6);
        Assert.Equal(ForwardState.Sending, _store.Forwards[1].State);
        NothingTwice();
    }

    [Fact]
    public async Task Trouble_with_onchain_does_not_stop_Lightning()
    {
        _payouts.Wallets[Method.Onchain] = 100_000_000;
        _payouts.Broken = Method.Onchain;
        _store.Add("a", 1_000_000, Method.Onchain);
        await Run();
        _store.Add("b", 50_000);
        var report = await Run();
        Assert.Contains("Something went wrong", report.Problem);
        Assert.Equal(50_000 * 99 / 100, Assert.Single(_payouts.All).Sats);
        // And the other way round.
        var test = new EngineTests();
        test._payouts.Wallets[Method.Onchain] = 100_000_000;
        test._payouts.Broken = Method.Lightning;
        test._store.Add("a", 50_000);
        test._store.Add("b", 1_000_000, Method.Onchain);
        await test.Run();
        Assert.Equal(990_000, Assert.Single(test._payouts.All).Sats);
    }

    [Fact]
    public async Task While_Bringin_is_away_it_is_asked_once_a_round()
    {
        for (var i = 0; i < 5; i++)
        {
            _store.Add("p" + i, 50_000);
            await Run();
            _payouts.All[i].Progress = PayoutProgress.Paid;
            await Run();
        }
        _bringin.Answer = (HttpStatusCode.TooManyRequests, """{"errorMessage":"Too many requests."}""");
        _bringin.Calls.Clear();
        await RunLater();
        Assert.Single(_bringin.Calls);
    }

    [Fact]
    public async Task A_deposit_is_asked_about_once_a_minute_however_often_the_shop_sells()
    {
        _store.Add("a", 50_000);
        await Run();
        _payouts.All[0].Progress = PayoutProgress.Paid;
        await Run();
        _bringin.Calls.Clear();
        for (var i = 0; i < 10; i++)
            await RunLater(0.1);
        Assert.Equal(1, _bringin.Calls.Count(c => c.StartsWith("GET deposits/")));
    }

    [Fact]
    public async Task Switched_off_before_the_payout_exists_nothing_is_paid()
    {
        _store.Add("a", 50_000);
        _store.CrashAfter = 2;
        await Assert.ThrowsAsync<ServerStopped>(Run);
        Assert.Equal(ForwardState.Created, Only.State);
        _rules = null;
        await Run();
        Assert.Equal(ForwardState.Released, Only.State);
        Assert.Empty(_payouts.All);
    }

    [Fact]
    public async Task An_onchain_payment_from_another_wallet_is_not_paid_again()
    {
        OnlyOnchain();
        _store.Add("a", 1_000_000, Method.Onchain);
        await Run();
        // BTCPay saw it arrive, but does not call its own payout paid.
        _payouts.All[0].Txid = new string('b', 64);
        await RunLater();
        Assert.Equal((ForwardState.Sent, new string('b', 64)), (Only.State, Only.Txid));
        Assert.Equal(PayoutProgress.Cancelled, _payouts.All[0].Progress);
        await RunLater(24 * 60);
        Assert.Single(_payouts.All);
    }

    [Fact]
    public async Task A_transaction_is_remembered_even_when_Bringin_is_away_and_BTCPay_forgets_it()
    {
        OnlyOnchain();
        _store.Add("a", 1_000_000, Method.Onchain);
        await Run();
        (_payouts.All[0].Progress, _payouts.All[0].Txid) = (PayoutProgress.InProgress, new string('c', 64));
        _bringin.Answer = (HttpStatusCode.ServiceUnavailable, "");
        await RunLater();
        (_payouts.All[0].Progress, _payouts.All[0].Txid) = (PayoutProgress.Cancelled, null);
        _bringin.Answer = null;
        _bringin.Calls.Clear();
        await RunLater();
        Assert.Contains("POST deposits/deposit_1/transaction", _bringin.Calls);
        Assert.Equal(ForwardState.Sent, Only.State);
        await RunLater(60);
        Assert.Single(_payouts.All);
    }

    [Theory]
    [InlineData("<html>Not found</html>")]
    [InlineData("""{"errorCode":"404","errorMessage":"Not found"}""")]
    public async Task A_404_of_a_proxy_or_of_an_API_that_is_off_loses_no_payment(string body)
    {
        _store.Add("a", 50_000);
        await Run();
        _payouts.All[0].Progress = PayoutProgress.Cancelled;
        _bringin.Answer = (HttpStatusCode.NotFound, body);
        Assert.NotNull((await RunLater()).Problem);
        Assert.Equal(ForwardState.Sending, Only.State);
        _bringin.Answer = null;
        await RunLater();
        Assert.Equal(ForwardState.Released, _store.Forwards[0].State);
    }

    [Fact]
    public async Task What_came_in_while_it_was_off_stays_in_the_wallet()
    {
        _store.Add("before", 50_000, minutesAgo: 10);
        _rules = new(0m, Since: _now);
        Assert.Equal(0, (await Run()).WaitingSats);
        Assert.Empty(_payouts.All);
        _now = _now.AddMinutes(1);
        _store.Add("after", 30_000);
        await Run();
        Assert.Equal(29_700, Assert.Single(_payouts.All).Sats);
    }

    [Fact]
    public async Task A_transfer_that_cannot_start_says_why_and_ends_after_a_day()
    {
        OnlyOnchain();
        _store.Add("a", 1_000_000, Method.Onchain);
        _store.CrashAfter = 2;
        await Assert.ThrowsAsync<ServerStopped>(Run);
        _payouts.Wallets.Clear();
        Assert.Contains("hot wallet", (await RunLater()).Problem);
        await RunLater(25 * 60);
        Assert.Equal(ForwardState.Released, Only.State);
        Assert.Empty(_payouts.All);
    }

    [Fact]
    public async Task Paid_according_to_BTCPay_but_never_arrived_is_shown()
    {
        _store.Add("a", 50_000);
        await Run();
        _payouts.All[0].Progress = PayoutProgress.Paid;
        await Run();
        _bringin.DepositStatus = "expired";
        await RunLater();
        Assert.Contains("has not arrived at Bringin", (await RunLater(7 * 60)).Problem);
        Assert.Single(_payouts.All);
    }
}
