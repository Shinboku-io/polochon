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
        /// Opt-in, and per module, deliberately: unlike <see cref="EventBus"/> (registered
        /// unconditionally by <c>AddPolochon()</c>), a process should only ever consume the inbox of
        /// the module(s) it actually hosts - see the remarks on <see cref="InboxProcessor"/>. Chain
        /// after <c>services.AddModule&lt;TModule&gt;()</c>, e.g.
        /// <c>services.AddModule&lt;TModule&gt;().WithInboxProcessing()</c>.
        /// </remarks>
        /// <typeparam name="TModule">The concrete module type the builder was created for.</typeparam>
        /// <param name="builder">The module builder to configure.</param>
        /// <param name="clock">How often to read the module's inbox. Defaults to <see cref="InboxProcessor.DefaultClock"/>.</param>
        /// <exception cref="InvalidOperationException"><typeparamref name="TModule"/> is registered as an inbox facade (<c>AddInboxFacade</c>).</exception>
        public static IModularModuleBuilder<TModule> WithInboxProcessing<TModule>(
            this IModularModuleBuilder<TModule> builder,
            TimeSpan? clock = null)
            where TModule : ModuleBase
        {
            ThrowIfInboxFacade(builder);
            var interval = clock ?? InboxProcessor.DefaultClock;

            return builder.ConfigureHostServices(services =>
                services.AddHostedService(sp => new InboxProcessor(
                    sp.GetServices<IModularModule>().OfType<TModule>().Single(),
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
        /// same reasons as <see cref="WithInboxProcessing{TModule}(IModularModuleBuilder{TModule}, TimeSpan?)"/>.
        /// </remarks>
        /// <typeparam name="TModule">The concrete module type the builder was created for.</typeparam>
        /// <param name="builder">The module builder to configure.</param>
        /// <param name="options">When to read the module's inbox.</param>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="options"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid - see <see cref="InboxProcessingOptions"/>.</exception>
        /// <exception cref="InvalidOperationException"><typeparamref name="TModule"/> is registered as an inbox facade (<c>AddInboxFacade</c>).</exception>
        public static IModularModuleBuilder<TModule> WithInboxProcessing<TModule>(
            this IModularModuleBuilder<TModule> builder,
            InboxProcessingOptions options)
            where TModule : ModuleBase
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(options);

            // Fail at registration, not when the host starts the processor.
            options.Validate();
            ThrowIfInboxFacade(builder);

            return builder.ConfigureHostServices(services =>
                services.AddHostedService(sp => new InboxProcessor(
                    sp.GetServices<IModularModule>().OfType<TModule>().Single(),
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
        /// own arguments and before any validator or handler of the application.
        /// </remarks>
        /// <typeparam name="TModule">The module type the builder was created for.</typeparam>
        /// <typeparam name="TPolicy">The application's policy, deciding which requests may run.</typeparam>
        /// <param name="builder">The module builder to configure.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        public static IModularModuleBuilder<TModule> WithQueueAdministration<TModule, TPolicy>(this IModularModuleBuilder<TModule> builder)
            where TModule : IModularModule
            where TPolicy : class, IQueueAdministrationPolicy
        {
            ArgumentNullException.ThrowIfNull(builder);

            return builder.ConfigureModule((services, _, _) => services.AddScoped<IQueueAdministrationPolicy, TPolicy>());
        }

        private static void ThrowIfInboxFacade<TModule>(IModularModuleBuilder<TModule> builder)
            where TModule : ModuleBase
        {
            if (builder is ModularModuleBuilder<TModule> { IsInboxFacade: true })
            {
                throw new InvalidOperationException($"{typeof(TModule).Name} is registered as an inbox facade (AddInboxFacade): its inbox is processed by the process that hosts the module (AddModule), not this one.");
            }
        }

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
        /// that module in the same process. Register every module the drained one publishes to
        /// (with its persistent inbox, without processing) so the bus can deliver to them. The host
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
        /// <exception cref="InvalidOperationException"><typeparamref name="TModule"/> is not registered exactly once, Polochon is not registered (<c>AddPolochon()</c>), or the module has not been initialized.</exception>
        public static async Task<InboxDrainResult> DrainInboxAsync<TModule>(this IServiceProvider services, CancellationToken cancellationToken = default)
            where TModule : ModuleBase
        {
            ArgumentNullException.ThrowIfNull(services);

            var module = services.GetServices<IModularModule>().OfType<TModule>().Single();
            var eventBus = services.GetRequiredService<EventBus>();

            var result = await module.ProcessInboxAsync(cancellationToken);
            await eventBus.RelayPendingMessagesAsync(cancellationToken);

            return result;
        }
    }
}
