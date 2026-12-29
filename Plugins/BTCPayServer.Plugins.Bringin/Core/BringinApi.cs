#nullable enable
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BTCPayServer.Plugins.Bringin.Core;

/// <summary>
/// Bringin's business API. The key can bring Bitcoin in as euros and nothing else.
/// Guide: docs/api/business-api.md in bringin-core.
/// </summary>
public class BringinApi
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;

    /// <param name="http">With the address of the API as its base address.</param>
    public BringinApi(HttpClient http, string key)
    {
        _http = http;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
    }

    /// <summary>A key of the new API. The old ones look different and do not work here.</summary>
    public static bool LooksLikeKey(string? key, bool isLive) =>
        key is not null && key.Length == 52 && key.StartsWith(isLive ? "brg_live_" : "brg_test_", StringComparison.Ordinal);

    public Task<KeyInfo> GetKeyInfo(CancellationToken ct = default) =>
        Send<KeyInfo>(HttpMethod.Get, "me", null, null, ct);

    public Task<DepositOptions> GetDepositOptions(CancellationToken ct = default) =>
        Send<DepositOptions>(HttpMethod.Get, "deposit-options", null, null, ct);

    /// <summary>The same idempotency key always gives the same deposit.</summary>
    public Task<Deposit> CreateLightningDeposit(string idempotencyKey, long amountSats, string reference, CancellationToken ct = default) =>
        Send<Deposit>(HttpMethod.Post, "deposits/lightning", new { amountSats, reference }, idempotencyKey, ct);

    public Task<Deposit> CreateOnchainDeposit(string idempotencyKey, long amountSats, string walletId, string reference, CancellationToken ct = default) =>
        Send<Deposit>(HttpMethod.Post, "deposits/onchain", new { amountSats, walletId, reference }, idempotencyKey, ct);

    public Task<Deposit> GetDeposit(string depositId, CancellationToken ct = default) =>
        Send<Deposit>(HttpMethod.Get, $"deposits/{Uri.EscapeDataString(depositId)}", null, null, ct);

    public Task<Deposit> SetTransaction(string depositId, string txid, CancellationToken ct = default) =>
        Send<Deposit>(HttpMethod.Post, $"deposits/{Uri.EscapeDataString(depositId)}/transaction", new { txid }, null, ct);

    public Task<Wallet> DeclareWallet(string xpub, string scriptType, CancellationToken ct = default) =>
        Send<Wallet>(HttpMethod.Post, "wallets", new { xpub, scriptType }, null, ct);

    public Task<Wallet> GetWallet(string walletId, CancellationToken ct = default) =>
        Send<Wallet>(HttpMethod.Get, $"wallets/{Uri.EscapeDataString(walletId)}", null, null, ct);

    public Task<Wallet> VerifyWallet(string walletId, string signature, CancellationToken ct = default) =>
        Send<Wallet>(HttpMethod.Post, $"wallets/{Uri.EscapeDataString(walletId)}/verify", new { signature }, null, ct);

    private async Task<T> Send<T>(HttpMethod method, string path, object? body, string? idempotencyKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, $"/api/v0/business-api/{path}");
        if (body is not null)
            request.Content = JsonContent.Create(body, options: Json);
        if (idempotencyKey is not null)
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct);
        }
        catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new BringinApiException("Bringin could not be reached.", null, null, null, e);
        }
        using (response)
        {
            try
            {
                if (response.IsSuccessStatusCode)
                    return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new JsonException("Empty answer");
                var error = await response.Content.ReadFromJsonAsync<ErrorAnswer>(Json, ct);
                throw new BringinApiException(error?.ErrorMessage ?? "Bringin refused the request.", response.StatusCode,
                    error?.ErrorCode, ReasonOf(error));
            }
            catch (Exception e) when (e is JsonException or HttpRequestException or InvalidOperationException or NotSupportedException or System.IO.IOException)
            {
                // A proxy's page, not an answer of the API.
                throw new BringinApiException($"Bringin gave an unexpected answer ({(int)response.StatusCode}).",
                    response.IsSuccessStatusCode ? HttpStatusCode.BadGateway : response.StatusCode, null, null, e);
            }
        }
    }

    private static string? ReasonOf(ErrorAnswer? error) =>
        error?.ErrorDetails is { ValueKind: JsonValueKind.Object } details &&
        details.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String
            ? reason.GetString()
            : null;

    private record ErrorAnswer(string? ErrorMessage, string? ErrorCode, JsonElement? ErrorDetails);

    public record KeyInfo(string BusinessId, string Business, string KeyName, string[] Scopes, DateTimeOffset ExpiresAt, bool OwnWalletsConfirmed, string YourIp);
    public record DepositOptions(bool AutoSwapActive, decimal EurosPerBitcoin, Limits Lightning, Limits Onchain);
    public record Limits(long MinimumSats, long? MaximumSats, decimal MinimumEuros, decimal? MaximumEuros);
    public record Deposit(string DepositId, string Method, string Status, long AmountSats, string? EurosCredited,
        string? Invoice, DateTimeOffset? ExpiresAt, string? Address, string? Txid);
    public record Wallet(string WalletId, string Status, WalletProof? Proof)
    {
        public bool IsVerified => Status == "verified";
    }
    public record WalletProof(string Address, string Message);
}

public class BringinApiException(string message, HttpStatusCode? status, string? code, string? reason, Exception? inner = null)
    : Exception(message, inner)
{
    public HttpStatusCode? Status { get; } = status;
    public string? Code { get; } = code;
    public string? Reason { get; } = reason;

    /// <summary>The key itself is refused: nothing works until the merchant does something.</summary>
    public bool IsAboutKey => Code is "1382" or "1383" or "1373";
    /// <summary>No answer, overloaded, or a proxy's page: the next request would end the same way.</summary>
    public bool IsAway => (Status is HttpStatusCode.NotFound && Code is null or "404") || Status is null or HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or
        HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
    /// <summary>A 404 of the API itself about this deposit, not one of a proxy or of an API that is switched off.</summary>
    public bool IsUnknownDeposit => Status is HttpStatusCode.NotFound && Code == "1376";
    /// <summary>
    /// The request was understood and refused, so asking the same again is pointless. Everything
    /// else (no answer, busy, a fault) may have been done or may work later.
    /// </summary>
    public bool IsFinal => !IsAboutKey && !IsAway && Status is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or
        HttpStatusCode.PreconditionRequired || (Status is HttpStatusCode.Conflict && Reason is "other_request");
}
