using System.Net;
using System.Text;
using BTCPayServer.Plugins.Bringin.Core;

namespace BTCPayServer.Plugins.Bringin.Tests;

/// <summary>The rules of ForwardStore, in memory.</summary>
public class FakeStore : IForwardStore
{
    public readonly Dictionary<string, (Credit Credit, string? Forward)> Credits = new();
    public readonly List<Forward> Forwards = new();
    public Func<DateTimeOffset> Clock = () => DateTimeOffset.UtcNow;
    /// <summary>Stops the "server" right after this many saves.</summary>
    public int? CrashAfter;
    public CancellationTokenSource Server = new();

    private static Forward Copy(Forward f) => new()
    {
        Id = f.Id, StoreId = f.StoreId, Method = f.Method, State = f.State, AmountSats = f.AmountSats, DepositId = f.DepositId,
        Destination = f.Destination, ExpiresAt = f.ExpiresAt, PayoutId = f.PayoutId, Txid = f.Txid, IsTxidReported = f.IsTxidReported,
        DepositStatus = f.DepositStatus, Euros = f.Euros, Error = f.Error, CreatedAt = f.CreatedAt, UpdatedAt = f.UpdatedAt
    };

    public void Add(string id, long sats, string method = Method.Lightning, int minutesAgo = 0) =>
        Credits.TryAdd(id, (new Credit(id, "invoice_" + id, method, sats, Clock().AddMinutes(-minutesAgo)), null));

    private void Saved()
    {
        if (CrashAfter is { } left && (CrashAfter = left - 1) <= 0)
        {
            CrashAfter = null;
            throw new ServerStopped(Server);
        }
    }

    public Task<IReadOnlyList<Credit>> GetWaiting(string storeId) =>
        Task.FromResult<IReadOnlyList<Credit>>(Credits.Values.Where(c => c.Forward is null).Select(c => c.Credit).ToList());

    public Task<Forward?> Plan(string storeId, string method, IReadOnlyCollection<Credit> credits, long amountSats)
    {
        if (credits.Any(c => Credits[c.PaymentId].Forward is not null))
            return Task.FromResult<Forward?>(null);
        var forward = new Forward
        {
            Id = Guid.NewGuid().ToString("N"), StoreId = storeId, Method = method, State = ForwardState.Planned,
            AmountSats = amountSats, CreatedAt = Clock().UtcDateTime, UpdatedAt = Clock().UtcDateTime
        };
        Forwards.Add(Copy(forward));
        foreach (var credit in credits)
            Credits[credit.PaymentId] = (credit, forward.Id);
        Saved();
        return Task.FromResult<Forward?>(forward);
    }

    public Task<bool> Move(Forward forward, string from)
    {
        var index = Forwards.FindIndex(f => f.Id == forward.Id && f.State == from);
        if (index < 0)
            return Task.FromResult(false);
        Forwards[index] = Copy(forward);
        Forwards[index].UpdatedAt = Clock().UtcDateTime;
        Saved();
        return Task.FromResult(true);
    }

    public Task<bool> Release(Forward forward, string from, string reason)
    {
        var saved = Forwards.Single(f => f.Id == forward.Id);
        if (saved.State != from)
            return Task.FromResult(false);
        saved.State = ForwardState.Released;
        saved.Error = reason;
        saved.UpdatedAt = Clock().UtcDateTime;
        foreach (var (id, credit) in Credits.Where(c => c.Value.Forward == forward.Id).ToList())
            Credits[id] = (credit.Credit, null);
        Saved();
        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<Forward>> GetOpen(string storeId) => Task.FromResult<IReadOnlyList<Forward>>(
        Forwards.Where(f => f.State is not (ForwardState.Converted or ForwardState.Released)).Select(Copy).ToList());

    public Task<(int Count, DateTime? Last)> GetFailures(string storeId, string method)
    {
        var paid = Forwards.Where(f => f.Method == method && f.State is ForwardState.Sent or ForwardState.Converted)
            .Select(f => (DateTime?)f.CreatedAt).Max();
        var failed = Forwards.Where(f => f.Method == method && f.State == ForwardState.Released && !(f.CreatedAt < paid)).ToList();
        return Task.FromResult((failed.Count, failed.Select(f => (DateTime?)f.UpdatedAt).Max()));
    }
}

public class ServerStopped : OperationCanceledException
{
    public ServerStopped(CancellationTokenSource server) => server.Cancel();
}

/// <summary>BTCPay Server's payouts and the wallet behind them.</summary>
public class FakePayouts : IPayouts
{
    public class Entry
    {
        public string Id = "", ForwardId = "", Destination = "";
        public long Sats;
        public PayoutProgress Progress;
        public string? Txid;
    }
    public readonly List<Entry> All = new();
    /// <summary>What each wallet can send. Without one here it cannot send by itself.</summary>
    public readonly Dictionary<string, long> Wallets = new() { [Method.Lightning] = 100_000_000 };
    public bool CancelWorks = true;
    /// <summary>The server stops after creating the payout, before anybody learns its id.</summary>
    public bool CrashAfterCreate;
    public CancellationTokenSource Server = new();
    /// <summary>BTCPay throws for payouts of this method, e.g. because its indexer is down.</summary>
    public string? Broken;

