using Polochon.Abstractions.Domain;

namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// Write side of a module's outbox: where the module's integration events are published.
    /// Depend on this - not <see cref="IOutboxReader"/> or <see cref="IOutbox"/> - from code that
    /// only publishes.
    /// </summary>
    public interface IOutboxWriter
    {
        /// <summary>Stores an integration event, readable at once by <see cref="IOutboxReader.ReadPendingMessagesAsync"/>.</summary>
        /// <param name="message">The integration event to publish. Integration events are immutable records, and handled idempotently.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes once the event is stored.</returns>
        ValueTask PublishMessageAsync(IIntegrationEvent message, CancellationToken cancellationToken);

        /// <summary>
        /// Whether this outbox can store <paramref name="message"/> and read it back unchanged. A
        /// unit of work checks every event it raised before committing, and throws an
        /// <see cref="InvalidIntegrationEventException"/> - saving nothing - for one that is not.
        /// </summary>
        /// <param name="message">The integration event to check.</param>
        /// <returns>The outcome; never throws for an invalid event.</returns>
        MessageValidation Validate(IIntegrationEvent message);
    }

    /// <summary>
    /// Read side of a module's outbox, used by the event bus. Every message read must be settled:
    /// <see cref="CompleteAsync"/> once delivered, <see cref="RetryLaterAsync"/> otherwise.
    /// </summary>
    /// <remarks>
    /// A message read is leased: other readers do not see it until it is settled, or until the
    /// lease expires (e.g. its reader crashed). A message is never removed except by
    /// <see cref="CompleteAsync"/>, or moved to the outbox's error queue (<see cref="DeadLetterAsync"/>, or
    /// <see cref="IOutboxMonitor.AbandonAsync"/> from the monitor).
    /// </remarks>
    public interface IOutboxReader
    {
        /// <summary>
        /// Reads, and leases, the messages readable now, in the order they became readable. Does
        /// not wait for messages published after the call starts.
        /// </summary>
        /// <param name="cancellationToken">Stops reading between two messages.</param>
        /// <returns>The messages readable now.</returns>
        IAsyncEnumerable<OutboxMessage> ReadPendingMessagesAsync(CancellationToken cancellationToken);

        /// <summary>Removes a message once every destination has it.</summary>
        /// <param name="message">A message read from this outbox.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes once the message is removed.</returns>
        ValueTask CompleteAsync(OutboxMessage message, CancellationToken cancellationToken);

        /// <summary>
        /// Gives a message back, to be read again after <paramref name="delay"/> - at the end of
        /// the queue - and then delivered only to <paramref name="remainingDestinations"/>.
        /// </summary>
        /// <param name="message">A message read from this outbox.</param>
        /// <param name="delay">How long before the message is readable again.</param>
        /// <param name="remainingDestinations">The names of the modules that did not get the message yet; it is no longer delivered to the others.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes once the message is given back.</returns>
        ValueTask RetryLaterAsync(OutboxMessage message, TimeSpan delay, IReadOnlyCollection<string> remainingDestinations, CancellationToken cancellationToken);

        /// <summary>
        /// Moves a message to the outbox's error queue (see <see cref="IOutboxMonitor.ErrorQueue"/>),
        /// with <paramref name="reason"/> and the modules it is still to be delivered to, then
        /// removes it from the outbox - atomically for a durable outbox. Used by the event bus once
        /// a message has used up its delivery attempts; an operator can requeue it from there.
        /// </summary>
        /// <param name="message">A message read from this outbox.</param>
        /// <param name="remainingDestinations">The names of the modules that did not get the message yet; requeueing it delivers it to them only.</param>
        /// <param name="reason">Why the message could not be relayed.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes once the message is in the error queue.</returns>
        /// <exception cref="Exception">The error queue could not be written to: the message stays in the outbox.</exception>
        ValueTask DeadLetterAsync(OutboxMessage message, IReadOnlyCollection<string> remainingDestinations, Exception reason, CancellationToken cancellationToken);
    }

    /// <summary>
    /// A module's outbox: where its integration events wait until the event bus has delivered them
    /// to every module handling them. The default one is in memory, so not durable (lost on
    /// restart, and published only once the transaction committed); <c>Polochon.Messaging.SqlServer</c>
    /// stores them in the module's database, in the same transaction as the changes.
    /// </summary>
    public interface IOutbox : IOutboxWriter, IOutboxReader
    {
    }
}
