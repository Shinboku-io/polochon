using Polochon.Abstractions.CQRS;

namespace Polochon.Abstractions.Messaging.Administration
{
    /// <summary>One of a module's queues.</summary>
    public enum ModuleQueue
    {
        /// <summary>The integration events the module published, waiting to be relayed.</summary>
        Outbox,

        /// <summary>The integration events delivered to the module, waiting to be handled.</summary>
        Inbox,

        /// <summary>The messages that could not be handled or relayed (invalid, or abandoned by an operator).</summary>
        ErrorQueue,
    }

    /// <summary>The key figures of every queue of a module.</summary>
    /// <param name="Module">The module's name.</param>
    /// <param name="Outbox">The figures of its outbox.</param>
    /// <param name="Inbox">The figures of its inbox.</param>
    /// <param name="ErrorQueue">The figures of its error queue.</param>
    public sealed record ModuleQueueStatistics(string Module, QueueStatistics Outbox, QueueStatistics Inbox, QueueStatistics ErrorQueue);

    /// <summary>Gets the key figures of every queue of <paramref name="Module"/> (see <see cref="IQueueMonitor.GetStatisticsAsync"/>).</summary>
    /// <param name="Module">The name of the module.</param>
    public sealed record GetQueueStatisticsQuery(string Module) : IQuery<ModuleQueueStatistics>, IQueueAdministrationRequest;

    /// <summary>Reads a page of one of <paramref name="Module"/>'s queues, without removing messages (see <see cref="IQueueMonitor.PeekAsync"/>).</summary>
    /// <param name="Module">The name of the module.</param>
    /// <param name="Queue">The queue to read.</param>
    /// <param name="Cursor"><c>null</c> for the start of the queue, otherwise <see cref="MessagePage.NextCursor"/> of the previous page.</param>
    /// <param name="PageSize">The most messages to return, from 1 to <see cref="MaxPageSize"/>.</param>
    public sealed record PeekQueueMessagesQuery(string Module, ModuleQueue Queue, string? Cursor = null, int PageSize = PeekQueueMessagesQuery.DefaultPageSize)
        : IQuery<MessagePage>, IQueueAdministrationRequest
    {
        /// <summary>The page size used when none is given.</summary>
        public const int DefaultPageSize = 50;

        /// <summary>The largest page size accepted.</summary>
        public const int MaxPageSize = 500;
    }

    /// <summary>
    /// Moves a pending message of <paramref name="Module"/>'s outbox or inbox to its error queue,
    /// with <paramref name="Reason"/> as its error, so it is neither relayed nor handled (see
    /// <see cref="IOutboxMonitor.AbandonAsync"/>). Fails with <see cref="QueueAdministrationCodes.MessageNotFound"/>
    /// when the message is not there (any more).
    /// </summary>
    /// <param name="Module">The name of the module.</param>
    /// <param name="Queue"><see cref="ModuleQueue.Outbox"/> or <see cref="ModuleQueue.Inbox"/>.</param>
    /// <param name="MessageId">The message's <see cref="MonitoredMessage.Id"/>.</param>
    /// <param name="Reason">Why it is abandoned, kept as its error in the error queue.</param>
    public sealed record AbandonQueueMessageCommand(string Module, ModuleQueue Queue, string MessageId, string Reason) : ICommand, IQueueAdministrationRequest;

    /// <summary>
    /// Deletes a message of <paramref name="Module"/>'s error queue for good (see
    /// <see cref="IErrorQueueMonitor.DeleteAsync"/>). Fails with
    /// <see cref="QueueAdministrationCodes.MessageNotFound"/> when it is not there (any more).
    /// </summary>
    /// <param name="Module">The name of the module.</param>
    /// <param name="MessageId">The message's <see cref="MonitoredMessage.Id"/>.</param>
    public sealed record DeleteErrorMessageCommand(string Module, string MessageId) : ICommand, IQueueAdministrationRequest;

    /// <summary>
    /// Delivers a message of <paramref name="Module"/>'s error queue to the module's inbox again,
    /// then deletes it from the error queue (see <see cref="IErrorQueueMonitor.RequeueAsync"/>):
    /// for an event whose handling can now succeed (fixed handler, fixed data). Fails with
    /// <see cref="QueueAdministrationCodes.MessageNotFound"/>,
    /// <see cref="QueueAdministrationCodes.MessageNotRequeueable"/> or
    /// <see cref="QueueAdministrationCodes.NotSupported"/>, leaving the message where it is.
    /// </summary>
    /// <param name="Module">The name of the module.</param>
    /// <param name="MessageId">The message's <see cref="MonitoredMessage.Id"/>.</param>
    public sealed record RequeueErrorMessageCommand(string Module, string MessageId) : ICommand, IQueueAdministrationRequest;

    /// <summary>
    /// Deletes for good every message of <paramref name="Module"/>'s error queue that failed before
    /// <paramref name="FailedBefore"/>, or all of them when it is <c>null</c> (see
    /// <see cref="IErrorQueueMonitor.PurgeAsync"/>).
    /// </summary>
    /// <param name="Module">The name of the module.</param>
    /// <param name="FailedBefore">Only delete messages that failed before this time; <c>null</c> for all of them.</param>
    public sealed record PurgeErrorQueueCommand(string Module, DateTimeOffset? FailedBefore = null) : ICommand, IQueueAdministrationRequest;
}
