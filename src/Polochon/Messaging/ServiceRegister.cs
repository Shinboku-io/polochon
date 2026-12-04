using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.Messaging.Administration;
using Polochon.Abstractions.Modules;
using Polochon.Modules;

namespace Polochon.Messaging
{
    /// <summary>
    /// Provides extension methods for activating per-module inbox processing and queue administration.
    /// </summary>
    public static class ServiceRegister
    {
        /// <summary>
        /// Activates this module's inbox processing: registers a per-module <see cref="InboxProcessor"/>
        /// that, on a fixed clock, reads every integration event buffered in this module's inbox and
        /// republishes it through the module's own notification pipeline.
        /// </summary>
        /// <remarks>
        /// Opt-in, and per module, deliberately: a process should only ever consume the inbox of the
        /// module(s) it actually hosts - see the remarks on <see cref="InboxProcessor"/>. Hence on
        /// <c>Host</c> only, e.g. <c>p.Host&lt;TModule&gt;(h => h.WithInboxProcessing())</c>.
        /// </remarks>
        /// <param name="builder">The hosted module's builder.</param>
        /// <param name="clock">How often to read the module's inbox. Defaults to <see cref="InboxProcessor.DefaultClock"/>.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        public static IHostedModuleBuilder WithInboxProcessing(this IHostedModuleBuilder builder, TimeSpan? clock = null)
        {
            ArgumentNullException.ThrowIfNull(builder);

            var interval = clock ?? InboxProcessor.DefaultClock;
            var moduleType = builder.ModuleType;

            return builder.ConfigureHostServices(services =>
                services.AddHostedService(sp => new InboxProcessor(
                    HostedModule(sp, moduleType),
                    interval,
                    sp.GetRequiredService<ILogger<InboxProcessor>>())));
        }

        /// <summary>
        /// Activates this module's inbox processing as configured by <paramref name="options"/>:
        /// registers a per-module <see cref="InboxProcessor"/> that reads every integration event
        /// buffered in this module's inbox - on a fixed clock, or only when this process delivers
        /// one (see <see cref="InboxProcessingMode"/>) - and republishes it through the module's own
        /// notification pipeline.
        /// </summary>
        /// <remarks>
        /// Use <see cref="InboxProcessingMode.InProcess"/> when every module publishing to this one
        /// runs in the same process (a modular monolith): a persistent inbox (e.g. an Azure Storage
        /// Queue) is then only read when a message is actually delivered, instead of every
        /// <see cref="InboxProcessingOptions.Clock"/>. Keep <see cref="InboxProcessingMode.Polling"/>
        /// when other processes can deliver into this module's inbox. Opt-in and per module for the
        /// same reasons as <see cref="WithInboxProcessing(IHostedModuleBuilder, TimeSpan?)"/>.
        /// </remarks>
        /// <param name="builder">The hosted module's builder.</param>
        /// <param name="options">When to read the module's inbox.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="options"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid - see <see cref="InboxProcessingOptions"/>.</exception>
        public static IHostedModuleBuilder WithInboxProcessing(this IHostedModuleBuilder builder, InboxProcessingOptions options)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(options);

            // Fail at registration, not when the host starts the processor.
            options.Validate();
            var moduleType = builder.ModuleType;

            return builder.ConfigureHostServices(services =>
                services.AddHostedService(sp => new InboxProcessor(
                    HostedModule(sp, moduleType),
                    options,
                    sp.GetRequiredService<ILogger<InboxProcessor>>())));
        }

