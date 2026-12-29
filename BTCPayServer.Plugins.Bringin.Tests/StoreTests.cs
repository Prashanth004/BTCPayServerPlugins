using System.Data.Common;
using BTCPayServer.Plugins.Bringin.Core;
using Dapper;
using Npgsql;
using Xunit;

namespace BTCPayServer.Plugins.Bringin.Tests;

/// <summary>Against a real Postgres. Skipped unless TESTS_POSTGRES holds its connection string.</summary>
public class StoreTests
{
    private static readonly string? Postgres = Environment.GetEnvironmentVariable("TESTS_POSTGRES");
    private readonly ForwardStore _store = new(Open);
    private readonly string _shop = Guid.NewGuid().ToString("N");

    public StoreTests() => Assert.SkipWhen(string.IsNullOrEmpty(Postgres), "Needs TESTS_POSTGRES.");

    private static async Task<DbConnection> Open()
    {
        var connection = new NpgsqlConnection(Postgres);
        await connection.OpenAsync();
        return connection;
    }

    private static Credit Payment(string id, long sats = 50_000, string method = Method.Lightning) =>
        new(id, "invoice", method, sats, new DateTimeOffset(2027, 1, 10, 14, 0, 0, TimeSpan.FromHours(2)));

    private async Task<Forward> Plan(params string[] ids)
    {
        var waiting = (await _store.GetWaiting(_shop, Method.Lightning)).Where(c => ids.Contains(c.PaymentId)).ToList();
        return (await _store.Plan(_shop, Method.Lightning, waiting, 49_000))!;
    }

    [Fact]
    public async Task Creating_the_tables_twice_is_fine()
    {
        await _store.CreateTables();
        await _store.CreateTables();
    }

    [Fact]
    public async Task A_payment_counts_once()
    {
        await _store.CreateTables();
        Assert.True(await _store.AddCredits(_shop, [Payment("a"), Payment("b")]));
        Assert.True(!await _store.AddCredits(_shop, [Payment("a", 99_999)]));
        var waiting = await _store.GetWaiting(_shop, Method.Lightning);
        Assert.Equal(2, waiting.Count);
        Assert.Equal(Payment("a"), waiting.Single(c => c.PaymentId == "a"));
        Assert.Empty(await _store.GetWaiting(_shop, Method.Onchain));
        Assert.Empty(await _store.GetWaiting("another shop", Method.Lightning));
    }

    [Fact]
    public async Task The_same_payment_is_never_in_two_forwards()
    {
        await _store.CreateTables();
        await _store.AddCredits(_shop, Enumerable.Range(0, 20).Select(i => Payment("p" + i)));
        var waiting = await _store.GetWaiting(_shop, Method.Lightning);
        // Ten at once for the same payments, as two servers on one database might do.
        var plans = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => _store.Plan(_shop, Method.Lightning, waiting, 900_000))));
        Assert.Single(plans.Where(p => p is not null));
        Assert.Single(await _store.GetRecent(_shop));
        Assert.Empty(await _store.GetWaiting(_shop, Method.Lightning));
    }

    [Fact]
    public async Task A_forward_keeps_all_that_is_known_about_it()
    {
        await _store.CreateTables();
        await _store.AddCredits(_shop, [Payment("a")]);
        var forward = await Plan("a");
        Assert.Equal(ForwardState.Planned, forward.State);
        Assert.InRange(forward.CreatedAt, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(5));
        (forward.State, forward.DepositId, forward.Destination, forward.PayoutId, forward.Txid, forward.DepositStatus, forward.Euros, forward.Error) =
            (ForwardState.Created, "deposit", "lnbc1", "payout", "txid", "waiting", "49.12", "none");
        forward.IsTxidReported = true;
        forward.ExpiresAt = new DateTime(2027, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(await _store.Move(forward, ForwardState.Planned));
        Assert.True(!await _store.Move(forward, ForwardState.Planned), "moved from a state it is not in");
        var saved = Assert.Single(await _store.GetOpen(_shop));
        Assert.Equal(("deposit", "lnbc1", "payout", "txid"), (saved.DepositId, saved.Destination, saved.PayoutId, saved.Txid));
        Assert.True(saved.IsTxidReported);
        Assert.Equal(("waiting", "49.12", "none"), (saved.DepositStatus, saved.Euros, saved.Error));
        Assert.Equal(forward.ExpiresAt, saved.ExpiresAt);
        saved.State = ForwardState.Converted;
        Assert.True(await _store.Move(saved, ForwardState.Created));
        Assert.Empty(await _store.GetOpen(_shop));
        Assert.Single(await _store.GetRecent(_shop));
    }

    [Fact]
    public async Task Releasing_frees_the_payments_and_counts_as_a_failure_until_one_pays()
    {
        await _store.CreateTables();
        await _store.AddCredits(_shop, [Payment("a"), Payment("b")]);
        var forward = await Plan("a", "b");
        Assert.True(await _store.Release(forward, ForwardState.Planned, "no route"));
        Assert.True(!await _store.Release(forward, ForwardState.Planned, "again"));
        Assert.Equal(2, (await _store.GetWaiting(_shop, Method.Lightning)).Count);
        var (count, last) = await _store.GetFailures(_shop, Method.Lightning);
        Assert.Equal(1, count);
        Assert.InRange(last!.Value.ToUniversalTime(), DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(5));
        Assert.Equal(0, (await _store.GetFailures(_shop, Method.Onchain)).Count);

        var next = await Plan("a");
        next.State = ForwardState.Sent;
        await _store.Move(next, ForwardState.Planned);
        Assert.Equal(0, (await _store.GetFailures(_shop, Method.Lightning)).Count);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.Release(next, ForwardState.Sent, "must not happen"));
    }

    [Fact]
    public async Task What_the_merchant_keeps_is_not_forwarded_later()
    {
        await _store.CreateTables();
        await _store.AddCredits(_shop, [Payment("a"), Payment("b"), Payment("c", method: Method.Onchain)]);
        var forward = await Plan("a");
        await _store.KeepWaiting(_shop, Method.Lightning);
        Assert.Empty(await _store.GetWaiting(_shop, Method.Lightning));
        Assert.Single(await _store.GetWaiting(_shop, Method.Onchain));
        await _store.Release(forward, ForwardState.Planned, "no route");
        Assert.Equal("a", Assert.Single(await _store.GetWaiting(_shop, Method.Lightning)).PaymentId);
        // Found again by the hourly look at old invoices.
        await _store.AddCredits(_shop, [Payment("b")]);
        Assert.Single(await _store.GetWaiting(_shop, Method.Lightning));
    }

    [Fact]
    public async Task A_deleted_store_leaves_nothing()
    {
        await _store.CreateTables();
        await _store.AddCredits(_shop, [Payment("a"), Payment("b")]);
        await Plan("a");
        await _store.RemoveStore(_shop);
        await using var db = await Open();
        Assert.Equal(0L, await db.ExecuteScalarAsync<long>("""
            SELECT (SELECT count(*) FROM "BTCPayServer.Plugins.Bringin".credits WHERE store_id = @_shop) +
                   (SELECT count(*) FROM "BTCPayServer.Plugins.Bringin".forwards WHERE store_id = @_shop)
            """, new { _shop }));
    }
}
