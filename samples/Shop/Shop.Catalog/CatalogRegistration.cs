using Polochon;
using Polochon.Abstractions.Modules;
using Polochon.Messaging.AzureQueue;
using Polochon.Messaging.SqlServer;
using Polochon.Persistence.SqlServer;
using Shop.Catalog.Infrastructure;

namespace Shop.Catalog
{
    /// <summary>
    /// Declares and hosts the catalog module, whose types stay internal: hosts name it through
    /// these methods only.
    /// </summary>
    public static class CatalogRegistration
    {
        /// <summary>
        /// Declares the catalog and its durable infrastructure, as every host of a distributed
        /// deployment does: an Azure Storage Queue inbox, and a SQL Server database holding its
        /// items, outbox and poison queue.
        /// </summary>
        /// <param name="polochon">The host's Polochon builder.</param>
        /// <param name="connectionString">The catalog's SQL Server database.</param>
        /// <param name="inbox">The catalog's inbox queue.</param>
        /// <returns>The same builder, for chaining.</returns>
        public static PolochonBuilder DeclareCatalog(this PolochonBuilder polochon, string connectionString, PersistentInboxOptions inbox)
            => polochon.Declare<CatalogModule>(m => m
                .WithAzureQueueInbox(inbox)
                .WithSqlServer<CatalogDbContext>(connectionString)
                .WithSqlServerOutbox<CatalogDbContext>()
                .WithSqlServerPoisonQueue<CatalogDbContext>());

        /// <summary>Runs the catalog in this process.</summary>
        /// <param name="polochon">The host's Polochon builder.</param>
        /// <param name="configure">What applies only where the catalog runs, or <c>null</c>.</param>
        /// <returns>The same builder, for chaining.</returns>
        public static PolochonBuilder HostCatalog(this PolochonBuilder polochon, Action<IHostedModuleBuilder>? configure = null)
            => polochon.Host<CatalogModule>(configure);
    }
}
