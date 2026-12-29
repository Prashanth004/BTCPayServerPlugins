#nullable enable
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Dapper;

namespace BTCPayServer.Plugins.Bringin.Core;

/// <inheritdoc cref="IForwardStore"/>
public class ForwardStore(Func<Task<DbConnection>> open) : IForwardStore
{
    private const string Schema = "\"BTCPayServer.Plugins.Bringin\"";
    private const string Columns = """
        id AS "Id", store_id AS "StoreId", method AS "Method", state AS "State", amount_sats AS "AmountSats",
        deposit_id AS "DepositId", destination AS "Destination", expires_at AS "ExpiresAt", payout_id AS "PayoutId",
        txid AS "Txid", txid_reported AS "IsTxidReported", deposit_status AS "DepositStatus", euros AS "Euros", error AS "Error",
        created_at AS "CreatedAt", updated_at AS "UpdatedAt"
        """;

    /// <summary>Safe to run at every start.</summary>
    public async Task CreateTables()
    {
        await using var db = await open();
        await db.ExecuteAsync($"""
            CREATE SCHEMA IF NOT EXISTS {Schema};
            CREATE TABLE IF NOT EXISTS {Schema}.forwards (
                id TEXT PRIMARY KEY,
                store_id TEXT NOT NULL,
                method TEXT NOT NULL,
                state TEXT NOT NULL,
                amount_sats BIGINT NOT NULL CHECK (amount_sats > 0),
                deposit_id TEXT,
                destination TEXT,
                expires_at TIMESTAMPTZ,
                payout_id TEXT,
                txid TEXT,
                txid_reported BOOLEAN NOT NULL DEFAULT FALSE,
                deposit_status TEXT,
                euros TEXT,
                error TEXT,
                created_at TIMESTAMPTZ NOT NULL DEFAULT now(),
                updated_at TIMESTAMPTZ NOT NULL DEFAULT now()
            );
            CREATE INDEX IF NOT EXISTS forwards_store ON {Schema}.forwards (store_id, created_at DESC);
            CREATE TABLE IF NOT EXISTS {Schema}.credits (
                store_id TEXT NOT NULL,
                payment_id TEXT NOT NULL,
                invoice_id TEXT NOT NULL,
                method TEXT NOT NULL,
                amount_sats BIGINT NOT NULL CHECK (amount_sats > 0),
                received_at TIMESTAMPTZ NOT NULL,
                forward_id TEXT REFERENCES {Schema}.forwards (id),
                kept BOOLEAN NOT NULL DEFAULT FALSE,
                PRIMARY KEY (store_id, payment_id)
            );
            CREATE INDEX IF NOT EXISTS credits_waiting ON {Schema}.credits (store_id, method)
                WHERE forward_id IS NULL AND NOT kept;
            CREATE INDEX IF NOT EXISTS credits_forward ON {Schema}.credits (forward_id);
            """);
    }

    /// <summary>A payment that is known already changes nothing. True when one was new.</summary>
    public async Task<bool> AddCredits(string storeId, IEnumerable<Credit> credits)
    {
        await using var db = await open();
        var added = 0;
        foreach (var credit in credits)
            added += await db.ExecuteAsync($"""
                INSERT INTO {Schema}.credits (store_id, payment_id, invoice_id, method, amount_sats, received_at)
                VALUES (@storeId, @PaymentId, @InvoiceId, @Method, @AmountSats, @ReceivedAt)
                ON CONFLICT (store_id, payment_id) DO NOTHING
                """, new
            {
                storeId,
                credit.PaymentId,
                credit.InvoiceId,
                credit.Method,
                credit.AmountSats,
                ReceivedAt = credit.ReceivedAt.UtcDateTime
            });
        return added > 0;
    }

    public async Task<IReadOnlyList<Credit>> GetWaiting(string storeId, string method)
    {
        await using var db = await open();
        var rows = await db.QueryAsync<(string PaymentId, string InvoiceId, string Method, long AmountSats, DateTime ReceivedAt)>($"""
            SELECT payment_id, invoice_id, method, amount_sats, received_at FROM {Schema}.credits
            WHERE store_id = @storeId AND method = @method AND forward_id IS NULL AND NOT kept
            """, new { storeId, method });
        return rows.Select(r => new Credit(r.PaymentId, r.InvoiceId, r.Method, r.AmountSats,
            new DateTimeOffset(DateTime.SpecifyKind(r.ReceivedAt, DateTimeKind.Utc)))).ToList();
    }

    /// <summary>The merchant keeps what is waiting as Bitcoin.</summary>
    public async Task KeepWaiting(string storeId, string method)
    {
        await using var db = await open();
        await db.ExecuteAsync($"""
            UPDATE {Schema}.credits SET kept = TRUE
            WHERE store_id = @storeId AND method = @method AND forward_id IS NULL
            """, new { storeId, method });
    }

