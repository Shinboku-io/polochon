using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Messaging.Administration;
using Polochon.Abstractions.Modules;
using Polochon.Logging;
using Polochon.Mediation;
using Polochon.Messaging;
using Polochon.Messaging.Administration;
using Polochon.Security;
using Polochon.Telemetry;

namespace Polochon.Modules
{
    /// <summary>
    /// Base class for modular monolith modules.
    /// Each module has its own isolated service container and mediator instance.
    /// </summary>
    public abstract class ModuleBase : IModularModule
    {
        private readonly ServiceCollection serviceCollection = new();
        private readonly List<Action<IServiceCollection, ModuleBase>> externalConfigurators = [];
        private readonly Assembly[] types;
        private readonly Lazy<HandledMessageTypes> handled;
        private bool facade;
        private bool worker;
        private IServiceProvider? serviceProvider;
        private bool disposed;

        /// <summary>
        /// Initializes a new instance of the <see cref="ModuleBase"/> class.
        /// </summary>
        /// <remarks>
        /// Nothing is registered yet: the module's container is configured by
        /// <see cref="InitializeAsync"/>, once the host knows whether it runs this module as a Host or a
        /// Worker, or only relays messages to its queues (a facade: see <c>PolochonBuilder</c>).
        /// </remarks>
        /// <param name="moduleName">The name of the module.</param>
        /// <param name="types">Assemblies where business logic for mediation is defined. For mediation configuration.</param>
        protected ModuleBase(string moduleName, Assembly[] types)
        {
            ArgumentNullException.ThrowIfNull(types);

            Name = moduleName;
            this.types = types;
            handled = new(() => HandledMessageTypes.Scan(this.types.SelectMany(a => a.GetTypes())));
        }

        /// <inheritdoc/>
        public string Name { get; }

        /// <summary>
        /// Whether this module is a facade in this process: declared (<c>p.Declare&lt;TModule&gt;</c>)
        /// but not run (neither <c>p.Host&lt;TModule&gt;</c> nor <c>p.Worker&lt;TModule&gt;</c>), so this
        /// process only relays messages to its queues.
        /// </summary>
        public bool IsFacade => facade;

        /// <summary>
        /// Whether this module runs as a Worker in this process (<c>p.Worker&lt;TModule&gt;</c>): it
        /// processes its worker inbox only, with its worker-only services (<see cref="ConfigureWorkerServices"/>)
        /// and worker message handlers.
        /// </summary>
        public bool IsWorker => worker;

