using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.Modules;
using Polochon.Messaging;

namespace Polochon.Modules
{
    internal class LifecycleService : IHostedService
    {
        private readonly IEnumerable<IModularModule> modules;
        private readonly IEnumerable<AutoInboxProcessing> automaticInboxes;
        private readonly ILogger<LifecycleService> logger;

        public LifecycleService(IEnumerable<IModularModule> modules, IEnumerable<AutoInboxProcessing> automaticInboxes, ILogger<LifecycleService> logger)
        {
            this.modules = modules;
            this.automaticInboxes = automaticInboxes;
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

            // An inbox nothing reads here fills up silently: say which ones wait for a drain.
            foreach (var module in AutoInboxProcessing.ProcessedOnRequest(modules, automaticInboxes))
            {
                logger.LogInformation(
                    "The inbox of module {Module} is not processed automatically in this process: it is processed when drained (DrainInboxesAsync, RunInboxDrainAsync), or add WithAutoInboxProcessing",
                    module.Name);
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            foreach (var module in modules)
            {
                await module.DisposeAsync();
            }
        }
    }
}