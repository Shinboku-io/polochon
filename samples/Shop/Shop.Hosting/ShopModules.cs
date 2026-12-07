using Polochon;
using Polochon.Messaging.AzureQueue;
using Shop.Catalog;
using Shop.Notifications;
using Shop.Orders;

namespace Shop.Hosting
{
    /// <summary>The shop's module declarations, shared by every host.</summary>
    public static class ShopModules
    {
        /// <summary>
        /// Declares every module of the shop. Every host calls it, so every host knows every module:
        /// those it runs (<c>HostCatalog</c>, <c>HostOrders</c>, <c>HostNotifications</c>,
        /// <c>NotificationsWorker</c>) run here, the others are facades its event bus delivers to.
        /// </summary>
        /// <param name="polochon">The host's Polochon builder.</param>
        /// <param name="infrastructure">Where the modules keep their queues and databases.</param>
        /// <returns>The same builder, for chaining.</returns>
        public static PolochonBuilder AddShopModules(this PolochonBuilder polochon, ShopInfrastructure infrastructure)
        {
            ArgumentNullException.ThrowIfNull(polochon);
            ArgumentNullException.ThrowIfNull(infrastructure);

            // One instance for every module and pair: the queue names it leaves unset default to the
            // module's name (catalog-inbox, catalog-poison, notifications-worker...), see ShopQueues.
            var queues = new PersistentInboxOptions { QueueEndpoint = infrastructure.QueueEndpoint };

            return polochon
                .DeclareCatalog(infrastructure.CatalogDatabase, queues)
                .DeclareOrders(infrastructure.OrdersDatabase, queues)
                .DeclareNotifications(infrastructure.NotificationsDatabase, queues);
        }
    }
}
