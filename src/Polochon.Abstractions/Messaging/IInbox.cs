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
        /// <summary>
        /// Buffers an integration event delivered from another module, for later processing via
        /// <see cref="IInboxReceiver.ReceiveMessagesAsync"/> or <see cref="IInboxReader.ReadAllMessagesAsync"/>.
        /// </summary>
        ValueTask PublishMessageAsync(IIntegrationEvent message, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Consumer side of a module's inbox: reads integration events delivered from other modules so
    /// this module can react to them. Depend on this - not <see cref="IInboxWriter"/> or
    /// <see cref="IInbox"/> - from code that only ever needs to consume its own inbox (e.g. the
    /// module's own inbox-processing loop), so it cannot accidentally publish into it as if it were
    /// another module's bus delivery.
    /// </summary>
    public interface IInboxReader
    {
        /// <summary>
        /// Reads the integration events currently in the inbox. It does not wait for messages
        /// delivered after the call starts - a caller that needs continuous processing must poll.
        /// When a message is removed depends on the inbox: the in-memory inbox removes it as soon
        /// as it is returned; a durable inbox removes it once the next message is requested, and
        /// keeps it if the caller's loop stops (e.g. its body throws) before that.
        /// </summary>
        /// <remarks>
        /// Prefer <see cref="IInboxReceiver.ReceiveMessagesAsync"/> when the inbox implements it:
        /// it settles each message explicitly, and lets an invalid one be dead-lettered.
        /// </remarks>
        IAsyncEnumerable<IIntegrationEvent> ReadAllMessagesAsync(CancellationToken cancellationToken);
    }

    /// <summary>
    /// An inbox whose messages stay in it until they are settled (see <see cref="InboxMessage"/>),
    /// so a message is removed only once it has been handled, or moved to the error queue. The
    /// inbox processor uses it when the module's <see cref="IInboxReader"/> implements it.
    /// </summary>
    public interface IInboxReceiver
    {
        /// <summary>
        /// Receives the messages currently in the inbox, one at a time. Each must be settled
        /// (<see cref="InboxMessage.CompleteAsync"/>, <see cref="InboxMessage.DeadLetterAsync"/> or
        /// <see cref="InboxMessage.AbandonAsync"/>); one still unsettled when the enumeration ends
        /// is abandoned. Does not wait for messages delivered after the call starts.
        /// </summary>
        /// <remarks>
        /// A message that cannot be read back as an integration event is never returned: it is
        /// moved to the module's error queue, then removed. If the error queue fails, it stays in
        /// the inbox and the enumeration throws.
        /// </remarks>
        /// <param name="cancellationToken">Stops receiving between two messages.</param>
        /// <returns>The messages received, in the order the inbox hands them out.</returns>
        IAsyncEnumerable<InboxMessage> ReceiveMessagesAsync(CancellationToken cancellationToken);
    }

    /// <summary>
    /// A module's inbox: the delivery point for integration events published by other modules'
    /// outboxes.
    /// </summary>
    public interface IInbox : IInboxWriter, IInboxReader
    {
    }
}
