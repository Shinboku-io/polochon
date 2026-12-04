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
    /// (see <c>MemoryInbox</c>/<c>MemoryPoisonQueue</c>) for ones backed by an Azure Storage Queue.
    /// Module-level only - like <c>Polochon.Persistence.SqlServer</c>'s <c>WithSqlServer()</c>, and
    /// unlike <c>Polochon.Serilog</c>'s host-level <c>WithSerilog()</c> - because <see cref="IInbox"/>
    /// and <see cref="IPoisonQueue"/> are always registered per module (see <c>AddDispatcher</c>),
    /// never at the host level.
    /// </summary>
    public static class ServiceRegister
    {
        /// <summary>
        /// Swaps this module's default in-memory <see cref="IInbox"/> and <see cref="IPoisonQueue"/>
        /// for an <see cref="AzureQueueInbox"/> and an <see cref="AzureQueuePoisonQueue"/> (the
        /// <see cref="PersistentInboxOptions.PoisonQueueName"/> queue). The inbox dead-letters through
        /// the module's poison queue: register another one afterwards (e.g. a SQL Server one) to
        /// replace the Azure one. Queues a callback (via
        /// <see cref="IModularModuleBuilder{TModule}.ConfigureModule"/>) that runs after the
        /// module's own default registration, so it always wins.
        /// </summary>
        /// <typeparam name="TModule">The module type this builder was created for.</typeparam>
        /// <param name="builder">The module builder to configure.</param>
        /// <param name="options">Connects this module's inbox and poison queue to a specific Azure Storage Queue account.</param>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="options"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid - see <see cref="PersistentInboxOptions"/>.</exception>
        public static IModularModuleBuilder<TModule> WithAzureQueueInbox<TModule>(
            this IModularModuleBuilder<TModule> builder,
            PersistentInboxOptions options)
            where TModule : IModularModule
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(options);

            // Fail at registration, not when the module first resolves its inbox.
            options.Validate();

            return builder.ConfigureModule((services, _, _) =>
            {
                services.AddAzureQueueProxy();

                services.RemoveAll<IInbox>();
                services.RemoveAll<IPoisonQueue>();

                services.AddSingleton(sp => new AzureQueuePoisonQueue(
                    sp.GetRequiredService<IQueueClientProxyFactory>(),
                    options,
                    sp.GetRequiredService<ILogger<AzureQueuePoisonQueue>>()));
                services.AddSingleton<IPoisonQueue>(sp => sp.GetRequiredService<AzureQueuePoisonQueue>());

                // The inbox dead-letters through whichever poison queue the module ends up with
                // (e.g. a SQL Server one registered after this).
                services.AddSingleton(sp => new AzureQueueInbox(
                    sp.GetRequiredService<IQueueClientProxyFactory>(),
                    options,
                    sp.GetRequiredService<IPoisonQueue>(),
                    sp.GetRequiredService<ILogger<AzureQueueInbox>>(),
                    sp.GetService<TimeProvider>()));
                services.AddSingleton<IInbox>(sp => sp.GetRequiredService<AzureQueueInbox>());
            });
        }
    }
}
