using Azure.Storage.Queues;

namespace Shop.Hosting
{
    /// <summary>
    /// Creates the modules' inbox and poison queues for the samples. Polochon never creates a queue: in an
    /// application, the infrastructure that provisions the storage account creates them too.
    /// </summary>
    public static class ShopQueues
    {
        /// <summary>The name of a module's inbox queue.</summary>
        /// <param name="module">The module's name.</param>
        /// <returns>The queue's name.</returns>
        public static string InboxOf(string module) => $"{module}-inbox";

        /// <summary>The name of a module's poison queue, where its inbox dead-letters.</summary>
        /// <param name="module">The module's name.</param>
        /// <returns>The queue's name.</returns>
        public static string PoisonOf(string module) => $"{module}-poison";

        /// <summary>Creates the catalog's and the orders module's inbox and poison queues, if they do not exist yet.</summary>
        /// <param name="infrastructure">Where the queues live.</param>
        /// <returns>A task that completes once the queues exist.</returns>
        public static async Task EnsureCreatedAsync(ShopInfrastructure infrastructure)
        {
            ArgumentNullException.ThrowIfNull(infrastructure);

            foreach (var module in new[] { "catalog", "orders" })
            {
                _ = await new QueueClient(infrastructure.QueueEndpoint, InboxOf(module)).CreateIfNotExistsAsync();
                _ = await new QueueClient(infrastructure.QueueEndpoint, PoisonOf(module)).CreateIfNotExistsAsync();
            }
        }
    }
}