    /// <summary>This wallet does not answer.</summary>
    public string? Silent;

    /// <summary>Of an onchain transfer.</summary>
    public long Fee;
    /// <summary>These wallets were added after the last save.</summary>
    public HashSet<string> New = [];
    public Task<bool> NeedsSaving(string storeId, string method, CancellationToken ct) => Task.FromResult(New.Contains(method));

    public Task<Funds?> Spendable(string storeId, string method, CancellationToken ct) => method == Silent
        ? throw new TaskCanceledException("No answer")
        : Task.FromResult(Wallets.TryGetValue(method, out var sats) ? new Funds(sats, method == Method.Onchain ? Fee : 0) : null);

    public Task<string?> Create(Forward forward, CancellationToken ct)
    {
        if (forward.Method == Broken)
            throw new TaskCanceledException("NBXplorer did not answer in time");
        if (All.Any(p => p.Destination == forward.Destination && p.Progress is PayoutProgress.Waiting or PayoutProgress.InProgress))
            return Task.FromResult<string?>(null);
        var entry = new Entry { Id = "payout_" + All.Count, ForwardId = forward.Id, Destination = forward.Destination!, Sats = forward.AmountSats };
        All.Add(entry);
        if (CrashAfterCreate)
        {
            CrashAfterCreate = false;
            throw new ServerStopped(Server);
        }
        return Task.FromResult<string?>(entry.Id);
    }

    public Task<Payout?> Find(Forward forward, CancellationToken ct) => Task.FromResult(
        All.Where(p => p.ForwardId == forward.Id).Select(p => new Payout(p.Id, p.Progress, p.Txid)).FirstOrDefault());

    public Task<bool> TryCancel(Forward forward, CancellationToken ct)
    {
        var entry = All.Single(p => p.ForwardId == forward.Id);
        if (!CancelWorks || entry.Progress != PayoutProgress.Waiting)
            return Task.FromResult(false);
        entry.Progress = PayoutProgress.Cancelled;
        return Task.FromResult(true);
    }
}

/// <summary>Bringin's API, as far as the engine uses it.</summary>
public class FakeBringin : HttpMessageHandler
{
    public decimal Rate = 100_000m;
    public decimal OnchainMinimum = 1.9m;
    public bool AutoSwap = true;
    public int Invoices;
    public readonly Dictionary<string, (string Id, long Sats)> Deposits = new();
    public string DepositStatus = "waiting";
    public string? Euros;
    public (HttpStatusCode Status, string Body)? Answer;
    public TimeSpan InvoiceLife = TimeSpan.FromMinutes(15);
    public Func<DateTimeOffset> Clock = () => DateTimeOffset.UtcNow;
    public readonly List<string> Calls = new();
    public long? WrongAmount;
    public bool UnknownDeposits;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath["/api/v0/business-api/".Length..];
        Calls.Add($"{request.Method} {path}");
        if (Answer is { } fixedAnswer)
            return Reply(fixedAnswer.Status, fixedAnswer.Body);
        if (path == "deposit-options")
            return Reply(HttpStatusCode.OK, FormattableString.Invariant($$"""
                {"autoSwapActive":{{(AutoSwap ? "true" : "false")}},"eurosPerBitcoin":{{Rate}},
                 "lightning":{"minimumSats":1000,"maximumSats":{{(long)(990 / Rate * 100_000_000)}},"minimumEuros":1,"maximumEuros":990},
                 "onchain":{"minimumSats":{{(long)(OnchainMinimum / Rate * 100_000_000)}},"minimumEuros":{{OnchainMinimum}}} }
                """));
        if (request.Method == HttpMethod.Post && path is "deposits/lightning" or "deposits/onchain")
        {
            var key = request.Headers.GetValues("Idempotency-Key").Single();
            var body = await request.Content!.ReadAsStringAsync(ct);
            var sats = long.Parse(System.Text.RegularExpressions.Regex.Match(body, "\"amountSats\":(\\d+)").Groups[1].Value);
            if (!Deposits.ContainsKey(key))
                Deposits[key] = ($"deposit_{++Invoices}", sats);
            var (id, amount) = Deposits[key];
            var where = path.EndsWith("lightning") ? $"\"invoice\":\"lnbc_{id}\",\"expiresAt\":\"{Clock() + InvoiceLife:O}\"" : "\"address\":\"bc1qbringin\"";
            return Reply(HttpStatusCode.Created, $$$"""{"depositId":"{{{id}}}","status":"waiting","method":"x","amountSats":{{{WrongAmount ?? amount}}},{{{where}}} }""");
        }
        if (UnknownDeposits)
            return Reply(HttpStatusCode.NotFound, """{"errorCode":"1376","errorMessage":"Deposit not found"}""");
        return Reply(HttpStatusCode.OK, $$$"""{"depositId":"d","status":"{{{DepositStatus}}}","method":"x","amountSats":1,"eurosCredited":{{{(Euros is null ? "null" : $"\"{Euros}\"")}}} }""");
    }

    private static HttpResponseMessage Reply(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
