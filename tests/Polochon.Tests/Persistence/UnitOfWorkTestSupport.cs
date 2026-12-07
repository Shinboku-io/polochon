using Microsoft.EntityFrameworkCore;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;
using Polochon.Persistence;
using Polochon.Tests.Domain;

namespace Polochon.Tests.Persistence
{
    /// <summary>
    /// Records the payload of every <see cref="TestDomainEvent"/>/<see cref="CascadedDomainEvent"/>
    /// handled, in handling order.
    /// </summary>
    public sealed class EventRecorder
    {
        /// <summary>The payloads received so far, in handling order.</summary>
        public List<string> Received { get; } = [];
    }

    /// <summary>A handler that records every <see cref="TestDomainEvent"/> it receives.</summary>
    public sealed class RecordingDomainEventHandler : INotificationHandler<TestDomainEvent>
    {
        private readonly EventRecorder recorder;

        /// <summary>Creates the handler with the shared recorder to append to.</summary>
        public RecordingDomainEventHandler(EventRecorder recorder)
        {
            this.recorder = recorder;
        }

        /// <inheritdoc/>
        public ValueTask Handle(TestDomainEvent notification, CancellationToken cancellationToken)
        {
            recorder.Received.Add(notification.Payload);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A handler that records every <see cref="CascadedDomainEvent"/> it receives.</summary>
    public sealed class RecordingCascadedDomainEventHandler : INotificationHandler<CascadedDomainEvent>
    {
        private readonly EventRecorder recorder;

        /// <summary>Creates the handler with the shared recorder to append to.</summary>
        public RecordingCascadedDomainEventHandler(EventRecorder recorder)
        {
            this.recorder = recorder;
        }

        /// <inheritdoc/>
        public ValueTask Handle(CascadedDomainEvent notification, CancellationToken cancellationToken)
        {
            recorder.Received.Add(notification.Payload);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// A handler that reacts to <see cref="TestDomainEvent"/> by raising a
    /// <see cref="CascadedDomainEvent"/> on a brand new aggregate tracked by the same context -
    /// used to prove <see cref="Polochon.Persistence.UnitOfWork{TContext}"/> keeps collecting and
    /// dispatching domain events raised by earlier handlers, instead of dropping them.
    /// </summary>
    public sealed class CascadingDomainEventHandler : INotificationHandler<TestDomainEvent>
    {
        private readonly UnitOfWorkTestDbContext context;

        /// <summary>Creates the handler with the context to track the cascaded aggregate on.</summary>
        public CascadingDomainEventHandler(UnitOfWorkTestDbContext context)
        {
            this.context = context;
        }

        /// <inheritdoc/>
        public ValueTask Handle(TestDomainEvent notification, CancellationToken cancellationToken)
        {
            var cascaded = new TestAggregate();
            cascaded.Raise(new CascadedDomainEvent("cascaded"));
            context.Aggregates.Add(cascaded);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// An <see cref="IOutbox"/> fake that just records what was published - <c>UnitOfWork</c>
    /// never reads its own outbox, so the reader side is unused here.
    /// </summary>
    public sealed class RecordingOutbox : IOutbox
    {
        /// <summary>The payload of the test events this outbox reports as invalid.</summary>
        public const string InvalidPayload = "cannot-be-stored";

        /// <summary>The messages published so far, in publish order.</summary>
        public List<IQueuedMessage> Published { get; } = [];

        /// <inheritdoc/>
        public ValueTask PublishMessageAsync(IQueuedMessage message, CancellationToken cancellationToken)
        {
            Published.Add(message);
            return ValueTask.CompletedTask;
        }

        /// <inheritdoc/>
        public MessageValidation Validate(IQueuedMessage message)
            => message is TestIntegrationEvent { Payload: InvalidPayload }
                ? MessageValidation.Invalid("A value changes after the round trip.", ["$.Payload"])
                : MessageValidation.Valid;

        /// <inheritdoc/>
        public IAsyncEnumerable<OutboxMessage> ReadPendingMessagesAsync(CancellationToken cancellationToken)
            => throw new NotSupportedException("Not used by UnitOfWork.");

        /// <inheritdoc/>
        public ValueTask CompleteAsync(OutboxMessage message, CancellationToken cancellationToken)
            => throw new NotSupportedException("Not used by UnitOfWork.");

        /// <inheritdoc/>
        public ValueTask RetryLaterAsync(OutboxMessage message, TimeSpan delay, IReadOnlyCollection<string> remainingDestinations, CancellationToken cancellationToken)
            => throw new NotSupportedException("Not used by UnitOfWork.");

        /// <inheritdoc/>
        public ValueTask DeadLetterAsync(OutboxMessage message, IReadOnlyCollection<string> remainingDestinations, Exception reason, CancellationToken cancellationToken)
            => throw new NotSupportedException("Not used by UnitOfWork.");
    }

    /// <summary>
    /// An <see cref="ITransactionalOutboxWriter"/> fake recording, in order, what the unit of work
    /// asked of it - and whether each message was added before or after the context was saved.
    /// </summary>
    public sealed class RecordingTransactionalOutbox : ITransactionalOutboxWriter
    {
        /// <summary>Every call made, in order: "add:&lt;payload&gt;", "committed" or "publish:&lt;payload&gt;".</summary>
        public List<string> Calls { get; } = [];

        /// <summary>The context each <see cref="AddToContext"/> call received.</summary>
        public List<DbContext> Contexts { get; } = [];

        /// <inheritdoc/>
        public void AddToContext(DbContext context, IReadOnlyCollection<IQueuedMessage> messages)
        {
            Contexts.Add(context);
            Calls.AddRange(messages.Select(m => $"add:{Payload(m)}"));
        }

        /// <inheritdoc/>
        public void NotifyCommitted() => Calls.Add("committed");

        /// <inheritdoc/>
        public MessageValidation Validate(IQueuedMessage message) => MessageValidation.Valid;

        /// <inheritdoc/>
        public ValueTask PublishMessageAsync(IQueuedMessage message, CancellationToken cancellationToken)
        {
            Calls.Add($"publish:{Payload(message)}");
            return ValueTask.CompletedTask;
        }

        private static string Payload(IQueuedMessage message) => message switch
        {
            TestIntegrationEvent integrationEvent => integrationEvent.Payload,
            Polochon.Tests.Workers.DoWork work => $"work:{work.Payload}",
            _ => message.GetType().Name,
        };
    }

    /// <summary>Makes every <c>SaveChanges</c> fail, to test what happens when a commit fails.</summary>
    public sealed class FailingSaveChangesInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        /// <inheritdoc/>
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("SaveChanges failed (test).");
    }

    /// <summary>
    /// An <see cref="IDbContextFactory{TContext}"/> that always returns the same, pre-created
    /// context instance - used so tests can share one context between the unit of work under test
    /// and a handler that needs to track a second aggregate on it.
    /// </summary>
    public sealed class FixedDbContextFactory<TContext> : IDbContextFactory<TContext>
        where TContext : DbContext
    {
        private readonly TContext context;

        /// <summary>Creates the factory, always returning the given context instance.</summary>
        public FixedDbContextFactory(TContext context)
        {
            this.context = context;
        }

        /// <inheritdoc/>
        public TContext CreateDbContext() => context;
    }
}
