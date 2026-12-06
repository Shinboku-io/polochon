using Polochon.Abstractions.Domain;

namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// Bus side of a module's inbox: hands an integration event delivered from another module's
    /// outbox off to this module. Depend on this - not <see cref="IInboxReader"/> or
    /// <see cref="IInbox"/> - from code that only ever needs to deliver messages in (e.g. the
    /// cross-module event bus), so it cannot accidentally consume the module's own inbox.
    /// </summary>
    public interface IInboxWriter
    {
        /// <summary>Stores an integration event delivered from another module, readable at once.</summary>
        /// <param name="message">The integration event delivered.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes once the event is stored.</returns>
        ValueTask PublishMessageAsync(IIntegrationEvent message, CancellationToken cancellationToken);

        /// <summary>
        /// Whether this inbox can store <paramref name="message"/> and read it back unchanged.
        /// The event bus checks it before delivering: an event this inbox cannot store stays in
        /// the sender's outbox, and is retried later for this module only.
        /// </summary>
        /// <param name="message">The integration event to check.</param>
        /// <returns>The outcome; never throws for an invalid event.</returns>
        MessageValidation Validate(IIntegrationEvent message);
    }

    /// <summary>
    /// Consumer side of a module's inbox: reads integration events delivered from other modules so
    /// this module can react to them. Depend on this - not <see cref="IInboxWriter"/> or
    /// <see cref="IInbox"/> - from code that only ever needs to consume its own inbox.
    /// </summary>
    public interface IInboxReader
    {
        /// <summary>
        /// Receives the messages readable now, one at a time. Each must be settled:
        /// <see cref="InboxMessage.CompleteAsync"/> once handled, <see cref="InboxMessage.DeadLetterAsync"/>
        /// if invalid, <see cref="InboxMessage.RetryLaterAsync"/> if handling failed. One still
        /// unsettled when the enumeration ends is made readable again. Does not wait for messages
        /// delivered after the call starts.
        /// </summary>
        /// <remarks>
        /// A message that cannot be read back as an integration event is never returned: it is
        /// moved to the module's error queue, then removed. If the error queue fails, it stays in
        /// the inbox and the enumeration throws.
        /// </remarks>
        /// <param name="cancellationToken">Stops receiving between two messages.</param>
        /// <returns>The messages received.</returns>
        IAsyncEnumerable<InboxMessage> ReceiveMessagesAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Reads the integration events readable now, without settling them: each is removed
        /// once the next one is requested, and kept if the caller's loop stops before (e.g. its
        /// body throws). Prefer <see cref="ReceiveMessagesAsync"/>, which also lets an invalid
        /// message be dead-lettered and a failed one be retried later.
        /// </summary>
        /// <param name="cancellationToken">Stops reading between two messages.</param>
        /// <returns>The integration events read.</returns>
        IAsyncEnumerable<IIntegrationEvent> ReadAllMessagesAsync(CancellationToken cancellationToken);
    }

    /// <summary>
    /// A module's inbox: the delivery point for integration events published by other modules'
    /// outboxes. The default one is in memory, so not durable; <c>Polochon.Messaging.AzureQueue</c>
    /// stores them in an Azure Storage Queue, <c>Polochon.Messaging.SqlServer</c> in a table of the
    /// module's database.
    /// </summary>
    public interface IInbox : IInboxWriter, IInboxReader
    {
    }
}
