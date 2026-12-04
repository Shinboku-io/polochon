using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Modules;

namespace Polochon.Modules
{
    /// <summary>
    /// The builder given to <c>p.Host&lt;TModule&gt;(h => ...)</c>: every callback runs only where
    /// the module runs.
    /// </summary>
    internal sealed class HostedModuleBuilder : IHostedModuleBuilder
    {
        private readonly ModuleRegistration registration;
        private readonly IServiceCollection hostServices;

        public HostedModuleBuilder(ModuleRegistration registration, IServiceCollection hostServices)
        {
            this.registration = registration;
            this.hostServices = hostServices;
        }

        public Type ModuleType => registration.ModuleType;

        public IHostedModuleBuilder Configure(Action<IServiceCollection, IModularModule, IServiceProvider> configure)
            => ConfigureModule(configure);

        public IHostedModuleBuilder ConfigureModule(Action<IServiceCollection, IModularModule, IServiceProvider> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);
            registration.HostCallbacks.Add(configure);
            return this;
        }

        public IHostedModuleBuilder ConfigureHostServices(Action<IServiceCollection> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);
            configure(hostServices);
            return this;
        }
    }
}
