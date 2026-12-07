using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.Messaging.Administration;
using Polochon.Abstractions.Modules;
using Polochon.Modules;

namespace Polochon.Messaging
{
    /// <summary>
    /// Provides extension methods for processing module inboxes and worker inboxes, continuously or on
    /// request, and for queue administration.
    /// </summary>
    public static class ServiceRegister
    {
        /// <summary>
        /// Turns off the message pump of this Host's inbox: the inbox is then processed on request only, by a
        /// drain (<see cref="DrainInboxAsync{TModule}"/>, <see cref="DrainInboxesAsync"/>,
        /// <see cref="RunInboxDrainAsync"/>), and the host says so at startup.
        /// </summary>
        /// <remarks>
        /// For a process that runs the module's commands and queries while another processes its inbox
        /// (e.g. a job started when the inbox has messages), or for a job draining it.
        /// </remarks>
        /// <param name="builder">The hosted module's builder.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">The module's inbox processing is already configured.</exception>
        public static IHostedModuleBuilder WithoutInboxProcessing(this IHostedModuleBuilder builder)
        {
            ArgumentNullException.ThrowIfNull(builder);

            SetProcessing(Registration(builder), null, "WithoutInboxProcessing or WithInboxProcessing");
            return builder;
        }

        /// <summary>
        /// Tunes the message pump of this Host's inbox, on by default (see <see cref="InboxProcessor"/>): how
        /// often a durable inbox is read, how long to wait after a failure, and how many failures in a row stop
        /// a pass.
        /// </summary>
        /// <param name="builder">The hosted module's builder.</param>
        /// <param name="options">How to read the module's inbox.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="options"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid - see <see cref="InboxProcessingOptions"/>.</exception>
        /// <exception cref="InvalidOperationException">The module's inbox processing is already configured.</exception>
        public static IHostedModuleBuilder WithInboxProcessing(this IHostedModuleBuilder builder, InboxProcessingOptions options)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(options);

            // Fail at registration, not when the host starts the pump.
            options.Validate();
            SetProcessing(Registration(builder), options, "WithoutInboxProcessing or WithInboxProcessing");
            return builder;
        }

        /// <summary>
        /// Makes this Worker process its worker inbox continuously, until the process stops, instead of once per
        /// request (<see cref="RunWorkerAsync"/>, <see cref="DrainWorkersAsync"/>, which then leave it alone):
        /// its worker inbox is read on <see cref="InboxProcessingOptions.Clock"/>, and when this process delivers
        /// to it (see <see cref="InboxProcessor"/>).
        /// </summary>
        /// <param name="builder">The Worker's builder.</param>
        /// <param name="options">How to read the worker inbox, or <c>null</c> for the defaults.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid - see <see cref="InboxProcessingOptions"/>.</exception>
        /// <exception cref="InvalidOperationException">The Worker's processing is already configured.</exception>
        public static IWorkerModuleBuilder WithContinuousProcessing(this IWorkerModuleBuilder builder, InboxProcessingOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(builder);

            var effective = options ?? new InboxProcessingOptions();
            effective.Validate();
            SetProcessing(Registration(builder), effective, nameof(WithContinuousProcessing));
            return builder;
        }

        /// <summary>
        /// Enables the queue administration requests (<see cref="GetQueueStatisticsQuery"/>,
        /// <see cref="PeekQueueMessagesQuery"/>, <see cref="AbandonQueueMessageCommand"/>,
        /// <see cref="DeleteErrorMessageCommand"/>, <see cref="RequeueErrorMessageCommand"/>,
        /// <see cref="PurgeErrorQueueCommand"/>) for this module, as allowed by
        /// <typeparamref name="TPolicy"/>: what a dashboard or admin page sends through the host's
        /// <c>IPolochonDispatcher</c> to watch and repair the module's queues - its outbox and the outbox's
        /// error queue, its inbox and the inbox's poison queue, and its worker inbox pair when it declares one.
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
        public static IModuleDeclaration WithQueueAdministration<TPolicy>(this IModuleDeclaration builder)
            where TPolicy : class, IQueueAdministrationPolicy
        {
            ArgumentNullException.ThrowIfNull(builder);

            return builder.Configure((services, _, _) => services.AddScoped<IQueueAdministrationPolicy, TPolicy>());
        }

        /// <summary>
        /// Enables the queue administration requests for a hosted module, as allowed by
        /// <typeparamref name="TPolicy"/> - see <see cref="WithQueueAdministration{TPolicy}(IModuleDeclaration)"/>.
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

        /// <summary>
        /// Enables the queue administration requests for a module run as a Worker, as allowed by
        /// <typeparamref name="TPolicy"/> - see <see cref="WithQueueAdministration{TPolicy}(IModuleDeclaration)"/>.
        /// </summary>
        /// <typeparam name="TPolicy">The application's policy, deciding which requests may run.</typeparam>
        /// <param name="builder">The Worker's builder.</param>
        /// <returns>The same builder, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <c>null</c>.</exception>
        public static IWorkerModuleBuilder WithQueueAdministration<TPolicy>(this IWorkerModuleBuilder builder)
            where TPolicy : class, IQueueAdministrationPolicy
        {
            ArgumentNullException.ThrowIfNull(builder);

            return builder.ConfigureModule((services, _, _) => services.AddScoped<IQueueAdministrationPolicy, TPolicy>());
        }

