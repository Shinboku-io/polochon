using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Persistence;

namespace Polochon.Persistence
{
    /// <summary>
    /// EF Core backed <see cref="IUnitOfWork"/>. Owns a dedicated <typeparamref name="TContext"/>
    /// instance for its entire lifetime, created via <see cref="IDbContextFactory{TContext}"/>
    /// rather than resolved from the ambient DI scope. This keeps one short-lived context per unit
    /// of work instead of a single context shared for the lifetime of a DI scope that may outlive
    /// it (e.g. a Blazor Server circuit). Repositories participating in the same unit of work must
    /// be resolved against <see cref="Context"/>, not against an independently created context -
    /// but see <see cref="RollbackAsync"/>, which replaces that instance.
    /// </summary>
    /// <typeparam name="TContext">The concrete EF Core context type.</typeparam>
    public class UnitOfWork<TContext> : IUnitOfWork, IDisposable, IAsyncDisposable
        where TContext : DbContext
    {
        private readonly IDbContextFactory<TContext> contextFactory;
        private readonly IOutboxWriter outbox;
        private readonly ITransactionalOutboxWriter? transactionalOutbox;
        private readonly INotificationPublisher notificationPublisher;
        private readonly IWorkerMessageSender? workerMessages;
        private readonly ILogger? logger;
        private readonly List<IIntegrationEvent> pendingIntegrationEvents = [];
        private readonly List<IWorkerMessage> pendingWorkerMessages = [];
        private bool addedToTransactionalOutbox;
        private bool disposed;

        /// <summary>
        /// Creates a unit of work with its own <typeparamref name="TContext"/> instance, created
        /// via <paramref name="contextFactory"/>.
        /// </summary>
        /// <param name="contextFactory">Creates the owned context - once now, and again by <see cref="RollbackAsync"/>.</param>
        /// <param name="outbox">
        /// Where integration events are published. When it is an
        /// <see cref="ITransactionalOutboxWriter"/>, they are added to <see cref="Context"/> and
        /// saved in the same transaction as the changes; otherwise they are published once those
        /// changes are saved.
        /// </param>
        /// <param name="notificationPublisher">Where domain events are dispatched.</param>
        /// <param name="logger">Records the integration events the outbox cannot store (see <see cref="IOutboxWriter.Validate"/>); optional.</param>
        /// <remarks>
        /// A unit of work created this way cannot send worker messages: its commit fails when an entity
        /// raised one. Use the constructor taking the module's <see cref="IWorkerMessageSender"/> for that.
        /// </remarks>
        public UnitOfWork(
            IDbContextFactory<TContext> contextFactory,
            IOutboxWriter outbox,
            INotificationPublisher notificationPublisher,
            ILogger<UnitOfWork<TContext>>? logger = null)
        {
            ArgumentNullException.ThrowIfNull(contextFactory);

            this.contextFactory = contextFactory;
            Context = contextFactory.CreateDbContext();
            this.outbox = outbox;
            transactionalOutbox = outbox as ITransactionalOutboxWriter;
            this.notificationPublisher = notificationPublisher;
            this.logger = logger;
        }

        /// <summary>
        /// Creates a unit of work with its own <typeparamref name="TContext"/> instance, created via
        /// <paramref name="contextFactory"/>, that also saves the worker messages its entities raise
        /// (<see cref="IWorkerMessageSource"/>).
        /// </summary>
        /// <param name="contextFactory">Creates the owned context - once now, and again by <see cref="RollbackAsync"/>.</param>
        /// <param name="outbox">
        /// Where integration events and worker messages are published. When it is an
        /// <see cref="ITransactionalOutboxWriter"/>, they are added to <see cref="Context"/> and
        /// saved in the same transaction as the changes; otherwise they are published once those
        /// changes are saved.
        /// </param>
        /// <param name="notificationPublisher">Where domain events are dispatched.</param>
        /// <param name="workerMessages">The module's worker message sender, which checks the module can send each worker message raised (see <see cref="IWorkerMessageSender.Validate"/>).</param>
        /// <param name="logger">Records the messages the outbox cannot store (see <see cref="IOutboxWriter.Validate"/>); optional.</param>
        /// <exception cref="ArgumentNullException"><paramref name="contextFactory"/> or <paramref name="workerMessages"/> is <c>null</c>.</exception>
        public UnitOfWork(
            IDbContextFactory<TContext> contextFactory,
            IOutboxWriter outbox,
            INotificationPublisher notificationPublisher,
            IWorkerMessageSender workerMessages,
            ILogger<UnitOfWork<TContext>>? logger = null)
            : this(contextFactory, outbox, notificationPublisher, logger)
        {
            ArgumentNullException.ThrowIfNull(workerMessages);

            this.workerMessages = workerMessages;
        }

        /// <summary>
        /// The context instance currently owned by this unit of work. Register repositories to
        /// resolve this same instance within the same DI scope, so they share it with
        /// <see cref="CommitAsync"/> - but re-resolve it after calling <see cref="RollbackAsync"/>,
        /// which replaces it with a new instance.
        /// </summary>
        public TContext Context { get; private set; }

        /// <inheritdoc/>
        public async Task CommitAsync(CancellationToken cancellationToken = default)
        {
            await PreSaveChangesAsync(cancellationToken);

            _ = await Context.SaveChangesAsync(cancellationToken);

            await PostSaveChangesAsync(cancellationToken);
        }

        /// <summary>
        /// Discards every change tracked so far, without ever touching the database - only
        /// meaningful before <see cref="CommitAsync"/>, since EF Core's implicit-transaction
        /// <c>SaveChanges</c> gives no way to undo a commit that already succeeded.
        /// </summary>
        /// <remarks>
        /// Clearing the change tracker (<c>ChangeTracker.Clear()</c>) is not enough on its own: it
        /// stops tracking modified entities without restoring the property values application code
        /// already mutated in memory, which would leave those objects silently wrong even though
        /// they're no longer tracked. EF Core also has no general, reliable way to revert an
        /// arbitrary tracked graph (relationship/navigation changes in particular) one entity at a
        /// time. The only way to guarantee a true reset is to discard the context outright: this
        /// disposes the current <see cref="Context"/> and replaces it with a freshly created one
        /// from the same <see cref="IDbContextFactory{TContext}"/>.
        /// Anything obtained through the old context - including entities returned by repositories
        /// earlier in this unit of work - is invalid afterwards. A repository that resolved
        /// <see cref="Context"/> before this call must not be used again; re-resolve it (or the
        /// repository) after rolling back.
        /// </remarks>
        public async Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            // Outbox rows added to the discarded context are discarded with it.
            addedToTransactionalOutbox = false;
            pendingIntegrationEvents.Clear();
            pendingWorkerMessages.Clear();

            var previousContext = Context;

            Context = await contextFactory.CreateDbContextAsync(cancellationToken);

            await previousContext.DisposeAsync();
        }

