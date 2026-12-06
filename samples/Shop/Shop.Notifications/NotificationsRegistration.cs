using Polochon;
using Polochon.Abstractions.Modules;
using Polochon.Messaging.AzureQueue;
using Polochon.Messaging.SqlServer;
using Polochon.Persistence.SqlServer;
using Shop.Notifications.Infrastructure;

namespace Shop.Notifications
{
    /// <summary>
    /// Declares the notifications module, and runs it as a Host or a Worker. Its types stay internal:
    /// hosts name it through these methods only.
    /// </summary>
    public static class NotificationsRegistration
    {
        /// <summary>
        /// Declares the notifications module and its durable infrastructure, as every host of a distributed
        /// deployment does: a SQL Server database holding both its queue pairs (outbox and inbox, in the
        /// module's default schema, <c>notifications</c>) and the confirmations it sent, and a worker inbox
        /// pair in Azure Storage Queues (<c>notifications-worker</c>, <c>notifications-worker-poison</c>).
        /// </summary>
        /// <param name="polochon">The host's Polochon builder.</param>
        /// <param name="connectionString">The notifications module's SQL Server database.</param>
        /// <param name="workerQueues">The Azure Storage account of its worker inbox pair; the queue names are left to their defaults.</param>
        /// <returns>The same builder, for chaining.</returns>
        public static PolochonBuilder DeclareNotifications(this PolochonBuilder polochon, string connectionString, PersistentInboxOptions workerQueues)
            => polochon.Declare<NotificationsModule>(m => m
                .WithSqlServer<NotificationsDbContext>(connectionString)
                .WithSqlServerQueues<NotificationsDbContext>()
                .WithWorker(w => w.WithAzureQueueInbox(workerQueues)));

        /// <summary>
        /// Runs the notifications module in this process as a Host: its message pump reads its inbox and maps
        /// each <c>OrderPlaced</c> event to a worker message. It never sends a confirmation.
        /// </summary>
        /// <param name="polochon">The host's Polochon builder.</param>
        /// <param name="configure">What applies only where the module runs as a Host, or <c>null</c>.</param>
        /// <returns>The same builder, for chaining.</returns>
        public static PolochonBuilder HostNotifications(this PolochonBuilder polochon, Action<IHostedModuleBuilder>? configure = null)
            => polochon.Host<NotificationsModule>(configure);

        /// <summary>
        /// Runs the notifications module in this process as a Worker: it handles the worker messages of its
        /// worker inbox, sending the confirmations, with the services only a Worker registers.
        /// </summary>
        /// <param name="polochon">The host's Polochon builder.</param>
        /// <param name="configure">What applies only where the module runs as a Worker, or <c>null</c>.</param>
        /// <returns>The same builder, for chaining.</returns>
        public static PolochonBuilder NotificationsWorker(this PolochonBuilder polochon, Action<IWorkerModuleBuilder>? configure = null)
            => polochon.Worker<NotificationsModule>(configure);
    }
}
