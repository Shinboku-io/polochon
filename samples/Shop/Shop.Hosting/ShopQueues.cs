using Azure.Storage.Queues;

namespace Shop.Hosting
{
    /// <summary>
    /// Creates the modules' Azure Storage queues for the samples. Polochon never creates a queue: in an
    /// application, the infrastructure that provisions the storage account creates them too.
    /// </summary>
    public static class ShopQueues
    {
        /// <summary>
        /// The Azure Storage queues of the shop's declarations, named by Polochon's defaults: the module's name
        /// in kebab-case, then <c>-inbox</c> and <c>-poison</c> for an inbox pair, <c>-worker</c> and
        /// <c>-worker-poison</c> for a worker inbox pair. The notifications module's inbox pair is in SQL
        /// Server, and created with its database.
        /// </summary>
        public static readonly IReadOnlyList<string> Names =
        [
            "catalog-inbox",
            "catalog-poison",
            "orders-inbox",
            "orders-poison",
            "notifications-worker",
            "notifications-worker-poison",
        ];

        /// <summary>Creates the shop's Azure Storage queues (<see cref="Names"/>), if they do not exist yet.</summary>
        /// <param name="infrastructure">Where the queues live.</param>
        /// <returns>A task that completes once the queues exist.</returns>
        public static async Task EnsureCreatedAsync(ShopInfrastructure infrastructure)
        {
            ArgumentNullException.ThrowIfNull(infrastructure);

            foreach (var name in Names)
            {
                _ = await new QueueClient(infrastructure.QueueEndpoint, name).CreateIfNotExistsAsync();
            }
        }
    }
}