        /// <inheritdoc/>
        public IServiceProvider ServiceProvider
        {
            get
            {
                if (serviceProvider is null)
                {
                    throw new InvalidOperationException($"Module '{Name}' has not been initialized. Call InitializeAsync() first.");
                }
                return serviceProvider;
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Handled in a DI scope of its own, disposed once the query completes: its handler gets fresh
        /// scoped services (unit of work, <c>DbContext</c>...) instead of sharing them with every other
        /// message sent to this module. Messages a handler sends through its own injected
        /// <see cref="IPolochonDispatcher"/> stay in that scope.
        /// </remarks>
        /// <exception cref="InvalidOperationException">This module is a facade in this process.</exception>
        public async ValueTask<TResponse> SendQueryAsync<TResponse>(IQuery<TResponse> query, CancellationToken cancellationToken = default)
        {
            ThrowIfFacade(query);
            await using var scope = ServiceProvider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IPolochonDispatcher>().SendQueryAsync(query, cancellationToken);
        }

        /// <inheritdoc/>
        /// <remarks>Handled in a DI scope of its own - see <see cref="SendQueryAsync{TResponse}"/>.</remarks>
        /// <exception cref="InvalidOperationException">This module is a facade in this process.</exception>
        public async ValueTask<TResponse> SendCommandAsync<TResponse>(ICommand<TResponse> command, CancellationToken cancellationToken = default)
        {
            ThrowIfFacade(command);
            await using var scope = ServiceProvider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IPolochonDispatcher>().SendCommandAsync(command, cancellationToken);
        }

        /// <inheritdoc/>
        public bool CanHandleCommand<TResponse>(ICommand<TResponse> command)
        {
            var registry = ServiceProvider.GetRequiredService<DispatcherRegistry>();
            return registry.CommandTypes.Contains(command.GetType());
        }

        /// <inheritdoc/>
        public bool CanHandleQuery<TResponse>(IQuery<TResponse> query)
        {
            var registry = ServiceProvider.GetRequiredService<DispatcherRegistry>();
            return registry.QueryTypes.Contains(query.GetType());
        }

        /// <inheritdoc/>
        /// <remarks>
        /// A facade answers from the integration events its module's handlers handle, read
        /// from the module's assemblies without registering those handlers.
        /// </remarks>
        public bool CanHandleIntegrationEvent(IIntegrationEvent integrationEvent)
        {
            ArgumentNullException.ThrowIfNull(integrationEvent);
            if (facade)
            {
                return handled.Value.Events.Contains(integrationEvent.GetType());
            }

            var registry = ServiceProvider.GetRequiredService<DispatcherRegistry>();
            return registry.NotificationWrappers.ContainsKey(integrationEvent.GetType());
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Answers from the worker message handlers read from the module's assemblies, in every mode: a Host
        /// or a facade does not register them, but still relays the module's worker messages.
        /// </remarks>
        public bool CanHandleWorkerMessage(IWorkerMessage workerMessage)
        {
            ArgumentNullException.ThrowIfNull(workerMessage);
            return HasWorkerInbox && handled.Value.WorkerMessages.Contains(workerMessage.GetType());
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Every delivery through this writer also wakes the module's message pump, if this process runs one.
        /// </remarks>
        public IInboxWriter Inbox => new SignalingInboxWriter(GetRequiredService<IInboxWriter>(), GetRequiredService<InboxSignal>());

        /// <inheritdoc/>
        /// <remarks>
        /// Every delivery through this writer also wakes the module's continuous Worker, if this process runs one.
        /// </remarks>
        public IInboxWriter? WorkerInbox => HasWorkerInbox
            ? new SignalingInboxWriter(
                ServiceProvider.GetRequiredKeyedService<IInboxWriter>(PolochonQueueKeys.Worker),
                ServiceProvider.GetRequiredKeyedService<InboxSignal>(PolochonQueueKeys.Worker))
            : null;

        /// <summary>Whether the module's declaration has a worker inbox: its container has the keyed worker inbox.</summary>
        internal bool HasWorkerInbox
            => ServiceProvider.GetService<IServiceProviderIsKeyedService>()?.IsKeyedService(typeof(IInbox), PolochonQueueKeys.Worker) == true;

        /// <summary>Whether the module's assemblies have a worker message handler.</summary>
        internal bool HandlesWorkerMessages => handled.Value.WorkerMessages.Count > 0;

        /// <inheritdoc/>
        public IOutboxReader Outbox => GetRequiredService<IOutboxReader>();

        /// <summary>
        /// Reads this module's inbox until it is empty, handling every integration event exactly as
        /// an <see cref="InboxProcessor"/> would - each in a DI scope of its own, as the system
        /// identity - then returns. An invalid message (see <see cref="PoisonMessageException.IsPoison"/>)
        /// is moved to the module's <see cref="IPoisonQueue"/>; a valid one whose handling fails stays
        /// in the inbox, to be retried by a later drain. The drain stops after
        /// <see cref="InboxProcessingOptions.DefaultMaxConsecutiveFailures"/> such failures in a row.
        /// </summary>
        /// <remarks>
        /// The on-demand counterpart of the message pump, for a Host whose pump is off
        /// (<c>WithoutInboxProcessing</c>): for a module started by something outside the process when its
        /// inbox has messages (e.g. an Azure Container Apps job scaled by KEDA on the inbox queue).
        /// Call it once the module is initialized (after the host has started), and use
        /// <c>DrainInboxAsync&lt;TModule&gt;()</c> on the host's services to also relay the
        /// integration events those messages raised before the process exits. Does not throw when a
        /// handler, the inbox or the poison queue fails; check <see cref="InboxDrainResult.Error"/>
        /// (the first failure that left a message in the inbox) and <see cref="InboxDrainResult.Failed"/> instead.
        /// </remarks>
        /// <param name="cancellationToken">Stops the drain between two messages; a message already being handled is finished.</param>
        /// <returns>How many messages were read, how many of them failed, and the first failure that left a message in the inbox.</returns>
        /// <exception cref="InvalidOperationException">The module has not been initialized, or is a facade or a Worker in this process.</exception>
        public Task<InboxDrainResult> ProcessInboxAsync(CancellationToken cancellationToken = default)
        {
            if (facade)
            {
                throw new InvalidOperationException($"Module '{Name}' is a facade in this process (declared, not run): its inbox is processed by the process that hosts the module (Host<{GetType().Name}>).");
            }

            if (worker)
            {
                throw new InvalidOperationException($"Module '{Name}' runs as a Worker in this process: a Worker processes its worker inbox only (RunWorkerAsync, DrainWorkersAsync), and the module's inbox is processed by the process that hosts it (Host<{GetType().Name}>).");
            }

            return InboxDrainer.DrainAsync(this, GetRequiredService<ILogger<InboxProcessor>>(), cancellationToken);
        }

        /// <summary>
        /// Reads this module's worker inbox until it is empty, running every worker message through the module's
        /// message pipeline to its handler, with the settlement rules <see cref="ProcessInboxAsync"/> follows for
        /// the inbox. Only for a module run as a Worker.
        /// </summary>
        internal Task<InboxDrainResult> ProcessWorkerInboxAsync(CancellationToken cancellationToken)
            => InboxDrainer.DrainWorkerAsync(this, GetRequiredService<ILogger<InboxProcessor>>(), InboxProcessingOptions.DefaultMaxConsecutiveFailures, cancellationToken);

        /// <summary>
        /// Whether this module is a facade whose module declares a handler for
        /// <paramref name="messageType"/> (a command or query type): used to explain why no module
        /// of this process handles it.
        /// </summary>
        internal bool IsFacadeFor(Type messageType)
            => facade && (handled.Value.Commands.Contains(messageType) || handled.Value.Queries.Contains(messageType));

        /// <summary>
        /// Makes this module a facade (see <see cref="IsFacade"/>). Called by <c>AddPolochon</c>
        /// right after creating a declared module this process does not run, before it is initialized.
        /// </summary>
        internal void AsFacade() => facade = true;

        /// <summary>
        /// Makes this module a Worker (see <see cref="IsWorker"/>). Called by <c>AddPolochon</c>
        /// right after creating a module this process runs as a Worker, before it is initialized.
        /// </summary>
        internal void AsWorker() => worker = true;

        private void ThrowIfFacade(object message)
        {
            // A facade's queues can still be administered: they are real.
            if (facade && message is not IQueueAdministrationRequest)
            {
                throw FacadeException(Name, GetType(), message.GetType());
            }
        }

        internal static InvalidOperationException FacadeException(string moduleName, Type moduleType, Type messageType)
            => new($"{messageType.Name} is handled by module '{moduleName}', which this process only declares (a facade): send it from a process that hosts the module (Host<{moduleType.Name}>).");

        /// <summary>
        /// Configures the services for this module.
        /// Override this method to register module-specific services.
        /// </summary>
        /// <param name="services">The service collection to configure.</param>
        /// <param name="types">Assemblies where business logic for mediation is defined. For mediation configuration.</param>
        protected virtual void ConfigureServices([DisallowNull] IServiceCollection services, IReadOnlyList<Assembly> types)
            => AddKernelServices(services, [.. types]);

        private void AddKernelServices(IServiceCollection services, Assembly[] types)
        {
            // Every module can have its queues administered; its policy decides by whom (WithQueueAdministration).
            _ = services.AddDispatcher([.. types.SelectMany(x => x.GetTypes()), .. QueueAdministrationHandlers.Types]);

            // Registered first so its behavior runs outermost: traces and times the whole pipeline,
            // and sees the final CommandResult - including failures CommandResultBehavior converts.
            _ = services.AddPolochonTelemetry(Name);

            // Registered next so it wraps everything else: commands returning a CommandResult report
            // every failure, including one thrown by the unit of work, as a ResultCode.
            _ = services.AddPipelineBehavior(typeof(CommandResultBehavior<,>));
            _ = services.AddPolochonLogging();
            _ = services.AddPolochonUserIdentity();

            // Last of the kernel's behaviors, so the caller's identity is known to the policy, and
            // first of everything the application adds (its behaviors, validators, the handler).
            QueueAdministrationHandlers.AddGuards(services);
        }

        /// <summary>
        /// Configures additional services after the base configuration.
        /// </summary>
        /// <param name="services">The service collection to configure.</param>
        protected virtual void ConfigureAdditionalServices([DisallowNull] IServiceCollection services)
        {
            // Override in derived modules to add additional services
        }

        /// <summary>
        /// Configures the services only a Worker needs: called only where this module runs as a Worker
        /// (<c>p.Worker&lt;TModule&gt;()</c>), after <see cref="ConfigureAdditionalServices"/> and the
        /// registration of the module's worker message handlers (<see cref="IWorkerMessageHandler{TMessage}"/>)
        /// and of their validators.
        /// </summary>
        /// <remarks>
        /// Register here what the worker message handlers depend on and a Host must not have, e.g. a client
        /// holding the rights the work needs. A Host never runs this method nor registers the worker message
        /// handlers, so its container validates without these services.
        /// </remarks>
        /// <param name="services">The service collection to configure.</param>
        protected virtual void ConfigureWorkerServices([DisallowNull] IServiceCollection services)
        {
            // Override in derived modules to add worker-only services
        }

        /// <summary>
        /// Queues a callback that configures this module's isolated service collection. Called by
        /// <c>AddPolochon</c> to apply the callbacks of the module's declaration, then of its host
        /// (see <see cref="IModuleBuilder{TSelf}.Configure"/>).
        /// </summary>
        /// <param name="configure">A callback that configures the module's isolated service collection, given the module instance.</param>
        internal void AddConfigurator(Action<IServiceCollection, ModuleBase> configure) => externalConfigurators.Add(configure);

        /// <inheritdoc/>
        /// <remarks>
        /// <para>
        /// Runs every <see cref="IModuleStartupCheck"/> registered in the module's container once it
        /// is built, so a misconfigured module fails here - at the host's startup - rather than on
        /// its first message.
        /// </para>
        /// <para>
        /// A facade registers none of its module's handlers or services: neither
        /// <see cref="ConfigureServices"/>, <see cref="ConfigureAdditionalServices"/> nor
        /// <see cref="OnInitializedAsync"/> run, only Polochon's own services (queues, logging,
        /// telemetry) and the callbacks of its declaration (e.g. its durable inbox).
        /// </para>
        /// <para>
        /// A Worker also runs <see cref="ConfigureWorkerServices"/> and registers the module's worker message
        /// handlers and their validators, after <see cref="ConfigureAdditionalServices"/>; a Host does neither.
        /// In every mode, a worker message type with several handlers in the module's assemblies fails: like a
        /// command, it has exactly one.
        /// </para>
        /// </remarks>
        /// <exception cref="InvalidOperationException">A startup check failed, a worker message type has several handlers in the module's assemblies, or the module was already initialized.</exception>
        public async Task InitializeAsync(IModuleConfiguration? configuration = null)
        {
            if (serviceProvider is not null)
            {
                throw new InvalidOperationException($"Module '{Name}' is already initialized.");
            }

            // In every mode, so a Host or a facade fails as its Worker would.
            WorkerMessageHandlers.ThrowIfSeveralHandlers(Name, types.SelectMany(a => a.GetTypes()));

            if (facade)
            {
                AddKernelServices(serviceCollection, []);
                AddWorkerMessaging(serviceCollection);
                ApplyExternalConfigurators();
                serviceProvider = serviceCollection.BuildServiceProvider();
                RunStartupChecks(serviceProvider);
                return;
            }

            ConfigureServices(serviceCollection, types);
            ConfigureAdditionalServices(serviceCollection);
            if (worker)
            {
                WorkerMessageHandlers.Register(serviceCollection, types.SelectMany(a => a.GetTypes()));
                ConfigureWorkerServices(serviceCollection);
            }

            AddWorkerMessaging(serviceCollection);
            ApplyExternalConfigurators();
            serviceProvider = serviceCollection.BuildServiceProvider();
            RunStartupChecks(serviceProvider);
            await OnInitializedAsync().ConfigureAwait(false);
        }

        // Every module can send itself worker messages, once its declaration has a worker inbox: the
        // sender checks it, and the types handled, read from the module's assemblies in every mode.
        private void AddWorkerMessaging(IServiceCollection services)
        {
            services.TryAddSingleton(sp => new WorkerMessageRoute(
                Name,
                sp.GetService<IServiceProviderIsKeyedService>()?.IsKeyedService(typeof(IInbox), PolochonQueueKeys.Worker) == true,
                handled.Value.WorkerMessages));
            services.TryAddScoped<IWorkerMessageSender, WorkerMessageSender>();
        }

        private void RunStartupChecks(IServiceProvider services)
        {
            foreach (var check in services.GetServices<IModuleStartupCheck>())
            {
                try
                {
                    check.Check(services);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"Module '{Name}' is misconfigured: {ex.Message}", ex);
                }
            }
        }

        private void ApplyExternalConfigurators()
        {
            foreach (var configure in externalConfigurators)
            {
                configure(serviceCollection, this);
            }
        }

        /// <summary>
        /// Called after the module is initialized.
        /// Override this method to perform async initialization logic.
        /// </summary>
        /// <returns>A task representing the async operation.</returns>
        protected virtual Task OnInitializedAsync()
        {
            return Task.CompletedTask;
        }

        /// <summary>
        /// Gets a service of the specified type from the module's service provider.
        /// </summary>
        /// <typeparam name="T">The type of the service.</typeparam>
        /// <returns>The service instance.</returns>
        [return: MaybeNull]
        public T GetService<T>()
            => ServiceProvider.GetService<T>();

        /// <summary>
        /// Gets a required service of the specified type from the module's service provider.
        /// </summary>
        /// <typeparam name="T">The type of the service.</typeparam>
        /// <returns>The service instance.</returns>
        /// <exception cref="InvalidOperationException">Thrown if the service is not found or the module is not initialized.</exception>
        public T GetRequiredService<T>()
            where T : notnull
            => ServiceProvider.GetRequiredService<T>();

        /// <inheritdoc/>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            await DisposeAsyncCore().ConfigureAwait(false);
            Dispose(false);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Disposes the module resources.
        /// </summary>
        /// <param name="disposing">Whether to dispose managed resources.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (disposed)
            {
                return;
            }

            if (disposing)
            {
                if (serviceProvider is IDisposable disposableProvider)
                {
                    disposableProvider.Dispose();
                }
            }

            disposed = true;
        }

        /// <summary>
        /// Disposes async resources.
        /// </summary>
        /// <returns>A task representing the async operation.</returns>
        protected virtual async ValueTask DisposeAsyncCore()
        {
            if (serviceProvider is IAsyncDisposable asyncDisposableProvider)
            {
                await asyncDisposableProvider.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}