#nullable enable
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Configuration;
using BTCPayServer.Services.Notifications;
using Microsoft.AspNetCore.Routing;

namespace BTCPayServer.Plugins.Bringin;

/// <summary>Tells the merchant when payments stop becoming euros.</summary>
public class BringinNotification : BaseNotification
{
    private const string Type = "bringin";
    public string StoreId { get; set; } = "";
    public string Problem { get; set; } = "";
    public override string Identifier => Type;
    public override string NotificationType => Type;

    internal class Handler(LinkGenerator links, BTCPayServerOptions options) : NotificationHandler<BringinNotification>
    {
        public override string NotificationType => Type;
        public override (string identifier, string name)[] Meta => [(Type, "Bringin")];

        protected override void FillViewModel(BringinNotification notification, NotificationViewModel vm)
        {
            vm.Identifier = notification.Identifier;
            vm.Type = notification.NotificationType;
            vm.StoreId = notification.StoreId;
            vm.Body = $"Bringin: {notification.Problem}";
            vm.ActionLink = links.GetPathByAction(nameof(BringinController.Index), "Bringin",
                new { storeId = notification.StoreId }, options.RootPath);
        }
    }
}
