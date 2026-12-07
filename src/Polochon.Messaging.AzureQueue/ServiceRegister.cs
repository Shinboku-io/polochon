using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Messaging.Administration;
using Polochon.Abstractions.Modules;
using Polochon.Messaging.AzureQueue.Proxy;

namespace Polochon.Messaging.AzureQueue
{
    /// <summary>
    /// Lets a module swap its default in-memory <see cref="IInbox"/> and <see cref="IPoisonQueue"/>
    /// (see <c>MemoryInbox</c>/<c>MemoryPoisonQueue</c>) for ones backed by Azure Storage Queues - on its
    /// declaration, or on its host builder for a local module - and give its declaration a worker inbox
    /// pair backed by Azure Storage Queues.
    /// </summary>
    public static class ServiceRegister
    {
        /// <summary>
        /// Gives a declared module an <see cref="AzureQueueInbox"/> and an <see cref="AzureQueuePoisonQueue"/>
        /// (the <see cref="PersistentInboxOptions.PoisonQueueName"/> queue), e.g.
        /// <c>p.Declare&lt;SalesModule&gt;(m => m.WithAzureQueueInbox(options))</c>. The inbox and
        /// its poison queue are a pair: the inbox dead-letters to the Azure poison queue.
        /// </summary>
        /// <remarks>
        /// Queue names left <c>null</c> in <paramref name="options"/> are named after the module:
        /// <c>{module}-inbox</c> and <c>{module}-poison</c>, in kebab-case. <paramref name="options"/> itself
        /// is never changed, so one instance can serve every module. Polochon never creates the queues.
        /// </remarks>
        /// <param name="builder">The module's declaration.</param>
        /// <param name="options">Connects the module's inbox and poison queue to an Azure Storage Queue account.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="options"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid - see <see cref="PersistentInboxOptions"/>.</exception>
        public static IModuleDeclaration WithAzureQueueInbox(this IModuleDeclaration builder, PersistentInboxOptions options)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(options);

            // Fail at registration, not when the module first resolves its inbox.
            options.Validate();

            return builder
                .ConfigureInfrastructure((services, module, hostServices) => AddAzureQueuePair(services, options.For(module.Name)))
                .WithDurableInbox(sp => CreateInbox(sp, sp.GetRequiredService<ModuleInboxOptions>().Options, sp.GetRequiredService<IPoisonQueue>()));
        }

        /// <summary>
        /// Gives a declared module a worker inbox and its poison queue, both Azure Storage Queues, e.g.
        /// <c>m.WithWorker(w => w.WithAzureQueueInbox(options))</c>: registered in the module's container as
        /// keyed services (<see cref="PolochonQueueKeys.Worker"/>). The worker inbox dead-letters to the worker
        /// poison queue.
        /// </summary>
        /// <remarks>
        /// Queue names left <c>null</c> in <paramref name="options"/> are named after the module:
        /// <c>{module}-worker</c> and <c>{module}-worker-poison</c>, in kebab-case - not the inbox pair's
        /// defaults, so the same instance can serve both pairs. Names set in <paramref name="options"/> win:
        /// give the worker inbox pair an instance of its own then. Polochon never creates the queues.
        /// </remarks>
        /// <param name="builder">The module's worker inbox declaration.</param>
        /// <param name="options">Connects the worker inbox and its poison queue to an Azure Storage Queue account.</param>
        /// <returns>The worker inbox declaration, now durable.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="options"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid - see <see cref="PersistentInboxOptions"/>.</exception>
        public static IDurableWorkerDeclaration WithAzureQueueInbox(this IWorkerDeclaration builder, PersistentInboxOptions options)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(options);

            options.Validate();