        /// <summary>
        /// Drains <typeparamref name="TModule"/>'s inbox once (see <see cref="ModuleBase.ProcessInboxAsync"/>),
        /// then relays the integration events its handlers published (see
        /// <see cref="EventBus.RelayPendingMessagesAsync"/>) when this host runs the event bus, so a
        /// process started only to consume that inbox can stop right after without losing them.
        /// </summary>
        /// <remarks>
        /// For a Host whose inbox pump is off (<c>WithoutInboxProcessing</c>) - e.g. an Azure Container Apps
        /// job that KEDA starts when the module's inbox queue has messages. Like every host, this one knows
        /// every module, so its event bus can deliver to the ones the drained module publishes to. The host
        /// must be started first, since modules are initialized when it starts. To drain every such module
        /// and stop, see <see cref="RunInboxDrainAsync"/>.
        /// </remarks>
        /// <typeparam name="TModule">The module whose inbox to drain.</typeparam>
        /// <param name="services">The host's root service provider.</param>
        /// <param name="cancellationToken">Stops the drain between two messages and the relay between two outbox reads.</param>
        /// <returns>How many messages were read from the inbox, and how many of them failed.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="services"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException"><typeparamref name="TModule"/> is not hosted here (not registered, a facade or a Worker), its inbox pump is on, or it has not been initialized.</exception>
        public static async Task<InboxDrainResult> DrainInboxAsync<TModule>(this IServiceProvider services, CancellationToken cancellationToken = default)
            where TModule : ModuleBase
        {
            ArgumentNullException.ThrowIfNull(services);

            var name = typeof(TModule).Name;
            var module = services.GetServices<IModularModule>().OfType<TModule>().SingleOrDefault()
                ?? throw new InvalidOperationException($"{name} is not registered in this host: host it (Host<{name}>(h => h.WithoutInboxProcessing())) to drain its inbox.");
            var run = Run(services, typeof(TModule));
            if (run?.Mode == ModuleMode.Host && run.IsProcessedContinuously)
            {
                throw new InvalidOperationException($"The inbox of {name} is processed by its message pump in this host: it cannot also be drained on request. Turn the pump off (Host<{name}>(h => h.WithoutInboxProcessing())) to drain it.");
            }

            var result = await module.ProcessInboxAsync(cancellationToken);
            await RelayAsync(services, cancellationToken);

            return result;
        }

        /// <summary>
        /// Drains, one after the other, the inbox of every module this host runs as a Host with its pump off
        /// (see <see cref="ModuleBase.ProcessInboxAsync"/>), then relays once the integration events their
        /// handlers published when this host runs the event bus.
        /// </summary>
        /// <remarks>
        /// Facades, Workers and Hosts whose pump is on are left out. The host must be started first. A drain
        /// does not throw when a handler or a queue fails: check each module's <see cref="InboxDrainResult"/>.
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
            foreach (var module in Modules(services, run => run.IsDrainedHost))
            {
                results[module.Name] = await module.ProcessInboxAsync(cancellationToken);
            }

