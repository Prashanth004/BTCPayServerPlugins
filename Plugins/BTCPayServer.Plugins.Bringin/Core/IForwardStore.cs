#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace BTCPayServer.Plugins.Bringin.Core;

/// <summary>
/// Which payments came in and which forward each one belongs to. A payment is there once, by its id, and
/// belongs to at most one forward, so nothing is forwarded twice and nothing is forgotten.
/// </summary>
public interface IForwardStore
{
    Task<IReadOnlyList<Credit>> GetWaiting(string storeId, string method);
    Task<Forward?> Plan(string storeId, string method, IReadOnlyCollection<Credit> credits, long amountSats);
    Task<bool> Move(Forward forward, string from);
    Task<bool> Release(Forward forward, string from, string reason);
    Task<IReadOnlyList<Forward>> GetOpen(string storeId);
    Task<(int Count, DateTime? Last)> GetFailures(string storeId, string method);
}
