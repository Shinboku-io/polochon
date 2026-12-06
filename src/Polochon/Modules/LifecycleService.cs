using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Modules;

namespace Polochon.Modules
{
    internal class LifecycleService : IHostedService
    {
        private readonly IEnumerable<IModularModule> modules;
        private readonly IEnumerable<ModuleRun> runs;
        private readonly PolochonOptions options;
        private readonly ILogger<LifecycleService> logger;

        public LifecycleService(IEnumerable<IModularModule> modules, IEnumerable<ModuleRun> runs, PolochonOptions options, ILogger<LifecycleService> logger)
        {
            this.modules = modules;
            this.runs = runs;
            this.options = options;
            this.logger = logger;
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            // Destinations are told apart by name: two modules sharing one (e.g. two module types
            // given the same name) would each receive the other's events.
            var duplicate = modules.GroupBy(x => x.Name, StringComparer.Ordinal).FirstOrDefault(x => x.Count() > 1);
            if (duplicate is not null)
            {
                throw new InvalidOperationException($"Several modules are named '{duplicate.Key}': give each module a name of its own.");
            }

            foreach (var module in modules)
            {
                await module.InitializeAsync();
            }

            ThrowIfQueuesAreShared(modules);

            LogTopology();
        }

        // Say how each module runs here, where its queues are and who relays its outbox: an inbox nothing
        // reads, or an outbox nothing relays, fills up silently.
        private void LogTopology()
        {
            if (!logger.IsEnabled(LogLevel.Information))
            {
                return;
            }

            var byType = runs.ToDictionary(run => run.ModuleType);
            var relay = ModuleTopology.Relay(options.EnableEventBus);
            foreach (var module in modules)
            {
                var mode = byType.TryGetValue(module.GetType(), out var run) ? run.Describe() : "facade";
                if (module is not ModuleBase described)
                {
                    logger.LogInformation("Module {Module}: {Mode}; outbox {Relay}", module.Name, mode, relay);
                    continue;
                }

                var outbox = ModuleTopology.Outbox(described);
                var inbox = ModuleTopology.Inbox(described);
                if (ModuleTopology.WorkerInbox(described) is { } workerInbox)
                {
                    logger.LogInformation(
                        "Module {Module}: {Mode}; outbox {Outbox}, {Relay}; inbox {Inbox}; worker inbox {WorkerInbox}",
                        module.Name,
                        mode,
                        outbox,
                        relay,
                        inbox,
                        workerInbox);
                }
                else
                {
                    logger.LogInformation("Module {Module}: {Mode}; outbox {Outbox}, {Relay}; inbox {Inbox}", module.Name, mode, outbox, relay, inbox);
                }
            }
        }

        // A queue belongs to one module, and serves one purpose: two modules reading one inbox would each
        // take the other's messages, a shared dead-letter queue would requeue one module's messages into
        // the other, and an inbox shared with the module's worker inbox would mix events and worker messages.
        private static void ThrowIfQueuesAreShared(IEnumerable<IModularModule> modules)
        {
            var shared = modules
                .SelectMany(module => (module is ModuleBase hosted ? hosted.ServiceProvider.GetServices<QueueLocation>() : []).Select(location => (Module: module.Name, Location: location)))
                .GroupBy(x => (x.Location.Technology, x.Location.Address), new LocationComparer())
                .FirstOrDefault(x => x.Select(y => (y.Module, y.Location.Queue)).Distinct().Count() > 1);

            if (shared is not null)
            {
                var uses = string.Join(", ", shared.Select(x => $"module '{x.Module}' ({x.Location.Queue})"));
                throw new InvalidOperationException(
                    $"The {shared.Key.Technology} queue {shared.Key.Address} is used by {uses}: give each module queues of its own, one per purpose (e.g. leave their names unset, so they are named after the module and the queue).");
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            foreach (var module in modules)
            {
                await module.DisposeAsync();
            }
        }

        private sealed class LocationComparer : IEqualityComparer<(string Technology, string Address)>
        {
            public bool Equals((string Technology, string Address) x, (string Technology, string Address) y)
                => StringComparer.OrdinalIgnoreCase.Equals(x.Technology, y.Technology) && StringComparer.OrdinalIgnoreCase.Equals(x.Address, y.Address);

            public int GetHashCode((string Technology, string Address) obj)
                => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Technology), StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Address));
        }
    }
}