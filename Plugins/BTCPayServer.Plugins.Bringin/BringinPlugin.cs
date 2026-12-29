using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BTCPayServer.Plugins.Bringin;

public class BringinPlugin : BaseBTCPayServerPlugin
{
    public const string HttpClient = "bringin";

    // Older versions have known holes through which the funds of a server can be taken.
    public override IBTCPayServerPlugin.PluginDependency[] Dependencies { get; } =
    {
        new() { Identifier = nameof(BTCPayServer), Condition = ">=2.5.0" }
    };

    public override void Execute(IServiceCollection services)
    {
        // The key goes to Bringin only, wherever an answer may point.
        services.AddHttpClient(HttpClient)
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false });
        services.AddSingleton<BtcPayPayouts>();
        services.AddSingleton<BringinService>();
        services.AddSingleton<IHostedService>(s => s.GetRequiredService<BringinService>());
        services.AddSingleton<INotificationHandler, BringinNotification.Handler>();
        services.AddUIExtension("dashboard", "Bringin/Dashboard");
        services.AddUIExtension("store-integrations-nav", "Bringin/Nav");
    }
}
