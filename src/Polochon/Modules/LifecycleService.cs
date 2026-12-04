using Microsoft.Extensions.Hosting;
using Polochon.Abstractions.Modules;

namespace Polochon.Modules
{
    internal class LifecycleService : IHostedService
    {
        private readonly IEnumerable<IModularModule> modules;

        public LifecycleService(IEnumerable<IModularModule> modules)
        {
            this.modules = modules;
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            // Destinations are told apart by name: two modules sharing one (e.g. a module and its
            // inbox facade) would each receive the other's events.
            var duplicate = modules.GroupBy(x => x.Name, StringComparer.Ordinal).FirstOrDefault(x => x.Count() > 1);
            if (duplicate is not null)
            {
                throw new InvalidOperationException($"Several modules are named '{duplicate.Key}': register each module once, either hosted (AddModule) or as an inbox facade (AddInboxFacade).");
            }

            foreach (var module in modules)
            {
                await module.InitializeAsync();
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