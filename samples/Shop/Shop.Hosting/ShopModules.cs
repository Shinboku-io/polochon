using Polochon;
using Polochon.Messaging.AzureQueue;
using Shop.Catalog;
using Shop.Orders;

namespace Shop.Hosting
{
    /// <summary>The shop's module declarations, shared by every host.</summary>
    public static class ShopModules
    {
        /// <summary>
        /// Declares every module of the shop. Every host calls it, so every host knows every module:
        /// those it hosts (<c>HostCatalog</c>, <c>HostOrders</c>) run here, the others are facades its
        /// event bus delivers to.
        /// </summary>
        /// <param name="polochon">The host's Polochon builder.</param>
        /// <param name="infrastructure">Where the modules keep their queues and databases.</param>
        /// <returns>The same builder, for chaining.</returns>
        public static PolochonBuilder AddShopModules(this PolochonBuilder polochon, ShopInfrastructure infrastructure)
        {
            ArgumentNullException.ThrowIfNull(polochon);
            ArgumentNullException.ThrowIfNull(infrastructure);

            return polochon
                .DeclareCatalog(infrastructure.CatalogDatabase, Inbox(infrastructure, "catalog"))
                .DeclareOrders(infrastructure.OrdersDatabase, Inbox(infrastructure, "orders"));
        }

        private static PersistentInboxOptions Inbox(ShopInfrastructure infrastructure, string module)
            => new()
            {
                QueueEndpoint = infrastructure.QueueEndpoint,
                InboxQueueName = ShopQueues.InboxOf(module),
                PoisonQueueName = ShopQueues.PoisonOf(module),
            };
    }
}