        /// <summary>
        /// Enables the queue administration requests (<see cref="GetQueueStatisticsQuery"/>,
        /// <see cref="PeekQueueMessagesQuery"/>, <see cref="AbandonQueueMessageCommand"/>,
        /// <see cref="DeleteErrorMessageCommand"/>, <see cref="RequeueErrorMessageCommand"/>,
        /// <see cref="PurgeErrorQueueCommand"/>) for this module, as allowed by
        /// <typeparamref name="TPolicy"/>: what a dashboard or admin page sends through the host's
        /// <c>IPolochonDispatcher</c> to watch and repair the module's outbox and its error queue, inbox and its poison queue.
        /// </summary>
        /// <remarks>
        /// Every module handles these requests, but rejects them all
        /// (<see cref="QueueAdministrationCodes.NotEnabled"/>) until it is given a policy: who may
        /// read or change a module's queues is the application's decision. The policy is resolved in
        /// the request's DI scope, from the module's container, and checks each request after its
        /// own arguments and before any validator or handler of the application. On a declaration,
        /// it applies wherever the module is known, facades included: their queues are real.
        /// </remarks>
        /// <typeparam name="TPolicy">The application's policy, deciding which requests may run.</typeparam>
        /// <param name="builder">The module's declaration.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        public static IDurableModuleDeclaration WithQueueAdministration<TPolicy>(this IDurableModuleDeclaration builder)
            where TPolicy : class, IQueueAdministrationPolicy
        {
            ArgumentNullException.ThrowIfNull(builder);

            return builder.Configure((services, _, _) => services.AddScoped<IQueueAdministrationPolicy, TPolicy>());
        }

        /// <summary>
        /// Enables the queue administration requests for a hosted module, as allowed by
        /// <typeparamref name="TPolicy"/> - see <see cref="WithQueueAdministration{TPolicy}(IDurableModuleDeclaration)"/>.
        /// </summary>
        /// <typeparam name="TPolicy">The application's policy, deciding which requests may run.</typeparam>
        /// <param name="builder">The hosted module's builder.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        public static IHostedModuleBuilder WithQueueAdministration<TPolicy>(this IHostedModuleBuilder builder)
            where TPolicy : class, IQueueAdministrationPolicy
        {
            ArgumentNullException.ThrowIfNull(builder);

            return builder.ConfigureModule((services, _, _) => services.AddScoped<IQueueAdministrationPolicy, TPolicy>());
        }

        private static ModuleBase HostedModule(IServiceProvider services, Type moduleType)
            => services.GetServices<IModularModule>().OfType<ModuleBase>().Single(module => module.GetType() == moduleType);

        /// <summary>
        /// Drains <typeparamref name="TModule"/>'s inbox once (see <see cref="ModuleBase.ProcessInboxAsync"/>),
        /// then relays the integration events its handlers published (see
        /// <see cref="EventBus.RelayPendingMessagesAsync"/>), so a process started only to consume
        /// that inbox can stop right after without losing them.
        /// </summary>
        /// <remarks>
        /// For a module deployed on its own and run on demand - e.g. an Azure Container Apps job that
        /// KEDA starts when the module's inbox queue has messages - instead of
        /// <c>WithInboxProcessing</c> polling it. Don't also register <c>WithInboxProcessing</c> for
        /// that module in the same process. Like every host, this one knows every module (their
        /// declarations), so its event bus can deliver to the ones the drained module publishes to. The host
        /// must be started first, since modules are initialized when it starts:
        /// <code>
        /// using var host = builder.Build();
        /// await host.StartAsync();
        /// var result = await host.Services.DrainInboxAsync&lt;SalesModule&gt;();
        /// await host.StopAsync();
        /// return result.Failed == 0 ? 0 : 1;
        /// </code>
        /// </remarks>
        /// <typeparam name="TModule">The module whose inbox to drain.</typeparam>
        /// <param name="services">The host's root service provider.</param>
        /// <param name="cancellationToken">Stops the drain between two messages and the relay between two outbox reads.</param>
        /// <returns>How many messages were read from the inbox, and how many of them failed.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="services"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException"><typeparamref name="TModule"/> is not hosted, or the module has not been initialized.</exception>
        public static async Task<InboxDrainResult> DrainInboxAsync<TModule>(this IServiceProvider services, CancellationToken cancellationToken = default)
            where TModule : ModuleBase
        {
            ArgumentNullException.ThrowIfNull(services);

            var module = services.GetServices<IModularModule>().OfType<TModule>().Single();
            var eventBus = services.GetService<EventBus>();

            var result = await module.ProcessInboxAsync(cancellationToken);
            if (eventBus is not null)
            {
                await eventBus.RelayPendingMessagesAsync(cancellationToken);
            }

            return result;
        }
    }
}
