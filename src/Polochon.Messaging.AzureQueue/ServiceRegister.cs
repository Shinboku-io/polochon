using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Modules;
using Polochon.Messaging.AzureQueue.Proxy;

namespace Polochon.Messaging.AzureQueue
{
    /// <summary>
    /// Lets a module swap its default in-memory <see cref="IInbox"/> and <see cref="IPoisonQueue"/>
    /// (see <c>MemoryInbox</c>/<c>MemoryPoisonQueue</c>) for ones backed by an Azure Storage Queue:
    /// the durable inbox a declared module ends its declaration with, or a local module's inbox.
    /// </summary>
    public static class ServiceRegister
    {
        /// <summary>
        /// Gives a declared module an <see cref="AzureQueueInbox"/> and an <see cref="AzureQueuePoisonQueue"/>
        /// (the <see cref="PersistentInboxOptions.PoisonQueueName"/> queue), ending its declaration,
        /// e.g. <c>p.Declare&lt;SalesModule&gt;(m => m.WithAzureQueueInbox(options))</c>. The inbox
        /// dead-letters through the module's poison queue: register another one afterwards (e.g.
        /// <c>WithSqlServerPoisonQueue</c>) to replace the Azure one.
        /// </summary>
        /// <param name="builder">The module's declaration, before its inbox is chosen.</param>
        /// <param name="options">Connects the module's inbox and poison queue to an Azure Storage Queue account.</param>
        /// <returns>The declaration, now durable.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="options"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid - see <see cref="PersistentInboxOptions"/>.</exception>
        public static IDurableModuleDeclaration WithAzureQueueInbox(this IModuleInboxChoice builder, PersistentInboxOptions options)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(options);

            // Fail at registration, not when the module first resolves its inbox.
            options.Validate();

            return builder
                .ConfigureInfrastructure((services, _, _) => AddAzureQueuePoisonQueue(services, options))
                .WithDurableInbox(sp => CreateInbox(sp, options));
        }

        /// <summary>
        /// Gives a local module (hosted, not declared) an <see cref="AzureQueueInbox"/> and an
        /// <see cref="AzureQueuePoisonQueue"/> - see <see cref="WithAzureQueueInbox(IModuleInboxChoice, PersistentInboxOptions)"/>.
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

            return builder.ConfigureModule((services, _, _) =>
            {
                AddAzureQueuePoisonQueue(services, options);
                services.RemoveAll<IInbox>();
                _ = services.AddSingleton(sp => CreateInbox(sp, options));
            });
        }

        private static void AddAzureQueuePoisonQueue(IServiceCollection services, PersistentInboxOptions options)
        {
            services.AddAzureQueueProxy();
            services.RemoveAll<IPoisonQueue>();

            _ = services.AddSingleton(sp => new AzureQueuePoisonQueue(
                sp.GetRequiredService<IQueueClientProxyFactory>(),
                options,
                sp.GetRequiredService<ILogger<AzureQueuePoisonQueue>>()));
            _ = services.AddSingleton<IPoisonQueue>(sp => sp.GetRequiredService<AzureQueuePoisonQueue>());
        }

        // The inbox dead-letters through whichever poison queue the module ends up with (e.g. a SQL
        // Server one registered after this).
        private static IInbox CreateInbox(IServiceProvider services, PersistentInboxOptions options)
            => new AzureQueueInbox(
                services.GetRequiredService<IQueueClientProxyFactory>(),
                options,
                services.GetRequiredService<IPoisonQueue>(),
                services.GetRequiredService<ILogger<AzureQueueInbox>>(),
                services.GetService<TimeProvider>());
    }
}
