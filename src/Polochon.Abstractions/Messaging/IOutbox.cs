using Polochon.Abstractions.Domain;

namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// Producer side of a module's outbox: stores an integration event for later delivery.
    /// Depend on this - not <see cref="IOutboxReader"/> or <see cref="IOutbox"/> - from code that
    /// only ever needs to publish (e.g. a unit of work), so it cannot accidentally read the
    /// module's own outbox.
    /// </summary>
    public interface IOutboxWriter
    {
        /// <summary>
        /// Stores an integration event for later delivery via <see cref="IOutboxReader.ReadPendingMessagesAsync"/>.
        /// </summary>
        /// <param name="message">The integration event to store.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes once the event is stored.</returns>
        ValueTask PublishMessageAsync(IIntegrationEvent message, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Bus side of a module's outbox: reads stored integration events for relay to other modules,
    /// then settles each one. Depend on this - not <see cref="IOutboxWriter"/> or
    /// <see cref="IOutbox"/> - from code that only ever needs to relay messages out (e.g. the
    /// cross-module event bus), so it cannot accidentally publish into the module's own outbox.
    /// </summary>
    /// <remarks>
    /// Read, deliver, then settle: settle every message read - with <see cref="CompleteAsync"/>
    /// once delivered, or <see cref="AbandonAsync"/> if delivery failed - before the enumeration
    /// ends. What happens to a message left unsettled, or abandoned, depends on the
    /// implementation: a durable outbox gives it back for a later attempt, so it can be delivered
    /// more than once; the in-memory default drops it.
    /// </remarks>
    public interface IOutboxReader
    {
        /// <summary>
        /// Reads the integration events currently pending in the outbox. A message read here is
        /// not removed until it is settled. Does not wait for messages published after the call
        /// starts - a caller that needs continuous delivery must poll.
        /// </summary>
        /// <param name="cancellationToken">Stops the read between two messages.</param>
        /// <returns>The pending messages, in the order they were published.</returns>
        IAsyncEnumerable<OutboxMessage> ReadPendingMessagesAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Settles a message read from this outbox as delivered: it will not be read again.
        /// </summary>
        /// <param name="message">A message returned by <see cref="ReadPendingMessagesAsync"/> on this outbox.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes once the message is settled.</returns>
        ValueTask CompleteAsync(OutboxMessage message, CancellationToken cancellationToken);

        /// <summary>
        /// Settles a message read from this outbox as not delivered, because of
        /// <paramref name="exception"/>: retried later, or given up on, as the implementation decides.
        /// </summary>
        /// <param name="message">A message returned by <see cref="ReadPendingMessagesAsync"/> on this outbox.</param>
        /// <param name="exception">Why delivery failed.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes once the message is settled.</returns>
        ValueTask AbandonAsync(OutboxMessage message, Exception exception, CancellationToken cancellationToken);
    }

    /// <summary>
    /// A module's outbox: holds the integration events the module published until the
    /// cross-module event bus has relayed them to the modules that handle them.
    /// </summary>
    /// <remarks>
    /// The default implementation (<c>MemoryOutbox</c>) is not durable: messages live only in
    /// memory for the lifetime of the current process and are lost on crash or restart, and are
    /// handed over after the transaction that raised them commits, so a crash in between loses
    /// them too. Where that is not acceptable, use a durable, transactional outbox, such as the one
    /// in <c>Polochon.Messaging.SqlServer</c> (<c>WithSqlServerOutbox</c>): it saves integration
    /// events in the same transaction as the data that raised them, and delivers them at least once.
    /// </remarks>
    public interface IOutbox : IOutboxWriter, IOutboxReader
    {
    }
}