    /// <summary>Reserves these payments for one new forward. Null when one of them was taken meanwhile.</summary>
    public async Task<Forward?> Plan(string storeId, string method, IReadOnlyCollection<Credit> credits, long amountSats)
    {
        await using var db = await open();
        await using var transaction = await db.BeginTransactionAsync();
        var forward = await db.QuerySingleAsync<Forward>($"""
            INSERT INTO {Schema}.forwards (id, store_id, method, state, amount_sats)
            VALUES (@id, @storeId, @method, 'planned', @amountSats) RETURNING {Columns}
            """, new { id = Guid.NewGuid().ToString("N"), storeId, method, amountSats }, transaction);
        var taken = await db.ExecuteAsync($"""
            UPDATE {Schema}.credits SET forward_id = @id
            WHERE store_id = @storeId AND method = @method AND payment_id = ANY(@payments)
              AND forward_id IS NULL AND NOT kept
            """, new { id = forward.Id, storeId, method, payments = credits.Select(c => c.PaymentId).ToArray() }, transaction);
        if (taken != credits.Count)
        {
            await transaction.RollbackAsync();
            return null;
        }
        await transaction.CommitAsync();
        return forward;
    }

    /// <summary>Saves a forward that is still in the state it was read in. False: somebody else moved it.</summary>
    public async Task<bool> Move(Forward forward, string from)
    {
        if (forward.State == ForwardState.Released)
            throw new InvalidOperationException("Use Release, which also frees the payments");
        await using var db = await open();
        return await db.ExecuteAsync($"""
            UPDATE {Schema}.forwards SET state = @State, deposit_id = @DepositId, destination = @Destination,
                expires_at = @ExpiresAt, payout_id = @PayoutId, txid = @Txid, txid_reported = @IsTxidReported, deposit_status = @DepositStatus,
                euros = @Euros, error = @Error, updated_at = now()
            WHERE id = @Id AND state = @from
            """, new
        {
            forward.State,
            forward.DepositId,
            forward.Destination,
            ExpiresAt = forward.ExpiresAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : (DateTime?)null,
            forward.PayoutId,
            forward.Txid,
            forward.IsTxidReported,
            forward.DepositStatus,
            forward.Euros,
            forward.Error,
            forward.Id,
            from
        }) == 1;
    }

    /// <summary>It paid nothing and never will: its payments wait again. Only for a state that has not paid.</summary>
    public async Task<bool> Release(Forward forward, string from, string reason)
    {
        if (from is not (ForwardState.Planned or ForwardState.Created or ForwardState.Sending))
            throw new InvalidOperationException($"A forward that is {from} cannot be released");
        await using var db = await open();
        await using var transaction = await db.BeginTransactionAsync();
        var moved = await db.ExecuteAsync($"""
            UPDATE {Schema}.forwards SET state = 'released', error = @reason, updated_at = now()
            WHERE id = @Id AND state = @from
            """, new { forward.Id, from, reason }, transaction);
        if (moved == 1)
            await db.ExecuteAsync($"UPDATE {Schema}.credits SET forward_id = NULL WHERE forward_id = @Id", new { forward.Id }, transaction);
        await transaction.CommitAsync();
        return moved == 1;
    }

    /// <summary>Everything that is not at its end, oldest first.</summary>
    public async Task<IReadOnlyList<Forward>> GetOpen(string storeId)
    {
        await using var db = await open();
        return (await db.QueryAsync<Forward>($"""
            SELECT {Columns} FROM {Schema}.forwards
            WHERE store_id = @storeId AND state NOT IN ('converted', 'released')
            ORDER BY created_at
            """, new { storeId })).ToList();
    }

    public async Task<IReadOnlyList<Forward>> GetRecent(string storeId, int count = 20)
    {
        await using var db = await open();
        return (await db.QueryAsync<Forward>($"""
            SELECT {Columns} FROM {Schema}.forwards WHERE store_id = @storeId ORDER BY created_at DESC LIMIT @count
            """, new { storeId, count })).ToList();
    }

    /// <summary>Attempts since the last one that paid, and when the last of them ended.</summary>
    public async Task<(int Count, DateTime? Last)> GetFailures(string storeId, string method)
    {
        await using var db = await open();
        var (count, last) = await db.QuerySingleAsync<(long, DateTime?)>($"""
            SELECT count(*), max(updated_at) FROM {Schema}.forwards f
            WHERE store_id = @storeId AND method = @method AND state = 'released' AND updated_at > now() - INTERVAL '1 day'
              AND NOT EXISTS (SELECT 1 FROM {Schema}.forwards later WHERE later.store_id = @storeId AND later.method = @method
                              AND later.state IN ('sent', 'converted') AND later.created_at > f.created_at)
            """, new { storeId, method });
        return ((int)count, last);
    }

    /// <summary>After the store was deleted.</summary>
    public async Task RemoveStore(string storeId)
    {
        await using var db = await open();
        await db.ExecuteAsync($"""
            DELETE FROM {Schema}.credits WHERE store_id = @storeId;
            DELETE FROM {Schema}.forwards WHERE store_id = @storeId;
            """, new { storeId });
    }
}