        /// <summary>
        /// Runs before <see cref="DbContext.SaveChangesAsync(CancellationToken)"/>: processes
        /// pending deletes, dispatches domain events, and collects integration events and worker
        /// messages - adding them to <see cref="Context"/> when the outbox is an <see cref="ITransactionalOutboxWriter"/>,
        /// otherwise keeping them for publishing after the commit succeeds. Override to add steps
        /// to this phase.
        /// </summary>
        /// <exception cref="InvalidIntegrationEventException">The outbox cannot store an integration event raised: nothing is saved.</exception>
        /// <exception cref="InvalidWorkerMessageException">The module cannot send a worker message raised (see <see cref="IWorkerMessageSender.Validate"/>): nothing is saved.</exception>
        protected virtual async Task PreSaveChangesAsync(CancellationToken cancellationToken = default)
        {
            // Let entities being deleted raise their events before the change tracker forgets them.
            DoOnDeleteProcessing();

            // Dispatched synchronously, in-process, before the changes are saved: domain event
            // handlers are part of the same unit of work and can still influence what gets
            // persisted (e.g. by mutating another aggregate).
            await DispatchDomainEventsAsync(cancellationToken);

            // Collected last so integration events and worker messages raised by cascading domain
            // event handlers above are captured too. Not published yet - only once the transaction commits.
            CollectIntegrationEvents();
            CollectWorkerMessages();

            // Before anything is saved: a message the outbox cannot store, or a worker message the
            // module cannot send, fails the whole commit.
            ValidateIntegrationEvents();
            ValidateWorkerMessages();

            // A transactional outbox saves them with the changes instead: SaveChanges then
            // commits both or neither, with no window where one is saved without the other.
            if (transactionalOutbox is not null && pendingIntegrationEvents.Count + pendingWorkerMessages.Count > 0)
            {
                transactionalOutbox.AddToContext(Context, [.. pendingIntegrationEvents, .. pendingWorkerMessages]);
                pendingIntegrationEvents.Clear();
                pendingWorkerMessages.Clear();
                addedToTransactionalOutbox = true;
            }
        }

