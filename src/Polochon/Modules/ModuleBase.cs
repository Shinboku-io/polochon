using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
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
        private HandledMessageTypes? facade;
        private IServiceProvider? serviceProvider;
        private bool disposed;

        /// <summary>
        /// Initializes a new instance of the <see cref="ModuleBase"/> class.
        /// </summary>
        /// <remarks>
        /// Nothing is registered yet: the module's container is configured by
        /// <see cref="InitializeAsync"/>, once the host knows whether it hosts this module or only
        /// relays events to its inbox (see <c>AddInboxFacade&lt;TModule&gt;()</c>).
        /// </remarks>
        /// <param name="moduleName">The name of the module.</param>
        /// <param name="types">Assemblies where business logic for mediation is defined. For mediation configuration.</param>
        protected ModuleBase(string moduleName, Assembly[] types)
        {
            ArgumentNullException.ThrowIfNull(types);

            Name = moduleName;
            this.types = types;
        }

        /// <inheritdoc/>
        public string Name { get; }

        /// <summary>
        /// Whether this process only relays integration events to this module's persistent inbox,
        /// without hosting the module: registered with <c>AddInboxFacade&lt;TModule&gt;()</c>
        /// instead of <c>AddModule&lt;TModule&gt;()</c>.
        /// </summary>
        public bool IsInboxFacade => facade is not null;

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
        /// <exception cref="InvalidOperationException">This module is an inbox facade in this process.</exception>
        public async ValueTask<TResponse> SendQueryAsync<TResponse>(IQuery<TResponse> query, CancellationToken cancellationToken = default)
        {
            ThrowIfInboxFacade(query);
            await using var scope = ServiceProvider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IPolochonDispatcher>().SendQueryAsync(query, cancellationToken);
        }

        /// <inheritdoc/>
        /// <remarks>Handled in a DI scope of its own - see <see cref="SendQueryAsync{TResponse}"/>.</remarks>
        /// <exception cref="InvalidOperationException">This module is an inbox facade in this process.</exception>
        public async ValueTask<TResponse> SendCommandAsync<TResponse>(ICommand<TResponse> command, CancellationToken cancellationToken = default)
        {
            ThrowIfInboxFacade(command);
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
        /// An inbox facade answers from the integration events its module's handlers handle, read
        /// from the module's assemblies without registering those handlers.
        /// </remarks>
        public bool CanHandleIntegrationEvent(IIntegrationEvent integrationEvent)
        {
            ArgumentNullException.ThrowIfNull(integrationEvent);
            if (facade is not null)
            {
                return facade.Events.Contains(integrationEvent.GetType());
            }

            var registry = ServiceProvider.GetRequiredService<DispatcherRegistry>();
            return registry.NotificationWrappers.ContainsKey(integrationEvent.GetType());
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Every delivery through this writer also wakes the module's inbox processor when it runs
        /// in <see cref="InboxProcessingMode.InProcess"/> mode.
        /// </remarks>
        public IInboxWriter Inbox => new SignalingInboxWriter(GetRequiredService<IInboxWriter>(), GetRequiredService<InboxSignal>());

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
        /// The on-demand counterpart of <c>WithInboxProcessing</c>: for a module deployed on its own
        /// and started by something outside the process when its inbox has messages (e.g. an Azure
        /// Container Apps job scaled by KEDA on the inbox queue), instead of a background service
        /// polling it. Call it once the module is initialized (after the host has started), and use
        /// <c>DrainInboxAsync&lt;TModule&gt;()</c> on the host's services to also relay the
        /// integration events those messages raised before the process exits. Does not throw when a
        /// handler, the inbox or the poison queue fails; check <see cref="InboxDrainResult.Error"/>
        /// (the first failure that left a message in the inbox) and <see cref="InboxDrainResult.Failed"/> instead.
        /// </remarks>
        /// <param name="cancellationToken">Stops the drain between two messages; a message already being handled is finished.</param>
        /// <returns>How many messages were read, how many of them failed, and the first failure that left a message in the inbox.</returns>
        /// <exception cref="InvalidOperationException">The module has not been initialized, or is an inbox facade in this process.</exception>
        public Task<InboxDrainResult> ProcessInboxAsync(CancellationToken cancellationToken = default)
        {
            if (facade is not null)
            {
                throw new InvalidOperationException($"Module '{Name}' is an inbox facade in this process: its inbox is processed by the process that hosts the module (AddModule).");
            }

            return InboxDrainer.DrainAsync(this, GetRequiredService<ILogger<InboxProcessor>>(), cancellationToken);
        }

        /// <summary>
        /// Whether this module is an inbox facade whose module declares a handler for
        /// <paramref name="messageType"/> (a command or query type): used to explain why no module
        /// of this process handles it.
        /// </summary>
        internal bool IsInboxFacadeFor(Type messageType)
            => facade is not null && (facade.Commands.Contains(messageType) || facade.Queries.Contains(messageType));

        /// <summary>
        /// Makes this module an inbox facade (see <see cref="IsInboxFacade"/>). Called by
        /// <c>AddInboxFacade&lt;TModule&gt;()</c> right after creating it, before it is initialized.
        /// </summary>
        internal void AsInboxFacade()
            => facade = HandledMessageTypes.Scan(types.SelectMany(a => a.GetTypes()));

        private void ThrowIfInboxFacade(object message)
        {
            // A facade's queues can still be administered: its persistent inbox is real.
            if (facade is not null && message is not IQueueAdministrationRequest)
            {
                throw InboxFacadeException(Name, message.GetType());
            }
        }

        internal static InvalidOperationException InboxFacadeException(string moduleName, Type messageType)
            => new($"{messageType.Name} is handled by module '{moduleName}', which this process only registers as an inbox facade (AddInboxFacade): send it from a process that hosts the module (AddModule).");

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
        /// Queues a callback that configures this module's isolated service collection. Called by
        /// <c>AddModule&lt;TModule&gt;()</c> to apply configuration layered on by an <see cref="IModularModuleBuilder"/>
        /// (e.g. from a Polochon extension package such as Polochon.Serilog).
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
        /// An inbox facade registers none of its module's handlers or services: neither
        /// <see cref="ConfigureServices"/>, <see cref="ConfigureAdditionalServices"/> nor
        /// <see cref="OnInitializedAsync"/> run, only Polochon's own services (queues, logging,
        /// telemetry) and the configuration layered on by its builder (e.g. its persistent inbox).
        /// It fails here when its inbox is still the in-memory one, which would lose every event
        /// when the process stops.
        /// </para>
        /// </remarks>
        /// <exception cref="InvalidOperationException">A startup check failed, or the module was already initialized.</exception>
        public async Task InitializeAsync(IModuleConfiguration? configuration = null)
        {
            if (serviceProvider is not null)
            {
                throw new InvalidOperationException($"Module '{Name}' is already initialized.");
            }

            if (facade is not null)
            {
                AddKernelServices(serviceCollection, []);
                _ = serviceCollection.AddSingleton<IModuleStartupCheck, PersistentInboxCheck>();
                ApplyExternalConfigurators();
                serviceProvider = serviceCollection.BuildServiceProvider();
                RunStartupChecks(serviceProvider);
                return;
            }

            ConfigureServices(serviceCollection, types);
            ConfigureAdditionalServices(serviceCollection);
            ApplyExternalConfigurators();
            serviceProvider = serviceCollection.BuildServiceProvider();
            RunStartupChecks(serviceProvider);
            await OnInitializedAsync().ConfigureAwait(false);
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