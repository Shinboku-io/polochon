namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// A message received from a module's inbox (see <see cref="IInboxReader.ReceiveMessagesAsync"/>),
    /// which stays in the inbox until it is settled: <see cref="CompleteAsync"/> once handled,
    /// <see cref="DeadLetterAsync"/> if it is invalid, <see cref="RetryLaterAsync"/> if handling it failed.
    /// </summary>
    public abstract class InboxMessage
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="InboxMessage"/> class.
        /// </summary>
        /// <param name="id">Identifies the message in its inbox (see <see cref="IInboxMonitor"/>).</param>
        /// <param name="message">The message received, e.g. an integration event.</param>
        /// <param name="attempt">How many times the message has been received, this time included: 1 the first time.</param>
        /// <exception cref="ArgumentException"><paramref name="id"/> is empty.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="message"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="attempt"/> is less than 1.</exception>
        protected InboxMessage(string id, IQueuedMessage message, int attempt)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            ArgumentNullException.ThrowIfNull(message);
            ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);

            Id = id;
            Message = message;
            Attempt = attempt;
        }

        /// <summary>Identifies the message in its inbox (see <see cref="IInboxMonitor"/>).</summary>
        public string Id { get; }

        /// <summary>The message received, e.g. an integration event.</summary>
        public IQueuedMessage Message { get; }

        /// <summary>How many times the message has been received, this time included: 1 the first time.</summary>
        public int Attempt { get; }

        /// <summary>Removes the message from the inbox, once it has been handled.</summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes once the message is removed.</returns>
        public abstract ValueTask CompleteAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Moves the message to the inbox's poison queue with <paramref name="reason"/>, then removes
        /// it from the inbox. Only for an invalid message (see <see cref="PoisonMessageException.IsPoison"/>).
        /// </summary>
        /// <param name="reason">Why the message is invalid.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes once the message is in the poison queue and removed from the inbox.</returns>
        /// <exception cref="Exception">The poison queue could not be written to: the message stays in the inbox.</exception>
        public abstract ValueTask DeadLetterAsync(Exception reason, CancellationToken cancellationToken);

        /// <summary>
        /// Leaves the message in the inbox after handling it failed with <paramref name="reason"/>: hidden
        /// from readers for the inbox's retry delay (30 minutes by default for Polochon's inboxes), then
        /// received again. It stays visible to the inbox's monitor meanwhile.
        /// </summary>
        /// <remarks>
        /// Where the message is received again, relative to the others, depends on the implementation: the
        /// in-memory inbox moves it to the end of its queue; the SQL Server inbox keeps its place in insertion
        /// order, so once visible again it comes before the messages written after it; Azure Storage Queues
        /// guarantee no order. Handlers must not rely on the order of the messages they receive.
        /// </remarks>
        /// <param name="reason">Why handling the message failed.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes once the message is given back.</returns>
        public abstract ValueTask RetryLaterAsync(Exception reason, CancellationToken cancellationToken);
    }
}
