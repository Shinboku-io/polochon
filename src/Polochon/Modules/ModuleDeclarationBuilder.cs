using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Modules;

namespace Polochon.Modules
{
    /// <summary>
    /// The builder given to <c>p.Declare&lt;TModule&gt;(m => ...)</c>: every callback goes to the declaration.
    /// </summary>
    internal sealed class ModuleDeclarationBuilder : IModuleDeclaration
    {
        private readonly ModuleRegistration registration;
        private readonly IServiceCollection hostServices;

        public ModuleDeclarationBuilder(ModuleRegistration registration, IServiceCollection hostServices)
        {
            this.registration = registration;
            this.hostServices = hostServices;
        }

        public Type ModuleType => registration.ModuleType;

        public IModuleDeclaration Configure(Action<IServiceCollection, IModularModule, IServiceProvider> configure)
            => ConfigureInfrastructure(configure);

        public IModuleDeclaration ConfigureInfrastructure(Action<IServiceCollection, IModularModule, IServiceProvider> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);
            registration.DeclarationCallbacks.Add(configure);
            return this;
        }

        public IModuleDeclaration ConfigureHostServices(Action<IServiceCollection> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);
            configure(hostServices);
            return this;
        }

        public IModuleDeclaration WithDurableInbox(Func<IServiceProvider, IInbox> inbox)
        {
            ArgumentNullException.ThrowIfNull(inbox);

            return ConfigureInfrastructure((services, _, _) =>
            {
                services.RemoveAll<IInbox>();
                _ = services.AddSingleton(inbox);
            });
        }

        public IModuleDeclaration WithWorker(Func<IWorkerDeclaration, IDurableWorkerDeclaration> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);
            if (registration.HasWorker)
            {
                throw new InvalidOperationException($"The worker inbox of {ModuleType.Name} is already declared: call WithWorker once.");
            }

            registration.HasWorker = true;

            // The pair's defaults first, so the worker inbox's own callbacks replace them.
            _ = ConfigureInfrastructure((services, _, _) => WorkerQueues.AddDefaults(services));
            _ = configure(new WorkerDeclarationBuilder(this))
                ?? throw new InvalidOperationException($"The worker inbox declaration of {ModuleType.Name} returned null: end it with a durable worker inbox, e.g. w => w.WithAzureQueueInbox(options).");
            return this;
        }

        /// <summary>The builder given to <c>m.WithWorker(w => ...)</c>: its callbacks go to the module's declaration.</summary>
        private sealed class WorkerDeclarationBuilder : IWorkerDeclaration, IDurableWorkerDeclaration
        {
            private readonly ModuleDeclarationBuilder declaration;

            public WorkerDeclarationBuilder(ModuleDeclarationBuilder declaration)
            {
                this.declaration = declaration;
            }

            public Type ModuleType => declaration.ModuleType;

            public IWorkerDeclaration ConfigureInfrastructure(Action<IServiceCollection, IModularModule, IServiceProvider> configure)
            {
                _ = declaration.ConfigureInfrastructure(configure);
                return this;
            }

            public IDurableWorkerDeclaration WithDurableInbox(Func<IServiceProvider, IInbox> inbox)
            {
                ArgumentNullException.ThrowIfNull(inbox);

                _ = declaration.ConfigureInfrastructure((services, _, _) =>
                {
                    services.RemoveAllKeyed<IInbox>(PolochonQueueKeys.Worker);
                    _ = services.AddKeyedSingleton(PolochonQueueKeys.Worker, (sp, _) => inbox(sp));
                });
                return this;
            }

            IDurableWorkerDeclaration IDurableWorkerDeclaration.ConfigureInfrastructure(Action<IServiceCollection, IModularModule, IServiceProvider> configure)
            {
                _ = declaration.ConfigureInfrastructure(configure);
                return this;
            }
        }
    }
}