            await RelayAsync(services, cancellationToken);
            return results;
        }

        /// <summary>
        /// Runs <paramref name="host"/> to drain the inboxes processed on request, then stops it:
        /// starts the host, drains the inbox of every Host whose pump is off and relays what their handlers
        /// published (see <see cref="DrainInboxesAsync"/>), and stops the host. Returns the process's exit code.
        /// </summary>
        /// <remarks>
        /// The whole program of a job started when a module's inbox has messages, the module hosted with its
        /// pump off (<c>Host&lt;TModule&gt;(h => h.WithoutInboxProcessing())</c>):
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
        /// the host could not start, the drain could not run, or no module is hosted with its pump off.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="host"/> is <c>null</c>.</exception>
        public static Task<int> RunInboxDrainAsync(this IHost host, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(host);

            return RunOnceAsync(
                host,
                "Polochon.Messaging.InboxDrain",
                run => run.IsDrainedHost,
                "no module is hosted here with its inbox pump off: host the modules to drain with Host<TModule>(h => h.WithoutInboxProcessing())",
                DrainInboxesAsync,
                cancellationToken);
        }

        /// <summary>
        /// Drains, one after the other, the worker inbox of every module this host runs as a Worker processing
        /// on request (not <see cref="WithContinuousProcessing"/>): each worker message goes through the module's
        /// message pipeline, as a command - its pipeline behaviors and validators, then its one
        /// <see cref="Abstractions.Messaging.IWorkerMessageHandler{TMessage}"/> - in a DI scope of its own, as
        /// the system identity. Success completes it; a validation failure (a failed result, or a validator's
        /// <see cref="Abstractions.CQRS.MessageValidationException"/>) or a <see cref="Abstractions.Messaging.PoisonMessageException"/>
        /// moves it to the worker poison queue; any other failure leaves it in the worker inbox, retried later
        /// (see <see cref="ModuleBase.ProcessInboxAsync"/>).
        /// Then relays once what the handlers published, when this host runs the event bus.
        /// </summary>
        /// <remarks>
        /// The host must be started first. A drain does not throw when a handler or a queue fails: check each
        /// module's <see cref="InboxDrainResult"/>. An integration event found in a worker inbox, or a worker
        /// message no handler handles, is moved to the worker poison queue.
        /// </remarks>
        /// <param name="services">The host's root service provider.</param>
        /// <param name="cancellationToken">Stops the drains between two messages and the relay between two outbox reads.</param>
        /// <returns>Each drained module's result, by module name.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="services"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">A module has not been initialized.</exception>
        public static async Task<IReadOnlyDictionary<string, InboxDrainResult>> DrainWorkersAsync(this IServiceProvider services, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(services);

            var results = new Dictionary<string, InboxDrainResult>(StringComparer.Ordinal);
            foreach (var module in Modules(services, run => run.IsDrainedWorker))
            {
                results[module.Name] = await module.ProcessWorkerInboxAsync(cancellationToken);
            }

            await RelayAsync(services, cancellationToken);
            return results;
        }

        /// <summary>
        /// Runs <paramref name="host"/> to drain its Workers once, then stops it: starts the host, drains the
        /// worker inbox of every module it runs as a Worker processing on request and relays what their
        /// handlers published (see <see cref="DrainWorkersAsync"/>), and stops the host. Returns the process's
        /// exit code.
        /// </summary>
        /// <remarks>
        /// The whole program of a job started when a module's worker inbox has messages:
        /// <code>
        /// builder.Services.AddPolochon(p => p.AddMyModules(configuration).Worker&lt;MonitoringModule&gt;());
        /// using var host = builder.Build();
        /// return await host.RunWorkerAsync();
        /// </code>
        /// </remarks>
        /// <param name="host">The built host, not started.</param>
        /// <param name="cancellationToken">Stops the start, the drains and the relay; the host is stopped in any case.</param>
        /// <returns>
        /// <c>0</c> when every worker message was handled; <c>1</c> when a message failed (moved to the worker
        /// poison queue or left in the worker inbox) or a queue could not be read or written; <c>2</c> when the
        /// host could not start, the drain could not run, or no module runs here as a Worker processing on request.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="host"/> is <c>null</c>.</exception>
        public static Task<int> RunWorkerAsync(this IHost host, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(host);

            return RunOnceAsync(
                host,
                "Polochon.Messaging.Worker",
                run => run.IsDrainedWorker,
                "no module runs here as a Worker processing on request: register one with Worker<TModule>(), without WithContinuousProcessing",
                DrainWorkersAsync,
                cancellationToken);
        }

        private static async Task<int> RunOnceAsync(
            IHost host,
            string category,
            Func<ModuleRun, bool> drained,
            string nothingToDrain,
            Func<IServiceProvider, CancellationToken, Task<IReadOnlyDictionary<string, InboxDrainResult>>> drain,
            CancellationToken cancellationToken)
        {
            var logger = host.Services.GetService<ILoggerFactory>()?.CreateLogger(category);
            try
            {
                if (!host.Services.GetServices<ModuleRun>().Any(drained))
                {
                    logger?.LogCritical("Nothing to drain: {Reason}", nothingToDrain);
                    return 2;
                }

                await host.StartAsync(cancellationToken);
                var results = await drain(host.Services, cancellationToken);
                return results.Values.Any(result => result.Failed > 0 || result.Error is not null) ? 1 : 0;
            }
            catch (Exception ex)
            {
                logger?.LogCritical(ex, "The drain could not run");
                return 2;
            }
            finally
            {
                await host.StopAsync(CancellationToken.None);
            }
        }

        private static ModuleRun? Run(IServiceProvider services, Type moduleType)
            => services.GetServices<ModuleRun>().FirstOrDefault(run => run.ModuleType == moduleType);

        private static IEnumerable<ModuleBase> Modules(IServiceProvider services, Func<ModuleRun, bool> predicate)
        {
            var types = services.GetServices<ModuleRun>().Where(predicate).Select(run => run.ModuleType).ToHashSet();
            return services.GetServices<IModularModule>().OfType<ModuleBase>().Where(module => types.Contains(module.GetType()));
        }

        private static ModuleRegistration Registration(object builder)
            => builder switch
            {
                HostedModuleBuilder hosted => hosted.Registration,
                WorkerModuleBuilder worker => worker.Registration,
                _ => throw new NotSupportedException($"{builder.GetType().Name} is not a builder of AddPolochon: configure a module's processing from p.Host or p.Worker."),
            };

        private static void SetProcessing(ModuleRegistration registration, InboxProcessingOptions? options, string methods)
        {
            if (registration.ProcessingConfigured)
            {
                throw new InvalidOperationException($"The processing of {registration.ModuleType.Name} is already configured: call {methods} once.");
            }

            registration.ProcessingConfigured = true;
            registration.Processing = options;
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
