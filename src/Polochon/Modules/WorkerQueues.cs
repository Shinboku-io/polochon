using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.Messaging;
using Polochon.Messaging;

namespace Polochon.Modules
{
    /// <summary>
    /// The worker inbox pair in a module's container: keyed services (<see cref="PolochonQueueKeys.Worker"/>)
    /// of the usual queue contracts, registered by a declaration's <c>WithWorker</c>.
    /// </summary>
    internal static class WorkerQueues
    {
        /// <summary>
        /// Registers what every worker inbox pair has, whatever its technology: the contracts derived from
        /// the keyed <see cref="IInbox"/> and <see cref="IPoisonQueue"/>, an in-memory poison queue until the
        /// worker inbox's technology registers its own, the signal raised by deliveries, and the check
        /// refusing an in-memory queue in the pair.
        /// </summary>
        public static void AddDefaults(IServiceCollection services)
        {
            const string Key = PolochonQueueKeys.Worker;

            services.RemoveAllKeyed<IPoisonQueue>(Key);
            _ = services.AddKeyedSingleton<IPoisonQueue>(Key, (sp, _) => new MemoryPoisonQueue(sp.GetService<ILogger<MemoryPoisonQueue>>(), sp.GetService<TimeProvider>()));

            services.TryAddKeyedSingleton<IInboxWriter>(Key, (sp, key) => sp.GetRequiredKeyedService<IInbox>(key));
            services.TryAddKeyedSingleton<IInboxReader>(Key, (sp, key) => sp.GetRequiredKeyedService<IInbox>(key));
            services.TryAddKeyedSingleton(Key, (sp, key) => Monitor<IInboxMonitor>(sp.GetRequiredKeyedService<IInbox>(key)));
            services.TryAddKeyedSingleton(Key, (sp, key) => Monitor<IPoisonQueueMonitor>(sp.GetRequiredKeyedService<IPoisonQueue>(key)));
            services.TryAddKeyedSingleton<InboxSignal>(Key);
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleStartupCheck, WorkerQueueCheck>());
        }

        /// <summary>The module's worker inbox, or <c>null</c> when its declaration has none.</summary>
        public static IInbox? Inbox(IServiceProvider moduleServices)
            => moduleServices.GetKeyedService<IInbox>(PolochonQueueKeys.Worker);

        private static TMonitor Monitor<TMonitor>(object queue)
            where TMonitor : class
            => queue as TMonitor
                ?? throw new InvalidOperationException($"{queue.GetType().Name} does not implement {typeof(TMonitor).Name}: this module's worker queue cannot be monitored.");
    }

    /// <summary>
    /// Rejects a worker inbox pair holding an in-memory queue: a worker message waits in the worker inbox
    /// for a Worker process, often another one, so the pair is always durable.
    /// </summary>
    /// <remarks>
    /// A backstop: <c>WithWorker</c> only offers durable worker inboxes, but <c>WithDurableInbox</c> or a
    /// callback can still register an in-memory queue, and a custom worker inbox keeps the in-memory worker
    /// poison queue until it is given another one.
    /// </remarks>
    internal sealed class WorkerQueueCheck : IModuleStartupCheck
    {
        public void Check(IServiceProvider moduleServices)
        {
            if (moduleServices.GetKeyedService<IInbox>(PolochonQueueKeys.Worker) is null or MemoryInbox)
            {
                throw new InvalidOperationException(
                    "it declares a worker inbox, but its worker inbox is missing or the in-memory one, so the worker messages waiting for a Worker would be lost: give it a durable worker inbox (e.g. WithWorker(w => w.WithAzureQueueInbox(options))).");
            }

            if (moduleServices.GetRequiredKeyedService<IPoisonQueue>(PolochonQueueKeys.Worker) is MemoryPoisonQueue)
            {
                throw new InvalidOperationException(
                    $"its worker inbox is durable, but the worker inbox's poison queue is the in-memory one, so the worker messages it gives up on would be lost: register a durable poison queue of the same technology as a keyed IPoisonQueue ({nameof(PolochonQueueKeys)}.{nameof(PolochonQueueKeys.Worker)}) with ConfigureInfrastructure.");
            }
        }
    }
}
