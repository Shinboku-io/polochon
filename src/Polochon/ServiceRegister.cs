using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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
        ///     .Host&lt;SalesModule&gt;());
        /// </code>
        /// </summary>
        /// <remarks>
        /// Call it once per host. See <see cref="PolochonBuilder"/> for how a module is declared and run,
        /// and the rule every host follows: it knows every module. Every module run as a Host gets a message
        /// pump on its inbox (an <see cref="InboxProcessor"/>), unless <c>WithoutInboxProcessing</c> turns it
        /// off; every Worker with continuous processing gets one on its worker inbox.
        /// </remarks>
        /// <param name="services">The host's service collection.</param>
        /// <param name="configure">Describes the modules and how this process runs them, or <c>null</c> for none.</param>
        /// <returns>The same service collection, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="services"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">
        /// Polochon is already added to <paramref name="services"/>; a module runs as a Worker without a
        /// declared worker inbox; or a local module (run without being declared) runs in a host without the
        /// event bus, or next to facades.
        /// </exception>
        public static IServiceCollection AddPolochon(this IServiceCollection services, Action<PolochonBuilder>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);

            if (services.Any(descriptor => descriptor.ServiceType == typeof(PolochonOptions)))
            {
                throw new InvalidOperationException("Polochon is already added: call AddPolochon once, describing every module in it.");
            }

            var builder = new PolochonBuilder(services);

            // The hosts start hosted services in registration order: the lifecycle service, which
            // initializes the modules, comes before every message pump and before the event bus.
            _ = services
                .AddSingleton(builder.Options)
                .AddHostedService<LifecycleService>();

            configure?.Invoke(builder);
            CheckWorkers(builder);
            CheckLocalModules(builder);

            _ = services
                .AddPolochonLogging()
                .AddPolochonUserIdentity()
                .AddSingleton<IPolochonDispatcher, PolochonRouter>();

            foreach (var registration in builder.Modules)
            {
                _ = services
                    .AddSingleton<IModularModule>(sp => CreateModule(registration, builder.Options, sp))
                    .AddSingleton(new ModuleRun(registration.ModuleType, registration.Mode, registration.Processing is not null));
                AddMessagePump(services, registration);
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

        // A Host's inbox pump, or a continuous Worker's: one per module. Not AddHostedService, whose
        // TryAddEnumerable keeps one InboxProcessor per host and would drop every module's but the first.
        private static void AddMessagePump(IServiceCollection services, ModuleRegistration registration)
        {
            if (registration.Processing is not { } options)
            {
                return;
            }

            var moduleType = registration.ModuleType;
            var worker = registration.Mode == ModuleMode.Worker;
            _ = services.AddSingleton<IHostedService>(sp => new InboxProcessor(
                sp.GetServices<IModularModule>().OfType<ModuleBase>().Single(module => module.GetType() == moduleType),
                options,
                sp.GetRequiredService<ILogger<InboxProcessor>>(),
                worker));
        }

        /// <summary>
        /// A Worker processes its module's worker inbox: the module must be declared with one, so every
        /// process knows where the module's worker messages go.
        /// </summary>
        private static void CheckWorkers(PolochonBuilder builder)
        {
            var worker = builder.Modules.FirstOrDefault(module => module.Mode == ModuleMode.Worker && !module.HasWorker);
            if (worker is not null)
            {
                var name = worker.ModuleType.Name;
                throw new InvalidOperationException(
                    $"{name} runs as a Worker, but it is not declared with a worker inbox, the only queue a Worker processes: declare one (Declare<{name}>(m => m.WithWorker(w => w.WithAzureQueueInbox(options)))), or host the module (Host<{name}>).");
            }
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
            else if (registration.Mode == ModuleMode.Worker)
            {
                module.AsWorker();
            }

            if (registration.IsLocal && module.HandlesWorkerMessages)
            {
                var type = registration.ModuleType.Name;
                throw new InvalidOperationException(
                    $"Module '{module.Name}' has worker message handlers, but it is hosted without being declared (a local module), so it has no worker inbox: " +
                    $"declare it with one (Declare<{type}>(m => m.WithWorker(...))), and run a Worker for it (Worker<{type}>) in another process.");
            }

            // The host's provider is bound here so callbacks needing a host service reach it when the
            // module initializes. The declaration's callbacks run first, then the Host's or Worker's.
            Configure(module, registration.DeclarationCallbacks, hostServices);

            if (registration.IsDeclared && registration.Mode is not null)
            {
                // Every other process knows a declared module through its declaration alone: the
                // Host's or Worker's callbacks must leave its queues as the declaration made them.
                QueueRegistrations? declared = null;
                module.AddConfigurator((services, _) => declared = QueueRegistrations.Capture(services));
                Configure(module, registration.RunCallbacks, hostServices);
                module.AddConfigurator((services, configured) => ThrowIfQueuesChanged(declared!, services, configured, registration.Mode.Value));
            }
            else if (registration.Mode is not null)
            {
                Configure(module, registration.RunCallbacks, hostServices);
            }

            // Registered last, so the checks see the module's final queues.
            module.AddConfigurator((services, _) => AddStartupChecks(services, registration, options));

            return module;
        }

        private static void AddStartupChecks(IServiceCollection services, ModuleRegistration registration, PolochonOptions options)
        {
            if (registration.IsDeclared)
            {
                _ = services.AddSingleton<IModuleStartupCheck, InboxPairCheck>();
            }

            // Nothing reads the inbox of a facade or a Worker in this process: the event bus must not
            // deliver to this process's memory.
            if (options.EnableEventBus && (registration.IsFacade || registration.Mode == ModuleMode.Worker))
            {
                _ = services.AddSingleton<IModuleStartupCheck>(new UnreadInboxCheck(registration.IsFacade ? "a facade" : "run as a Worker"));
            }

            if (registration.Mode is not null && !options.EnableEventBus)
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

        private static void ThrowIfQueuesChanged(QueueRegistrations declared, IServiceCollection services, ModuleBase module, ModuleMode mode)
        {
            var changed = declared.ChangedIn(services).Select(type => type.Name).ToList();
            if (changed.Count > 0)
            {
                var type = module.GetType().Name;
                throw new InvalidOperationException(
                    $"Module '{module.Name}' is misconfigured: {mode}<{type}> registers its {string.Join(", ", changed)}, but the module is declared, " +
                    $"and every other process knows it through its declaration alone. Configure its infrastructure in Declare<{type}>.");
            }
        }
    }
}
