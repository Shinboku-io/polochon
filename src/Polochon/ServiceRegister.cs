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
        ///     .Host&lt;SalesModule&gt;(h => h.WithAutoInboxProcessing()));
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

            // The hosts start hosted services in registration order: the lifecycle service, which
            // initializes the modules, comes before every hosted service a module's builder adds
            // (e.g. an inbox processor) and before the event bus.
            _ = services
                .AddSingleton(builder.Options)
                .AddHostedService<LifecycleService>();

            configure?.Invoke(builder);
            CheckLocalModules(builder);

            _ = services
                .AddPolochonLogging()
                .AddPolochonUserIdentity()
                .AddSingleton<IPolochonDispatcher, PolochonRouter>();

            foreach (var registration in builder.Modules)
            {
                _ = services.AddSingleton<IModularModule>(sp => CreateModule(registration, builder.Options, sp));
            }

            if (builder.Options.EnableEventBus)
            {
                services.TryAddSingleton(new EventBusOptions());
                _ = services
                    .AddSingleton<EventBus>()
                    .AddHostedService(provider => provider.GetRequiredService<EventBus>());
            }

            return services;
        }

        /// <summary>
        /// A local module is known to this process alone, so it needs a host no other process shares
        /// modules with: one that runs the event bus (another process relaying its outbox would not
        /// know it) and knows no facade (the processes hosting them would not know it either).
        /// </summary>
        private static void CheckLocalModules(PolochonBuilder builder)
        {
            var local = builder.Modules.FirstOrDefault(module => module.IsLocal);
            if (local is null)
            {
                return;
            }

            var name = local.ModuleType.Name;
            if (!builder.Options.EnableEventBus)
            {
                throw new InvalidOperationException(
                    $"{name} is hosted without being declared (a local module, known to this process alone), but this host runs without the event bus: " +
                    $"the process relaying its outbox would not know it. Declare it (Declare<{name}>), or run the event bus here.");
            }

            var facade = builder.Modules.FirstOrDefault(module => module.IsFacade);
            if (facade is not null)
            {
                throw new InvalidOperationException(
                    $"{name} is hosted without being declared (a local module, known to this process alone), but this host shares modules with other processes " +
                    $"({facade.ModuleType.Name} is a facade here), which could not deliver events to it. Declare it (Declare<{name}>): every host knows every module.");
            }
        }

        private static ModuleBase CreateModule(ModuleRegistration registration, PolochonOptions options, IServiceProvider hostServices)
        {
            var module = registration.Create(hostServices);
            if (registration.IsFacade)
            {
                module.AsFacade();
            }

            // The host's provider is bound here so callbacks needing a host service reach it when the
            // module initializes. The declaration's callbacks run first, then the host's.
            Configure(module, registration.DeclarationCallbacks, hostServices);

            if (registration.IsDeclared && registration.IsHosted)
            {
                // Every other process knows a declared module through its declaration alone: the
                // host's callbacks must leave its queues as the declaration made them.
                QueueRegistrations? declared = null;
                module.AddConfigurator((services, _) => declared = QueueRegistrations.Capture(services));
                Configure(module, registration.HostCallbacks, hostServices);
                module.AddConfigurator((services, configured) => ThrowIfQueuesChanged(declared!, services, configured));
            }
            else if (registration.IsHosted)
            {
                Configure(module, registration.HostCallbacks, hostServices);
            }

            // Registered last, so the checks see the module's final queues.
            module.AddConfigurator((services, _) => AddStartupChecks(services, registration, options));

            return module;
        }

        private static void AddStartupChecks(IServiceCollection services, ModuleRegistration registration, PolochonOptions options)
        {
            if (registration.IsDeclared)
            {
                _ = services.AddSingleton<IModuleStartupCheck, DurableDeclarationCheck>();
            }

            if (registration.IsHosted && !options.EnableEventBus)
            {
                _ = services.AddSingleton<IModuleStartupCheck, DurableOutboxCheck>();
            }
        }

        private static void Configure(ModuleBase module, IEnumerable<Action<IServiceCollection, IModularModule, IServiceProvider>> callbacks, IServiceProvider hostServices)
        {
            foreach (var configure in callbacks)
            {
                module.AddConfigurator((moduleServices, configured) => configure(moduleServices, configured, hostServices));
            }
        }

        private static void ThrowIfQueuesChanged(QueueRegistrations declared, IServiceCollection services, ModuleBase module)
        {
            var changed = declared.ChangedIn(services).Select(type => type.Name).ToList();
            if (changed.Count > 0)
            {
                var type = module.GetType().Name;
                throw new InvalidOperationException(
                    $"Module '{module.Name}' is misconfigured: Host<{type}> registers its {string.Join(", ", changed)}, but the module is declared, " +
                    $"and every other process knows it through its declaration alone. Configure its infrastructure in Declare<{type}>.");
            }
        }
    }
}
