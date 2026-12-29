#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Bringin.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.Bringin;

[Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie, Policy = Policies.CanViewStoreSettings)]
[AutoValidateAntiforgeryToken]
[Route("plugins/{storeId}/Bringin")]
public class BringinController(BringinService bringin, BtcPayPayouts payouts, IAuthorizationService authorization) : Controller
{
    private StoreData Store => HttpContext.GetStoreData();

    [HttpGet("")]
    public async Task<IActionResult> Index(string storeId) => View(await Load(storeId, null));

    /// <summary>The node of the server belongs to whoever runs the server, so only they can say whose it is.</summary>
    private async Task<bool> CanConfirm(string? node) => node is not null && (node != BtcPayPayouts.ServerNode ||
        (await authorization.AuthorizeAsync(User, null, Policies.CanModifyServerSettings)).Succeeded);

    /// <summary>950, not 950.0 as it comes back from the saved settings.</summary>
    private static decimal Plain(decimal value) => value / 1.0000000000000000000000000000m;

    private async Task<BringinViewModel> Load(string storeId, BringinForm? sent)
    {
        var settings = bringin.Get(storeId);
        var model = new BringinViewModel
        {
            StoreId = storeId,
            AppAddress = bringin.AppAddress,
            Settings = settings,
            Node = payouts.NodeOf(Store),
            CanConfirmNode = await CanConfirm(payouts.NodeOf(Store)),
            Form = sent ?? new BringinForm()
        };
        if (settings is null)
        {
            model.HasOldConnection = await bringin.HasOldConnection(storeId);
            return model;
        }
        model.Report = bringin.Report(storeId);
        model.Forwards = await bringin.Recent(storeId);
        model.LightningWaiting = await bringin.Waiting(storeId, Method.Lightning);
        model.OnchainWaiting = await bringin.Waiting(storeId, Method.Onchain);
        model.LightningSends = await payouts.SendsAutomatically(storeId, Method.Lightning);
        model.OnchainSends = await payouts.SendsAutomatically(storeId, Method.Onchain);
        if (sent is null)
            model.Form = new BringinForm
            {
                Lightning = settings.LightningSince is not null,
                LightningThreshold = Plain(settings.LightningThreshold),
                Onchain = settings.OnchainSince is not null,
                OnchainThreshold = Plain(settings.OnchainThreshold),
                FeeReserve = Plain(settings.FeeReserve),
                NodeIsOurs = model.Node is not null && settings.OwnNode == model.Node
            };
        return model;
    }

