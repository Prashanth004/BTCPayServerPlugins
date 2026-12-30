#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Bringin.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.Bringin;

[Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie, Policy = Policies.CanViewStoreSettings)]
[AutoValidateAntiforgeryToken]
[Route("plugins/{storeId}/Bringin")]
public class BringinController(BringinService bringin, BtcPayPayouts payouts) : Controller
{
    /// <summary>Below this Bringin takes no onchain payment.</summary>
    public const decimal OnchainMinimum = 950;
    public const decimal LightningMinimum = 2;

    private StoreData Store => HttpContext.GetStoreData();

    [HttpGet("")]
    public async Task<IActionResult> Index(string storeId) => View(await Load(storeId, null));

    private async Task<BringinViewModel> Load(string storeId, BringinForm? sent)
    {
        var settings = bringin.Get(storeId);
        return new BringinViewModel
        {
            StoreId = storeId,
            AppAddress = bringin.AppAddress,
            Settings = settings,
            HasOldConnection = settings is null && await bringin.HasOldConnection(storeId),
            HasLightning = await payouts.HasLightning(Store),
            HasHotWallet = payouts.HasHotWallet(Store),
            Report = bringin.Report(storeId),
            Forwards = settings is null ? [] : await bringin.Recent(storeId),
            Form = sent ?? (settings is null ? new BringinForm() : new BringinForm
            {
                Enabled = settings.EnabledSince is not null,
                // 950, not 950.0 as it comes back from the saved settings.
                Threshold = settings.Threshold / 1.0000000000000000000000000000m
            })
        };
    }

    [HttpPost("")]
    [Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie, Policy = Policies.CanModifyStoreSettings)]
    public async Task<IActionResult> Save(string storeId, [Bind(Prefix = "Form")] BringinForm form)
    {
        var isNew = bringin.Get(storeId) is null;
        var hasLightning = await payouts.HasLightning(Store);
        if (!isNew && form.Threshold < OnchainMinimum && !hasLightning)
            ModelState.AddModelError("Form.Threshold", $"Onchain starts at €{OnchainMinimum}.");
        if (!ModelState.IsValid)
            return View(nameof(Index), await Load(storeId, form));
        if (isNew || !string.IsNullOrWhiteSpace(form.ApiKey))
        {
            if (await bringin.Connect(storeId, form.ApiKey ?? "") is { } wrong)
            {
                ModelState.AddModelError("Form.ApiKey", wrong);
                return View(nameof(Index), await Load(storeId, isNew ? null : form));
            }
        }
        await bringin.Change(storeId, settings =>
        {
            // Only what arrives from now on: earlier payments were not meant for this.
            settings.EnabledSince = form.Enabled ? settings.EnabledSince ?? DateTimeOffset.UtcNow : null;
            settings.Threshold = !isNew ? form.Threshold : hasLightning ? LightningMinimum : OnchainMinimum;
        });
        var done = isNew ? "Connected." : "Saved.";
        if (!form.Enabled)
            return Back(storeId, null, done);
        if (!hasLightning && !payouts.HasHotWallet(Store))
            return Back(storeId, "Add a Lightning node or a hot wallet to convert payments.", "");
        if (hasLightning)
            await payouts.SetUpSending(storeId, Method.Lightning);
        if (!payouts.HasHotWallet(Store))
            return Back(storeId, null, done);
        var problem = payouts.NeedsVerification(Store, bringin.Get(storeId)!) ? await bringin.VerifyWallet(storeId) : null;
        if (problem is null)
            await payouts.SetUpSending(storeId, Method.Onchain);
        return Back(storeId, problem, done);
    }

    [HttpPost("convert")]
    [Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie, Policy = Policies.CanModifyStoreSettings)]
    public async Task<IActionResult> Convert(string storeId)
    {
        await bringin.ForwardNow(storeId);
        return RedirectToAction(nameof(Index), new { storeId });
    }

    [HttpPost("reset")]
    [Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie, Policy = Policies.CanModifyStoreSettings)]
    public async Task<IActionResult> Reset(string storeId)
    {
        await bringin.ResetBalance(storeId);
        return Back(storeId, null, "Balance reset. It stays in your wallet as Bitcoin.");
    }

    [HttpPost("disconnect")]
    [Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie, Policy = Policies.CanModifyStoreSettings)]
    public async Task<IActionResult> Disconnect(string storeId)
    {
        await bringin.Disconnect(storeId);
        return Back(storeId, null, "Disconnected. New payments stay in your wallet as Bitcoin. Automatic payouts stay as they are.");
    }

    private IActionResult Back(string storeId, string? problem, string success)
    {
        TempData[problem is null ? WellKnownTempData.SuccessMessage : WellKnownTempData.ErrorMessage] = problem ?? success;
        return RedirectToAction(nameof(Index), new { storeId });
    }
}

public class BringinForm
{
    public string? ApiKey { get; set; }
    public bool Enabled { get; set; } = true;
    [Range((double)BringinController.LightningMinimum, 1_000_000, ErrorMessage = "Enter an amount from {1} to 1,000,000.")]
    public decimal Threshold { get; set; } = BringinController.LightningMinimum;
}

public class BringinViewModel
{
    public required string StoreId { get; init; }
    public required Uri AppAddress { get; init; }
    public BringinSettings? Settings { get; init; }
    public BringinForm Form { get; init; } = new();
    public bool HasOldConnection { get; init; }
    public bool HasLightning { get; init; }
    public bool HasHotWallet { get; init; }
    public StoreReport Report { get; init; } = StoreReport.Fine;
    public IReadOnlyList<Forward> Forwards { get; init; } = [];

    public static string Btc(long sats) =>
        (sats / 100_000_000m).ToString("0.00000000", System.Globalization.CultureInfo.InvariantCulture) + " BTC";

    public const string SharedKey = "If this store has a hot wallet, its public key is shared with Bringin and signs one message, to show that the wallet is yours.";

    /// <summary>Where the money is, in words.</summary>
    public static string StatusOf(Forward forward) => (forward.State, forward.DepositStatus) switch
    {
        (ForwardState.Planned or ForwardState.Created or ForwardState.Sending, _) => "Sending",
        (ForwardState.Sent, "on_hold") => "On hold",
        (ForwardState.Sent, "needs_attention") => "Not converted",
        (ForwardState.Sent, _) => "Converting",
        (ForwardState.Converted, _) => "Completed",
        (ForwardState.Released, _) => "Not sent",
        _ => forward.State
    };
}
