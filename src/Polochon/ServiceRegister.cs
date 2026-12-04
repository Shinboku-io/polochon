using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Modules;
using Polochon.Logging;
using Polochon.Mediation;
using Polochon.Messaging;
using Polochon.Modules;
using Polochon.Security;

namespace Polochon
{
    /// <summary>
    /// Registers Polochon services into the dependency injection container.
    /// </summary>
    public static class ServiceRegister
    {
        /// <summary>
        /// Adds Polochon to the host, with the modules it knows and how it runs them, e.g.
        /// <code>
        /// services.AddPolochon(p => p
        ///     .AddShopModules(configuration) // the shared declarations
        ///     .Host&lt;SalesModule&gt;(h => h.WithInboxProcessing()));
        /// </code>
        /// </summary>
        /// <remarks>
        /// Call it once per host. See <see cref="PolochonBuilder"/> for how a module is declared and
        /// hosted, and the rule every host follows: it knows every module.
        /// </remarks>
        /// <param name="services">The host's service collection.</param>
        /// <param name="configure">Describes the modules and how this process runs them, or <c>null</c> for none.</param>
        /// <returns>The same service collection, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="services"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">Polochon is already added to <paramref name="services"/>.</exception>
        public static IServiceCollection AddPolochon(this IServiceCollection services, Action<PolochonBuilder>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);

            if (services.Any(descriptor => descriptor.ServiceType == typeof(PolochonOptions)))
            {
                throw new InvalidOperationException("Polochon is already added: call AddPolochon once, describing every module in it.");
            }

            var builder = new PolochonBuilder(services);
            configure?.Invoke(builder);

            _ = services
                .AddSingleton(builder.Options)
                .AddPolochonLogging()
                .AddPolochonUserIdentity()
                .AddSingleton<IPolochonDispatcher, PolochonRouter>();

            foreach (var registration in builder.Modules)
            {
                _ = services.AddSingleton<IModularModule>(sp => CreateModule(registration, sp));
            }

            if (builder.Options.EnableEventBus)
            {
                services.TryAddSingleton(new EventBusOptions());
                _ = services
                    .AddSingleton<EventBus>()
                    .AddHostedService(provider => provider.GetRequiredService<EventBus>());
            }

            return services.AddHostedService<LifecycleService>();
        }

        private static ModuleBase CreateModule(ModuleRegistration registration, IServiceProvider hostServices)
        {
            var module = registration.Create(hostServices);
            if (registration.IsFacade)
            {
                module.AsFacade();
            }

            // The host's provider is bound here so callbacks needing a host service reach it when the
            // module initializes. The declaration's callbacks run first, then the host's.
            var callbacks = registration.IsHosted
                ? registration.DeclarationCallbacks.Concat(registration.HostCallbacks)
                : registration.DeclarationCallbacks;
            foreach (var configure in callbacks)
            {
                module.AddConfigurator((moduleServices, configured) => configure(moduleServices, configured, hostServices));
            }

            return module;
        }
    }
}
