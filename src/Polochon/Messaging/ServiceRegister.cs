using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.Messaging.Administration;
using Polochon.Abstractions.Modules;
using Polochon.Modules;

namespace Polochon.Messaging
{
    /// <summary>
    /// Provides extension methods for processing module inboxes, automatically or on request, and for queue administration.
    /// </summary>
    public static class ServiceRegister
    {
        /// <summary>
        /// Processes this module's inbox automatically, until the process stops: registers a
        /// per-module <see cref="InboxProcessor"/> that, on a fixed clock, reads every integration
        /// event buffered in the module's inbox and republishes it through the module's own
        /// notification pipeline.
        /// </summary>
        /// <remarks>
        /// Opt-in, and per module, deliberately: a process should only ever consume the inbox of the
        /// module(s) it actually hosts - see the remarks on <see cref="InboxProcessor"/>. Hence on
        /// <c>Host</c> only, e.g. <c>p.Host&lt;TModule&gt;(h => h.WithAutoInboxProcessing())</c>.
        /// Without it, the module's inbox is processed on request only (see
        /// <see cref="DrainInboxesAsync"/>), and the host logs so at startup.
        /// </remarks>
        /// <param name="builder">The hosted module's builder.</param>
        /// <param name="clock">How often to read the module's inbox. Defaults to <see cref="InboxProcessor.DefaultClock"/>.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">The module's inbox is already processed automatically.</exception>
        public static IHostedModuleBuilder WithAutoInboxProcessing(this IHostedModuleBuilder builder, TimeSpan? clock = null)
        {
            ArgumentNullException.ThrowIfNull(builder);

            var interval = clock ?? InboxProcessor.DefaultClock;
            return AddInboxProcessor(builder, (module, sp) => new InboxProcessor(module, interval, sp.GetRequiredService<ILogger<InboxProcessor>>()));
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
        /// same reasons as <see cref="WithAutoInboxProcessing(IHostedModuleBuilder, TimeSpan?)"/>.
        /// </remarks>
        /// <param name="builder">The hosted module's builder.</param>
        /// <param name="options">When to read the module's inbox.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="options"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid - see <see cref="InboxProcessingOptions"/>.</exception>
        /// <exception cref="InvalidOperationException">The module's inbox is already processed automatically.</exception>
        public static IHostedModuleBuilder WithAutoInboxProcessing(this IHostedModuleBuilder builder, InboxProcessingOptions options)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(options);

            // Fail at registration, not when the host starts the processor.
            options.Validate();
            return AddInboxProcessor(builder, (module, sp) => new InboxProcessor(module, options, sp.GetRequiredService<ILogger<InboxProcessor>>()));
        }

