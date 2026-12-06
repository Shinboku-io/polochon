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
        private readonly ILogger<LifecycleService> logger;

        public LifecycleService(IEnumerable<IModularModule> modules, IEnumerable<ModuleRun> runs, ILogger<LifecycleService> logger)
        {
            this.modules = modules;
            this.runs = runs;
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

            // Say how each module runs here: an inbox nothing reads here fills up silently.
            var byType = runs.ToDictionary(run => run.ModuleType);
            foreach (var module in modules)
            {
                logger.LogInformation(
                    "Module {Module} runs here as: {Mode}",
                    module.Name,
                    byType.TryGetValue(module.GetType(), out var run) ? run.Describe() : "facade");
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