    [HttpPost("connect")]
    [Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie, Policy = Policies.CanModifyStoreSettings)]
    public async Task<IActionResult> Connect(string storeId, string? apiKey) =>
        Back(storeId, await bringin.Connect(storeId, apiKey ?? ""), "Connected. Choose below what is turned into euros.");

    [HttpPost("save")]
    [Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie, Policy = Policies.CanModifyStoreSettings)]
    public async Task<IActionResult> Save(string storeId, [Bind(Prefix = "Form")] BringinForm form)
    {
        if (bringin.Get(storeId) is null)
            return RedirectToAction(nameof(Index), new { storeId });
        if (!ModelState.IsValid)
            return View(nameof(Index), await Load(storeId, form));
        var node = payouts.NodeOf(Store);
        var canConfirm = await CanConfirm(node);
        await bringin.Change(storeId, settings =>
        {
            // Only what arrives from now on: earlier payments were not meant for this.
            settings.LightningSince = form.Lightning ? settings.LightningSince ?? DateTimeOffset.UtcNow : null;
            settings.OnchainSince = form.Onchain ? settings.OnchainSince ?? DateTimeOffset.UtcNow : null;
            settings.LightningThreshold = form.LightningThreshold;
            settings.OnchainThreshold = form.OnchainThreshold;
            settings.FeeReserve = form.FeeReserve;
            if (canConfirm)
                settings.OwnNode = form.NodeIsOurs ? node : null;
        });
        // Not before the node is confirmed: it also sends the store's other approved payouts.
        if (form.Lightning && form.NodeIsOurs)
            await payouts.SetUpSending(storeId, Method.Lightning);
        string? problem = null;
        if (form.Onchain)
        {
            problem = await bringin.VerifyWallet(storeId);
            if (problem is null)
                await payouts.SetUpSending(storeId, Method.Onchain);
        }
        return Back(storeId, problem, "Saved.");
    }

    [HttpPost("forward-now")]
    [Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie, Policy = Policies.CanModifyStoreSettings)]
    public async Task<IActionResult> ForwardNow(string storeId)
    {
        await bringin.ForwardNow(storeId);
        return Back(storeId, null, "Checked. What can be sent now is on its way, see below.");
    }

    [HttpPost("keep")]
    [Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie, Policy = Policies.CanModifyStoreSettings)]
    public async Task<IActionResult> Keep(string storeId, string method)
    {
        if (method is not (Method.Lightning or Method.Onchain))
            return NotFound();
        await bringin.KeepWaiting(storeId, method);
        return Back(storeId, null, "The waiting amount stays in your wallet as Bitcoin.");
    }

    [HttpPost("disconnect")]
    [Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie, Policy = Policies.CanModifyStoreSettings)]
    public async Task<IActionResult> Disconnect(string storeId)
    {
        await bringin.Disconnect(storeId);
        return Back(storeId, null, "Disconnected. New payments stay in your wallet as Bitcoin. Revoke the key in Bringin if you do not need it any more.");
    }

    private IActionResult Back(string storeId, string? problem, string success)
    {
        TempData[problem is null ? WellKnownTempData.SuccessMessage : WellKnownTempData.ErrorMessage] = problem ?? success;
        return RedirectToAction(nameof(Index), new { storeId });
    }
}

public class BringinForm
{
    public bool Lightning { get; set; } = true;
    [Range(0, 950, ErrorMessage = "Between 0 and 950 euros.")]
    public decimal LightningThreshold { get; set; }
    public bool Onchain { get; set; }
    [Range(950, 1_000_000, ErrorMessage = "950 euros or more.")]
    public decimal OnchainThreshold { get; set; } = 950;
    [Range(0, 10, ErrorMessage = "Between 0 and 10 percent.")]
    public decimal FeeReserve { get; set; } = 1;
    public bool NodeIsOurs { get; set; }
}

public class BringinViewModel
{
    public required string StoreId { get; init; }
    public required Uri AppAddress { get; init; }
    public BringinSettings? Settings { get; init; }
    public BringinForm Form { get; set; } = new();
    public bool HasOldConnection { get; set; }
    /// <summary>Null when the store has no Lightning node.</summary>
    public string? Node { get; init; }
    public bool CanConfirmNode { get; init; }
    public bool LightningSends { get; set; }
    public bool OnchainSends { get; set; }
    public long LightningWaiting { get; set; }
    public long OnchainWaiting { get; set; }
    public StoreReport Report { get; set; } = StoreReport.Fine;
    public IReadOnlyList<Forward> Forwards { get; set; } = [];

    public static string Btc(long sats) =>
        (sats / 100_000_000m).ToString("0.00000000", System.Globalization.CultureInfo.InvariantCulture) + " BTC";

    /// <summary>Where the money is, in words.</summary>
    public static string StatusOf(Forward forward) => (forward.State, forward.DepositStatus) switch
    {
        (ForwardState.Planned, _) => "Being prepared",
        (ForwardState.Created, _) => "Invoice received, not sent yet",
        (ForwardState.Sending, _) => "Being sent from your wallet",
        (ForwardState.Sent, "on_hold") => "Held for a check",
        (ForwardState.Sent, "needs_attention") => "Not converted yet",
        (ForwardState.Sent, _) => "Sent, being converted",
        (ForwardState.Converted, _) => "Euros are on your account",
        (ForwardState.Released, _) => "Not sent, stays in your wallet",
        _ => forward.State
    };
}
