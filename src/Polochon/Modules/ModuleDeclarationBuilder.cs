using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Modules;

namespace Polochon.Modules
{
    /// <summary>
    /// The builder given to <c>p.Declare&lt;TModule&gt;(m => ...)</c>, before and after its durable
    /// inbox is chosen: every callback goes to the declaration.
    /// </summary>
    internal sealed class ModuleDeclarationBuilder : IModuleInboxChoice, IDurableModuleDeclaration
    {
        private readonly ModuleRegistration registration;
        private readonly IServiceCollection hostServices;

        public ModuleDeclarationBuilder(ModuleRegistration registration, IServiceCollection hostServices)
        {
            this.registration = registration;
            this.hostServices = hostServices;
        }

        public Type ModuleType => registration.ModuleType;

        public IDurableModuleDeclaration WithDurableInbox(Func<IServiceProvider, IInbox> inbox)
        {
            ArgumentNullException.ThrowIfNull(inbox);

            Add((services, _, _) =>
            {
                services.RemoveAll<IInbox>();
                _ = services.AddSingleton(inbox);
            });
            return this;
        }

        IModuleInboxChoice IModuleBuilder<IModuleInboxChoice>.Configure(Action<IServiceCollection, IModularModule, IServiceProvider> configure)
            => Add(configure);

        IModuleInboxChoice IModuleBuilder<IModuleInboxChoice>.ConfigureHostServices(Action<IServiceCollection> configure)
            => AddHostServices(configure);

        IModuleInboxChoice IModuleInboxChoice.ConfigureInfrastructure(Action<IServiceCollection, IModularModule, IServiceProvider> configure)
            => Add(configure);

        IDurableModuleDeclaration IModuleBuilder<IDurableModuleDeclaration>.Configure(Action<IServiceCollection, IModularModule, IServiceProvider> configure)
            => Add(configure);

        IDurableModuleDeclaration IModuleBuilder<IDurableModuleDeclaration>.ConfigureHostServices(Action<IServiceCollection> configure)
            => AddHostServices(configure);

        IDurableModuleDeclaration IDurableModuleDeclaration.ConfigureInfrastructure(Action<IServiceCollection, IModularModule, IServiceProvider> configure)
            => Add(configure);

        private ModuleDeclarationBuilder Add(Action<IServiceCollection, IModularModule, IServiceProvider> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);
            registration.DeclarationCallbacks.Add(configure);
            return this;
        }

        private ModuleDeclarationBuilder AddHostServices(Action<IServiceCollection> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);
            configure(hostServices);
            return this;
        }
    }
}
