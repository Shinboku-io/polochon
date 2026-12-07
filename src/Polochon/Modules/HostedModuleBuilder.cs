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
        private readonly IServiceCollection hostServices;

        public HostedModuleBuilder(ModuleRegistration registration, IServiceCollection hostServices)
        {
            Registration = registration;
            this.hostServices = hostServices;
        }

        /// <summary>The module's registration, for the extensions setting how its inbox is processed.</summary>
        public ModuleRegistration Registration { get; }

        public Type ModuleType => Registration.ModuleType;

        public IHostedModuleBuilder Configure(Action<IServiceCollection, IModularModule, IServiceProvider> configure)
            => ConfigureModule(configure);

        public IHostedModuleBuilder ConfigureModule(Action<IServiceCollection, IModularModule, IServiceProvider> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);
            Registration.RunCallbacks.Add(configure);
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