        /// <summary>
        /// Runs after <see cref="DbContext.SaveChangesAsync(CancellationToken)"/> has succeeded:
        /// publishes the integration events collected during <see cref="PreSaveChangesAsync"/>,
        /// or, when they were saved in a transactional outbox, signals it that they are committed.
        /// Override to add steps to this phase.
        /// </summary>
        protected virtual async Task PostSaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (addedToTransactionalOutbox)
            {
                addedToTransactionalOutbox = false;
                transactionalOutbox!.NotifyCommitted();
            }

            // Only reached once SaveChanges has succeeded: integration events and worker messages
            // must never be handed to the outbox for a transaction that failed to commit.
            await PublishIntegrationEventsAsync(cancellationToken);
        }

        private async Task DispatchDomainEventsAsync(CancellationToken cancellationToken)
        {
            // Looping instead of a single collect-then-dispatch pass: a handler reacting to one
            // domain event may raise new ones (directly, or by mutating another aggregate). A
            // single pass would silently drop those. Keep collecting and dispatching until an
            // iteration raises nothing new.
            while (true)
            {
                var batch = CollectDomainEvents();
                if (batch.Count == 0)
                {
                    break;
                }

                foreach (var domainEvent in batch)
                {
                    await notificationPublisher.PublishAsync(domainEvent, cancellationToken);
                }
            }
        }

        private List<IDomainEvent> CollectDomainEvents()
        {
            var domainEntities = Context.ChangeTracker
               .Entries<IDomainEventSource>()
               .Where(x => x.Entity.DomainEvents.Count > 0)
               .ToList();

            var events = domainEntities.SelectMany(x => x.Entity.DomainEvents).ToList();
            domainEntities.ForEach(entity => entity.Entity.ClearDomainEvents());

            return events;
        }

        private void CollectIntegrationEvents()
        {
            var integrationEntities = Context.ChangeTracker
               .Entries<IIntegrationEventSource>()
               .Where(x => x.Entity.IntegrationEvents.Count > 0)
               .ToList();

            pendingIntegrationEvents.AddRange(integrationEntities
                .SelectMany(x => x.Entity.IntegrationEvents));

            integrationEntities.ForEach(entity => entity.Entity.ClearIntegrationEvents());
        }

        private void CollectWorkerMessages()
        {
            var sources = Context.ChangeTracker
               .Entries<IWorkerMessageSource>()
               .Where(x => x.Entity.WorkerMessages.Count > 0)
               .ToList();

            pendingWorkerMessages.AddRange(sources.SelectMany(x => x.Entity.WorkerMessages));
            sources.ForEach(entity => entity.Entity.ClearWorkerMessages());
        }

        /// <summary>
        /// Checks every collected worker message with the module's sender: the module must declare a worker
        /// inbox and handle the message's type, and its outbox must store it. Logs each one it cannot send,
        /// then throws for the first one, so nothing is saved.
        /// </summary>
        /// <exception cref="InvalidWorkerMessageException">A worker message cannot be sent.</exception>
        private void ValidateWorkerMessages()
        {
            InvalidWorkerMessageException? first = null;
            foreach (var message in pendingWorkerMessages)
            {
                var validation = workerMessages?.Validate(message)
                    ?? MessageValidation.Invalid($"this unit of work was created without the module's {nameof(IWorkerMessageSender)}: create it with the constructor taking one to send worker messages.");
                if (validation.IsValid)
                {
                    continue;
                }

                logger?.LogError(
                    "Worker message {MessageType} cannot be sent: {Reason} (paths: {Paths}). The commit is cancelled.",
                    message.GetType().FullName,
                    validation.Reason,
                    validation.Paths);
                first ??= new InvalidWorkerMessageException(message, validation);
            }

            if (first is not null)
            {
                pendingIntegrationEvents.Clear();
                pendingWorkerMessages.Clear();
                throw first;
            }
        }

        /// <summary>
        /// Checks every collected integration event against the outbox. For each one it cannot
        /// store, records the type and the JSON paths that change - never the values, unless the
        /// outbox was configured to include the payload - in the logs and on the current activity.
        /// Then throws for the first one, so nothing is saved.
        /// </summary>
        /// <exception cref="InvalidIntegrationEventException">The outbox cannot store an event.</exception>
        private void ValidateIntegrationEvents()
        {
            InvalidIntegrationEventException? first = null;
            foreach (var integrationEvent in pendingIntegrationEvents)
            {
                var validation = outbox.Validate(integrationEvent);
                if (validation.IsValid)
                {
                    continue;
                }

                var type = integrationEvent.GetType().FullName;
                logger?.LogError(
                    "Integration event {MessageType} cannot be stored by the outbox: {Reason} (paths: {Paths}). Payload: {Payload}. The commit is cancelled.",
                    type,
                    validation.Reason,
                    validation.Paths,
                    validation.Payload ?? "(not included)");

                _ = Activity.Current?.AddEvent(new ActivityEvent(
                    "polochon.outbox.invalid_event",
                    tags: new ActivityTagsCollection
                    {
                        ["polochon.message.type"] = type,
                        ["polochon.validation.reason"] = validation.Reason,
                        ["polochon.validation.paths"] = string.Join(", ", validation.Paths),
                    }));

                first ??= new InvalidIntegrationEventException(integrationEvent, validation);
            }

            if (first is not null)
            {
                pendingIntegrationEvents.Clear();
                pendingWorkerMessages.Clear();
                throw first;
            }
        }

        private async Task PublishIntegrationEventsAsync(CancellationToken cancellationToken)
        {
            foreach (var integrationEvent in pendingIntegrationEvents)
            {
                await outbox.PublishMessageAsync(integrationEvent, cancellationToken);
            }

            pendingIntegrationEvents.Clear();

            foreach (var workerMessage in pendingWorkerMessages)
            {
                await outbox.PublishMessageAsync(workerMessage, cancellationToken);
            }

            pendingWorkerMessages.Clear();
        }

        private void DoOnDeleteProcessing()
        {
            var deletedEntries = Context.ChangeTracker
                .Entries<IRaiseEventOnDelete>()
                .Where(e => e.State == EntityState.Deleted)
                .ToList();

            foreach (var entry in deletedEntries)
            {
                entry.Entity.OnDelete();
            }
        }

        /// <summary>
        /// Disposes the owned <see cref="Context"/> when <paramref name="disposing"/> is <c>true</c>.
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            if (!disposed)
            {
                if (disposing)
                {
                    Context.Dispose();
                }

                disposed = true;
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            if (!disposed)
            {
                await Context.DisposeAsync();
                disposed = true;
            }

            GC.SuppressFinalize(this);
        }
    }
}
