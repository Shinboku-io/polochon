using Polochon;
using Polochon.Abstractions.Modules;
using Polochon.Messaging.AzureQueue;
using Polochon.Messaging.SqlServer;
using Polochon.Persistence.SqlServer;
using Shop.Orders.Infrastructure;

namespace Shop.Orders
{
    /// <summary>
    /// Declares and hosts the orders module, whose types stay internal: hosts name it through
    /// these methods only.
    /// </summary>
    public static class OrdersRegistration
    {
        /// <summary>
        /// Declares the orders module and its durable infrastructure, as every host of a distributed
        /// deployment does: an Azure Storage Queue inbox and poison queue, and a SQL Server database holding its
        /// orders, orderable items, outbox.
        /// </summary>
        /// <param name="polochon">The host's Polochon builder.</param>
        /// <param name="connectionString">The orders module's SQL Server database.</param>
        /// <param name="inbox">The Azure Storage account of its inbox pair; the queue names are left to their defaults (<c>orders-inbox</c>, <c>orders-poison</c>).</param>
        /// <returns>The same builder, for chaining.</returns>
        public static PolochonBuilder DeclareOrders(this PolochonBuilder polochon, string connectionString, PersistentInboxOptions inbox)
            => polochon.Declare<OrdersModule>(m => m
                .WithAzureQueueInbox(inbox)
                .WithSqlServer<OrdersDbContext>(connectionString)
                .WithSqlServerOutbox<OrdersDbContext>());

        /// <summary>Runs the orders module in this process.</summary>
        /// <param name="polochon">The host's Polochon builder.</param>
        /// <param name="configure">What applies only where the orders module runs, or <c>null</c>.</param>
        /// <returns>The same builder, for chaining.</returns>
        public static PolochonBuilder HostOrders(this PolochonBuilder polochon, Action<IHostedModuleBuilder>? configure = null)
            => polochon.Host<OrdersModule>(configure);
    }
}
