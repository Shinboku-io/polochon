namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// Read access to a queue for operators: how many messages it holds, and every message in
    /// queue order - including those waiting for a retry, which readers do not see yet.
    /// </summary>
    /// <remarks>
    /// A queue that cannot provide everything says so in <see cref="Capabilities"/> (e.g. an Azure
    /// Storage Queue only gives an approximate count, and only peeks the first visible messages).
    /// </remarks>
    public interface IQueueMonitor
    {
        /// <summary>What this monitor can provide.</summary>
        QueueMonitorCapabilities Capabilities { get; }

        /// <summary>How many messages the queue holds, readable or waiting for a retry.</summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The count; approximate unless <see cref="QueueMonitorCapabilities.ExactCount"/> is set.</returns>
        ValueTask<long> CountAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Reads a page of messages in queue order, without removing or leasing them.
        /// </summary>
        /// <param name="cursor">Where to start: <c>null</c> for the start of the queue, otherwise <see cref="MessagePage.NextCursor"/> of the previous page.</param>
        /// <param name="pageSize">The most messages to return; at least 1.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The page, with the cursor of the next one.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="pageSize"/> is less than 1.</exception>
        /// <exception cref="ArgumentException"><paramref name="cursor"/> was not returned by this monitor.</exception>
        ValueTask<MessagePage> PeekAsync(string? cursor, int pageSize, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Operator access to a module's outbox (see <see cref="IQueueMonitor"/>), with a way to take a
    /// message that cannot be delivered out of it.
    /// </summary>
    public interface IOutboxMonitor : IQueueMonitor
    {
        /// <summary>
        /// Moves a message to the module's error queue with <paramref name="reason"/>, then removes
        /// it from the outbox, so it is no longer delivered.
        /// </summary>
        /// <param name="messageId">The message's <see cref="MonitoredMessage.Id"/>.</param>
        /// <param name="reason">Why it is abandoned, recorded with it in the error queue.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns><c>true</c> if the message was abandoned; <c>false</c> if it is not in the outbox (any more).</returns>
        /// <exception cref="Exception">The error queue could not be written to: the message stays in the outbox.</exception>
        ValueTask<bool> AbandonAsync(string messageId, string reason, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Operator access to a module's inbox (see <see cref="IQueueMonitor"/>), with a way to take a
    /// message that keeps failing out of it.
    /// </summary>
    public interface IInboxMonitor : IQueueMonitor
    {
        /// <summary>
        /// Moves a message to the module's error queue with <paramref name="reason"/>, then removes
        /// it from the inbox, so it is no longer handled.
        /// </summary>
        /// <param name="messageId">The message's <see cref="MonitoredMessage.Id"/>.</param>
        /// <param name="reason">Why it is abandoned, recorded with it in the error queue.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns><c>true</c> if the message was abandoned; <c>false</c> if it is not in the inbox (any more), or cannot be reached (see <see cref="QueueMonitorCapabilities.AbandonAny"/>).</returns>
        /// <exception cref="Exception">The error queue could not be written to: the message stays in the inbox.</exception>
        ValueTask<bool> AbandonAsync(string messageId, string reason, CancellationToken cancellationToken);
    }

    /// <summary>Operator access to a module's error queue (see <see cref="IQueueMonitor"/>).</summary>
    public interface IErrorQueueMonitor : IQueueMonitor
    {
        /// <summary>Deletes a message from the error queue for good.</summary>
        /// <param name="messageId">The message's <see cref="MonitoredMessage.Id"/>.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns><c>true</c> if the message was deleted; <c>false</c> if it is not in the error queue (any more).</returns>
        ValueTask<bool> DeleteAsync(string messageId, CancellationToken cancellationToken);
    }

    /// <summary>What an <see cref="IQueueMonitor"/> can provide.</summary>
    [Flags]
    public enum QueueMonitorCapabilities
    {
        /// <summary>Only an approximate count, and the first messages readable now.</summary>
        None = 0,

        /// <summary><see cref="IQueueMonitor.CountAsync"/> is exact.</summary>
        ExactCount = 1,

        /// <summary><see cref="IQueueMonitor.PeekAsync"/> pages through the whole queue, not only its first messages.</summary>
        PeekAll = 2,

        /// <summary><see cref="IQueueMonitor.PeekAsync"/> also returns messages waiting for a retry or leased by a reader.</summary>
        PeekWaiting = 4,

        /// <summary>Any message can be abandoned or deleted by id, not only one readable now.</summary>
        AbandonAny = 8,

        /// <summary>Everything above.</summary>
        All = ExactCount | PeekAll | PeekWaiting | AbandonAny,
    }

    /// <summary>A page of messages read by <see cref="IQueueMonitor.PeekAsync"/>.</summary>
    /// <param name="Messages">The messages, in queue order.</param>
    /// <param name="NextCursor">The cursor of the next page, or <c>null</c> when this is the last one.</param>
    public sealed record MessagePage(IReadOnlyList<MonitoredMessage> Messages, string? NextCursor);

    /// <summary>A message as seen by an <see cref="IQueueMonitor"/>.</summary>
    /// <param name="Id">Identifies the message in its queue.</param>
    /// <param name="MessageType">The message's type name.</param>
    /// <param name="Content">The message's serialized content, as the queue holds it.</param>
    /// <param name="Attempt">How many times the message has been read.</param>
    /// <param name="EnqueuedAt">When the message entered the queue.</param>
    /// <param name="VisibleAt">From when readers see it again, or <c>null</c> when it is readable now.</param>
    /// <param name="LastError">Why its last attempt failed, if it did and the queue keeps it.</param>
    /// <param name="Destinations">For an outbox message retried for some modules only, their names; otherwise <c>null</c>.</param>
    public sealed record MonitoredMessage(
        string Id,
        string MessageType,
        string Content,
        int Attempt,
        DateTimeOffset EnqueuedAt,
        DateTimeOffset? VisibleAt,
        string? LastError,
        IReadOnlyCollection<string>? Destinations);
}
