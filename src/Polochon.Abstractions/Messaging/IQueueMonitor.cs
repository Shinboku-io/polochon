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

        /// <summary>
        /// The queue's key figures for a dashboard: how many messages it holds, since when the
        /// oldest one is there, how many wait for a retry and the highest attempt number.
        /// </summary>
        /// <remarks>
        /// The default implementation only gives the count (see <see cref="CountAsync"/>) and the
        /// oldest message as the first one <see cref="PeekAsync"/> returns; queues that know more
        /// override it.
        /// </remarks>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The figures; those the queue cannot give are <c>null</c>.</returns>
        async ValueTask<QueueStatistics> GetStatisticsAsync(CancellationToken cancellationToken)
        {
            var count = await CountAsync(cancellationToken).ConfigureAwait(false);
            var first = count == 0 ? null : (await PeekAsync(null, 1, cancellationToken).ConfigureAwait(false)).Messages.FirstOrDefault();

            return new QueueStatistics(count, Capabilities.HasFlag(QueueMonitorCapabilities.ExactCount), first?.EnqueuedAt, Waiting: null, MaxAttempt: null);
        }
    }

    /// <summary>
    /// Operator access to a module's outbox (see <see cref="IQueueMonitor"/>), with a way to take a
    /// message that cannot be delivered out of it, into the outbox's own error queue.
    /// </summary>
    public interface IOutboxMonitor : IQueueMonitor
    {
        /// <summary>
        /// The outbox's error queue: the messages it could not relay - unreadable, abandoned, or
        /// past the event bus's delivery attempts - stored alongside it (in the same database for a
        /// durable outbox), so they can be requeued to this outbox.
        /// </summary>
        IOutboxErrorQueueMonitor ErrorQueue { get; }

        /// <summary>
        /// Moves a pending message to the outbox's <see cref="ErrorQueue"/> with
        /// <paramref name="reason"/>, keeping the modules it is still to be delivered to, so it is
        /// no longer relayed. A message the event bus is relaying right now is left alone.
        /// </summary>
        /// <param name="messageId">The message's <see cref="MonitoredMessage.Id"/>.</param>
        /// <param name="reason">Why it is abandoned, recorded with it in the error queue.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>What was done: abandoned, not found, or left because it is being relayed.</returns>
        /// <exception cref="Exception">The error queue could not be written to: the message stays in the outbox.</exception>
        ValueTask<AbandonOutcome> AbandonAsync(string messageId, string reason, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Operator access to a module's inbox (see <see cref="IQueueMonitor"/>), with a way to take a
    /// message that keeps failing out of it.
    /// </summary>
    public interface IInboxMonitor : IQueueMonitor
    {
        /// <summary>
        /// Moves a message to the module's poison queue with <paramref name="reason"/>, then removes
        /// it from the inbox, so it is no longer handled.
        /// </summary>
        /// <param name="messageId">The message's <see cref="MonitoredMessage.Id"/>.</param>
        /// <param name="reason">Why it is abandoned, recorded with it in the poison queue.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns><c>true</c> if the message was abandoned; <c>false</c> if it is not in the inbox (any more), or cannot be reached (see <see cref="QueueMonitorCapabilities.AbandonAny"/>).</returns>
        /// <exception cref="Exception">The poison queue could not be written to: the message stays in the inbox.</exception>
        ValueTask<bool> AbandonAsync(string messageId, string reason, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Operator access to a dead-letter queue (see <see cref="IQueueMonitor"/>): an outbox's error
    /// queue (<see cref="IOutboxErrorQueueMonitor"/>) or an inbox's poison queue
    /// (<see cref="IPoisonQueueMonitor"/>), whose messages wait for an operator to delete or
    /// requeue them.
    /// </summary>
    public interface IDeadLetterQueueMonitor : IQueueMonitor
    {
        /// <summary>Deletes a message from the queue for good.</summary>
        /// <param name="messageId">The message's <see cref="MonitoredMessage.Id"/>.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns><c>true</c> if the message was deleted; <c>false</c> if it is not in the queue (any more).</returns>
        ValueTask<bool> DeleteAsync(string messageId, CancellationToken cancellationToken);

        /// <summary>
        /// Deletes for good every message of the queue that failed before
        /// <paramref name="failedBefore"/>, or every message when it is <c>null</c>.
        /// </summary>
        /// <remarks>
        /// The default implementation pages from the start of the queue with <see cref="IQueueMonitor.PeekAsync"/>
        /// and deletes the matching messages one by one, until a page has none left; queues that
        /// can delete in bulk override it.
        /// </remarks>
        /// <param name="failedBefore">Only delete messages that failed before this time; <c>null</c> for all of them.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>How many messages were deleted.</returns>
        async ValueTask<long> PurgeAsync(DateTimeOffset? failedBefore, CancellationToken cancellationToken)
        {
            const int PageSize = 100;
            long deleted = 0;
            while (true)
            {
                var page = await PeekAsync(null, PageSize, cancellationToken).ConfigureAwait(false);
                var deletedFromPage = 0;
                foreach (var message in page.Messages.Where(x => failedBefore is null || x.EnqueuedAt < failedBefore))
                {
                    if (await DeleteAsync(message.Id, cancellationToken).ConfigureAwait(false))
                    {
                        deletedFromPage++;
                    }
                }

                deleted += deletedFromPage;
                if (deletedFromPage == 0)
                {
                    return deleted;
                }
            }
        }
    }

    /// <summary>
    /// Operator access to an outbox's error queue (see <see cref="IOutboxMonitor.ErrorQueue"/>):
    /// the messages the outbox could not relay, each with the modules it was still to
    /// be delivered to (<see cref="MonitoredMessage.Destinations"/>).
    /// </summary>
    public interface IOutboxErrorQueueMonitor : IDeadLetterQueueMonitor
    {
        /// <summary>
        /// Puts a message of the error queue back into its outbox, for the modules it was still to
        /// be delivered to (all of those handling it when it was never dispatched), then deletes it
        /// from the error queue - atomically for a durable outbox. The event bus then relays it
        /// again; the module that published it never receives it.
        /// </summary>
        /// <param name="messageId">The message's <see cref="MonitoredMessage.Id"/>.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>Whether the message was requeued, and why not.</returns>
        ValueTask<RequeueResult> RequeueAsync(string messageId, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Operator access to an inbox's poison queue (see <see cref="IPoisonQueue"/>): the messages
    /// the module could not handle.
    /// </summary>
    public interface IPoisonQueueMonitor : IDeadLetterQueueMonitor
    {
        /// <summary>
        /// Delivers a message of the poison queue again: rebuilds the <see cref="IQueuedMessage"/> it holds,
        /// writes it to <paramref name="inbox"/>, then deletes it from the poison queue. The message
        /// stays in the poison queue when it cannot be rebuilt, the inbox rejects it, or writing it
        /// fails.
        /// </summary>
        /// <remarks>
        /// At least once: if deleting it fails once it is written, it is both in the inbox and still
        /// in the poison queue - handlers being idempotent, requeueing it again is harmless. The
        /// default implementation throws <see cref="NotSupportedException"/>.
        /// </remarks>
        /// <param name="messageId">The message's <see cref="MonitoredMessage.Id"/>.</param>
        /// <param name="inbox">The inbox to write the message to: the module's own.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>Whether the message was requeued, and why not.</returns>
        /// <exception cref="NotSupportedException">This poison queue cannot requeue its messages.</exception>
        ValueTask<RequeueResult> RequeueAsync(string messageId, IInboxWriter inbox, CancellationToken cancellationToken)
            => throw new NotSupportedException($"{GetType().Name} cannot requeue its messages.");
    }

    /// <summary>What <see cref="IOutboxMonitor.AbandonAsync"/> did with a message.</summary>
    public enum AbandonOutcome
    {
        /// <summary>The message was moved to the error queue.</summary>
        Abandoned,

        /// <summary>No pending message has this id (any more).</summary>
        NotFound,

        /// <summary>The event bus is relaying the message right now (it holds its lease); it stays. Try again later.</summary>
        Leased,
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

    /// <summary>The key figures of a queue - see <see cref="IQueueMonitor.GetStatisticsAsync"/>.</summary>
    /// <param name="Count">How many messages the queue holds, readable or waiting for a retry.</param>
    /// <param name="IsExactCount">Whether <paramref name="Count"/> is exact rather than approximate.</param>
    /// <param name="OldestEnqueuedAt">When the oldest message was queued; <c>null</c> when the queue is empty or cannot tell.</param>
    /// <param name="Waiting">How many messages wait for a retry or are being handled; <c>null</c> when the queue cannot tell.</param>
    /// <param name="MaxAttempt">The highest attempt number among the messages; <c>null</c> when the queue is empty or cannot tell.</param>
    public sealed record QueueStatistics(long Count, bool IsExactCount, DateTimeOffset? OldestEnqueuedAt, long? Waiting, int? MaxAttempt);

    /// <summary>What a dead-letter queue's <c>RequeueAsync</c> did with a message.</summary>
    public enum RequeueOutcome
    {
        /// <summary>The message is back in its queue (the inbox or the outbox) and was deleted from the dead-letter queue.</summary>
        Requeued,

        /// <summary>No message has this id in the dead-letter queue (any more).</summary>
        NotFound,

        /// <summary>The message cannot be rebuilt as an <see cref="IQueuedMessage"/> (unknown type, unreadable content); it stays.</summary>
        Unreadable,

        /// <summary>The inbox cannot store the message (see <see cref="IInboxWriter.Validate"/>); it stays.</summary>
        RejectedByInbox,
    }

    /// <summary>The outcome of a dead-letter queue's <c>RequeueAsync</c>.</summary>
    /// <param name="Outcome">What was done with the message.</param>
    /// <param name="Reason">Why it was not requeued; <c>null</c> when it was.</param>
    public sealed record RequeueResult(RequeueOutcome Outcome, string? Reason = null)
    {
        /// <summary>The message was requeued.</summary>
        public static RequeueResult Requeued { get; } = new(RequeueOutcome.Requeued);

        /// <summary>The message is not in the dead-letter queue.</summary>
        public static RequeueResult NotFound { get; } = new(RequeueOutcome.NotFound);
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