        private static IHostedModuleBuilder AddInboxProcessor(IHostedModuleBuilder builder, Func<ModuleBase, IServiceProvider, InboxProcessor> create)
        {
            var moduleType = builder.ModuleType;

            return builder.ConfigureHostServices(services =>
            {
                if (services.Any(descriptor => descriptor.ImplementationInstance is AutoInboxProcessing registration && registration.ModuleType == moduleType))
                {
                    throw new InvalidOperationException($"The inbox of {moduleType.Name} is already processed automatically: call WithAutoInboxProcessing once.");
                }

                // Not AddHostedService: its TryAddEnumerable keeps one InboxProcessor per host, and
                // would silently drop every module's processor but the first.
                _ = services
                    .AddSingleton(new AutoInboxProcessing(moduleType))
                    .AddSingleton<IHostedService>(sp => create(HostedModule(sp, moduleType), sp));
            });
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
        /// <see cref="EventBus.RelayPendingMessagesAsync"/>) when this host runs the event bus, so a
        /// process started only to consume that inbox can stop right after without losing them.
        /// </summary>
        /// <remarks>
        /// For a module whose inbox is processed on request - e.g. by an Azure Container Apps job
        /// that KEDA starts when the module's inbox queue has messages - instead of
        /// <c>WithAutoInboxProcessing</c>. Like every host, this one knows every module, so its event
        /// bus can deliver to the ones the drained module publishes to. The host must be started
        /// first, since modules are initialized when it starts. To drain every such module and stop,
        /// see <see cref="RunInboxDrainAsync"/>.
        /// </remarks>
        /// <typeparam name="TModule">The module whose inbox to drain.</typeparam>
        /// <param name="services">The host's root service provider.</param>
        /// <param name="cancellationToken">Stops the drain between two messages and the relay between two outbox reads.</param>
        /// <returns>How many messages were read from the inbox, and how many of them failed.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="services"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException"><typeparamref name="TModule"/> is not hosted (or only a facade here), its inbox is processed automatically, or it has not been initialized.</exception>
        public static async Task<InboxDrainResult> DrainInboxAsync<TModule>(this IServiceProvider services, CancellationToken cancellationToken = default)
            where TModule : ModuleBase
        {
            ArgumentNullException.ThrowIfNull(services);

            var module = services.GetServices<IModularModule>().OfType<TModule>().SingleOrDefault()
                ?? throw new InvalidOperationException($"{typeof(TModule).Name} is not registered in this host: host it (Host<{typeof(TModule).Name}>) to drain its inbox.");
            if (AutoInboxProcessing.IsEnabledFor(services.GetServices<AutoInboxProcessing>(), typeof(TModule)))
            {
                throw new InvalidOperationException($"The inbox of {typeof(TModule).Name} is processed automatically in this host (WithAutoInboxProcessing): it cannot also be drained on request.");
            }

            var result = await module.ProcessInboxAsync(cancellationToken);
            await RelayAsync(services, cancellationToken);

            return result;
        }

        /// <summary>
        /// Drains, one after the other, the inbox of every module this host runs whose inbox is not
        /// processed automatically (see <see cref="ModuleBase.ProcessInboxAsync"/>), then relays once
        /// the integration events their handlers published when this host runs the event bus.
        /// </summary>
        /// <remarks>
        /// Facades are left out, since their inboxes are processed where their modules run. The host
        /// must be started first. A drain does not throw when a handler or a queue fails: check each
        /// module's <see cref="InboxDrainResult"/>.
        /// </remarks>
        /// <param name="services">The host's root service provider.</param>
        /// <param name="cancellationToken">Stops the drains between two messages and the relay between two outbox reads.</param>
        /// <returns>Each drained module's result, by module name.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="services"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">A module has not been initialized.</exception>
        public static async Task<IReadOnlyDictionary<string, InboxDrainResult>> DrainInboxesAsync(this IServiceProvider services, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(services);

            var results = new Dictionary<string, InboxDrainResult>(StringComparer.Ordinal);
            foreach (var module in AutoInboxProcessing.ProcessedOnRequest(services.GetServices<IModularModule>(), services.GetServices<AutoInboxProcessing>()))
            {
                results[module.Name] = await module.ProcessInboxAsync(cancellationToken);
            }

            await RelayAsync(services, cancellationToken);
            return results;
        }

        /// <summary>
        /// Runs <paramref name="host"/> to drain the inboxes processed on request, then stops it:
        /// starts the host, drains every module's inbox that is not processed automatically and relays
        /// what their handlers published (see <see cref="DrainInboxesAsync"/>), and stops the host.
        /// Returns the process's exit code.
        /// </summary>
        /// <remarks>
        /// The whole program of a job started when a module's inbox has messages:
        /// <code>
        /// using var host = builder.Build();
        /// return await host.RunInboxDrainAsync();
        /// </code>
        /// </remarks>
        /// <param name="host">The built host, not started.</param>
        /// <param name="cancellationToken">Stops the start, the drains and the relay; the host is stopped in any case.</param>
        /// <returns>
        /// <c>0</c> when every message was handled; <c>1</c> when a message failed (moved to the
        /// poison queue or left in the inbox) or a queue could not be read or written; <c>2</c> when
        /// the host could not start, or the drain could not run.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="host"/> is <c>null</c>.</exception>
        public static async Task<int> RunInboxDrainAsync(this IHost host, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(host);

            var logger = host.Services.GetService<ILoggerFactory>()?.CreateLogger("Polochon.Messaging.InboxDrain");
            try
            {
                await host.StartAsync(cancellationToken);
                var results = await host.Services.DrainInboxesAsync(cancellationToken);
                return results.Values.Any(result => result.Failed > 0 || result.Error is not null) ? 1 : 0;
            }
            catch (Exception ex)
            {
                logger?.LogCritical(ex, "The inbox drain could not run");
                return 2;
            }
            finally
            {
                await host.StopAsync(CancellationToken.None);
            }
        }

        private static async Task RelayAsync(IServiceProvider services, CancellationToken cancellationToken)
        {
            // Without the event bus here, another process relays the outboxes.
            if (services.GetService<EventBus>() is { } eventBus)
            {
                await eventBus.RelayPendingMessagesAsync(cancellationToken);
            }
        }
    }
}
