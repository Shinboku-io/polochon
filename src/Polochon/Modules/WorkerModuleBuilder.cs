using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Modules;

namespace Polochon.Modules
{
    /// <summary>
    /// The builder given to <c>p.Worker&lt;TModule&gt;(w => ...)</c>: every callback runs only where
    /// the module runs as a Worker.
    /// </summary>
    internal sealed class WorkerModuleBuilder : IWorkerModuleBuilder
    {
        private readonly IServiceCollection hostServices;

        public WorkerModuleBuilder(ModuleRegistration registration, IServiceCollection hostServices)
        {
            Registration = registration;
            this.hostServices = hostServices;
        }

        /// <summary>The module's registration, for the extensions setting how its worker inbox is processed.</summary>
        public ModuleRegistration Registration { get; }

        public Type ModuleType => Registration.ModuleType;

        public IWorkerModuleBuilder Configure(Action<IServiceCollection, IModularModule, IServiceProvider> configure)
            => ConfigureModule(configure);

        public IWorkerModuleBuilder ConfigureModule(Action<IServiceCollection, IModularModule, IServiceProvider> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);
            Registration.RunCallbacks.Add(configure);
            return this;
        }

        public IWorkerModuleBuilder ConfigureHostServices(Action<IServiceCollection> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);
            configure(hostServices);
            return this;
        }
    }
}
