using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Messaging.Administration;
using Polochon.Messaging;

namespace Polochon.Modules
{
    /// <summary>
    /// What a person needs to understand how this process runs a module, for the startup log: its mode, where
    /// each of its queue pairs is, and who relays its outbox. Queues are described by the
    /// <see cref="QueueLocation"/>s their implementation registers (never a secret), as <c>memory</c> when they
    /// are the in-memory ones, and by their type name otherwise.
    /// </summary>
    internal static class ModuleTopology
    {
        /// <summary>Describes the outbox pair of <paramref name="module"/>: the outbox and its error queue.</summary>
        public static string Outbox(ModuleBase module)
            => Pair(
                module,
                "errors",
                ModuleQueue.Outbox,
                sp => sp.GetRequiredService<IOutbox>(),
                ModuleQueue.OutboxErrors,
                sp => sp.GetRequiredService<IOutboxMonitor>().ErrorQueue);

        /// <summary>Describes the inbox pair of <paramref name="module"/>: the inbox and its poison queue.</summary>
        public static string Inbox(ModuleBase module)
            => Pair(
                module,
                "poison",
                ModuleQueue.Inbox,
                sp => sp.GetRequiredService<IInbox>(),
                ModuleQueue.PoisonQueue,
                sp => sp.GetRequiredService<IPoisonQueue>());

        /// <summary>Describes the worker inbox pair of <paramref name="module"/>, or <c>null</c> when it declares none.</summary>
        public static string? WorkerInbox(ModuleBase module)
            => module.HasWorkerInbox
                ? Pair(
                    module,
                    "poison",
                    ModuleQueue.WorkerInbox,
                    sp => sp.GetRequiredKeyedService<IInbox>(PolochonQueueKeys.Worker),
                    ModuleQueue.WorkerPoisonQueue,
                    sp => sp.GetRequiredKeyedService<IPoisonQueue>(PolochonQueueKeys.Worker))
                : null;

        /// <summary>Who relays the module's outbox: this process when it runs the event bus, another one otherwise.</summary>
        public static string Relay(bool eventBusHere)
            => eventBusHere ? "relayed here" : "relayed by another process";

        // A pair is in one technology (the queue-pair rule): name it once, e.g.
        // "SQL Server sql01/app/orders.OutboxMessages (errors sql01/app/orders.OutboxErrorMessages)".
        private static string Pair(ModuleBase module, string secondLabel, ModuleQueue first, Func<IServiceProvider, object> firstQueue, ModuleQueue second, Func<IServiceProvider, object> secondQueue)
        {
            var locations = module.ServiceProvider.GetServices<QueueLocation>().ToList();
            var main = Describe(module, locations, first, firstQueue);
            var other = Describe(module, locations, second, secondQueue);

            if (main.Location is null && other.Location is null && main.Text == other.Text)
            {
                return main.Text;
            }

            var otherText = main.Location is { } a && other.Location is { } b && string.Equals(a.Technology, b.Technology, StringComparison.Ordinal)
                ? b.Address
                : other.Text;
            return $"{main.Text} ({secondLabel} {otherText})";
        }

        private static (QueueLocation? Location, string Text) Describe(ModuleBase module, List<QueueLocation> locations, ModuleQueue queue, Func<IServiceProvider, object> resolve)
        {
            if (locations.LastOrDefault(x => x.Queue == queue) is { } location)
            {
                return (location, location.ToString());
            }

            try
            {
                return (null, resolve(module.ServiceProvider) switch
                {
                    MemoryOutbox or MemoryOutboxErrorQueue or MemoryInbox or MemoryPoisonQueue => "memory",
                    var other => other.GetType().Name,
                });
            }
            catch (Exception)
            {
                // Only a log line: never fail the startup for it.
                return (null, "unknown");
            }
        }
    }
}