            return builder
                .ConfigureInfrastructure((services, module, hostServices) => AddAzureQueueWorkerPair(services, options.ForWorker(module.Name)))
                .WithDurableInbox(sp => CreateInbox(
                    sp,
                    sp.GetRequiredService<ModuleWorkerInboxOptions>().Options,
                    sp.GetRequiredKeyedService<IPoisonQueue>(PolochonQueueKeys.Worker)));
        }

        /// <summary>
        /// Gives a local module (hosted, not declared) an <see cref="AzureQueueInbox"/> and an
        /// <see cref="AzureQueuePoisonQueue"/> - see <see cref="WithAzureQueueInbox(IModuleDeclaration, PersistentInboxOptions)"/>.
        /// A declared module gets its inbox from its declaration instead.
        /// </summary>
        /// <param name="builder">The local module's host builder.</param>
        /// <param name="options">Connects the module's inbox and poison queue to an Azure Storage Queue account.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="options"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid - see <see cref="PersistentInboxOptions"/>.</exception>
        public static IHostedModuleBuilder WithAzureQueueInbox(this IHostedModuleBuilder builder, PersistentInboxOptions options)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(options);

            options.Validate();

            return builder.ConfigureModule((services, module, hostServices) =>
            {
                var moduleOptions = options.For(module.Name);
                AddAzureQueuePair(services, moduleOptions);
                services.RemoveAll<IInbox>();
                _ = services.AddSingleton(sp => CreateInbox(sp, moduleOptions, sp.GetRequiredService<IPoisonQueue>()));
            });
        }

        // The poison queue, the module's resolved options its inbox is created from, and where both queues are.
        private static void AddAzureQueuePair(IServiceCollection services, PersistentInboxOptions options)
        {
            services.AddAzureQueueProxy();
            services.RemoveAll<IPoisonQueue>();
            services.RemoveAll<ModuleInboxOptions>();
            RemoveLocations(services, ModuleQueue.Inbox, ModuleQueue.PoisonQueue);

            _ = services.AddSingleton(new ModuleInboxOptions(options));
            _ = services.AddSingleton(AzureQueueNames.Location(ModuleQueue.Inbox, options.QueueEndpoint, options.InboxQueueName!));
            _ = services.AddSingleton(AzureQueueNames.Location(ModuleQueue.PoisonQueue, options.QueueEndpoint, options.PoisonQueueName!));

            _ = services.AddSingleton(sp => new AzureQueuePoisonQueue(
                sp.GetRequiredService<IQueueClientProxyFactory>(),
                options,
                sp.GetRequiredService<ILogger<AzureQueuePoisonQueue>>()));
            _ = services.AddSingleton<IPoisonQueue>(sp => sp.GetRequiredService<AzureQueuePoisonQueue>());
        }

        // The worker pair's poison queue, keyed, the options its worker inbox is created from, and where both queues are.
        private static void AddAzureQueueWorkerPair(IServiceCollection services, PersistentInboxOptions options)
        {
            services.AddAzureQueueProxy();
            services.RemoveAllKeyed<IPoisonQueue>(PolochonQueueKeys.Worker);
            services.RemoveAll<ModuleWorkerInboxOptions>();
            RemoveLocations(services, ModuleQueue.WorkerInbox, ModuleQueue.WorkerPoisonQueue);

            _ = services.AddSingleton(new ModuleWorkerInboxOptions(options));
            _ = services.AddSingleton(AzureQueueNames.Location(ModuleQueue.WorkerInbox, options.QueueEndpoint, options.InboxQueueName!));
            _ = services.AddSingleton(AzureQueueNames.Location(ModuleQueue.WorkerPoisonQueue, options.QueueEndpoint, options.PoisonQueueName!));
            _ = services.AddKeyedSingleton<IPoisonQueue>(PolochonQueueKeys.Worker, (sp, _) => new AzureQueuePoisonQueue(
                sp.GetRequiredService<IQueueClientProxyFactory>(),
                options,
                sp.GetRequiredService<ILogger<AzureQueuePoisonQueue>>()));
        }

        // Replaces where a pair registered before said it was, never another queue's location.
        private static void RemoveLocations(IServiceCollection services, params ModuleQueue[] queues)
        {
            foreach (var stale in services.Where(x => x.ServiceType == typeof(QueueLocation) && !x.IsKeyedService && x.ImplementationInstance is QueueLocation location && queues.Contains(location.Queue)).ToList())
            {
                _ = services.Remove(stale);
            }
        }

        // An inbox dead-letters through its poison queue: the Azure one registered with it.
        private static IInbox CreateInbox(IServiceProvider services, PersistentInboxOptions options, IPoisonQueue poisonQueue)
            => new AzureQueueInbox(
                services.GetRequiredService<IQueueClientProxyFactory>(),
                options,
                poisonQueue,
                services.GetRequiredService<ILogger<AzureQueueInbox>>(),
                services.GetService<TimeProvider>());

        // A module's options, its queue names resolved: registered in its services for its inbox's factory.
        private sealed record ModuleInboxOptions(PersistentInboxOptions Options);

        // The options of a module's worker inbox pair, its queue names resolved.
        private sealed record ModuleWorkerInboxOptions(PersistentInboxOptions Options);
    }
}
