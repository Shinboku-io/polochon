using Polochon.Abstractions.CQRS;

namespace Polochon.Abstractions.Messaging.Administration
{
    /// <summary>One of a module's queues.</summary>
    public enum ModuleQueue
    {
        /// <summary>The messages the module published (its integration events), waiting to be relayed.</summary>
        Outbox,

        /// <summary>The outbox's error queue: the messages the outbox could not relay (unreadable, abandoned by an operator, or past the delivery attempts).</summary>
        OutboxErrors,

        /// <summary>The messages delivered to the module (integration events from other modules), waiting to be handled.</summary>
        Inbox,

        /// <summary>The inbox's poison queue: the messages the module could not handle (invalid, or abandoned by an operator).</summary>
        PoisonQueue,

        /// <summary>
        /// The worker inbox, when the module declares one: the worker messages the module sent itself, waiting
        /// for a Worker to handle them.
        /// </summary>
        WorkerInbox,

        /// <summary>
        /// The worker inbox's poison queue, when the module declares a worker inbox: the worker messages a
        /// Worker could not handle (invalid, or abandoned by an operator).
        /// </summary>
        WorkerPoisonQueue,
    }

    /// <summary>The key figures of every queue of a module.</summary>
    /// <param name="Module">The module's name.</param>
    /// <param name="Outbox">The figures of its outbox.</param>
    /// <param name="OutboxErrors">The figures of its outbox's error queue.</param>
    /// <param name="Inbox">The figures of its inbox.</param>
    /// <param name="PoisonQueue">The figures of its inbox's poison queue.</param>
    /// <param name="WorkerInbox">The figures of its worker inbox, or <c>null</c> when it declares none.</param>
    /// <param name="WorkerPoisonQueue">The figures of its worker inbox's poison queue, or <c>null</c> when it declares no worker inbox.</param>
    public sealed record ModuleQueueStatistics(
        string Module,
        QueueStatistics Outbox,
        QueueStatistics OutboxErrors,
        QueueStatistics Inbox,
        QueueStatistics PoisonQueue,
        QueueStatistics? WorkerInbox = null,
        QueueStatistics? WorkerPoisonQueue = null);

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
    /// Moves a pending message of <paramref name="Module"/>'s outbox to the outbox's error queue, or
    /// of its inbox (or worker inbox) to that inbox's poison queue, with <paramref name="Reason"/> as its error, so it
    /// is neither relayed nor handled (see <see cref="IOutboxMonitor.AbandonAsync"/> and
    /// <see cref="IInboxMonitor.AbandonAsync"/>). Fails with
    /// <see cref="QueueAdministrationCodes.MessageNotFound"/> when the message is not there (any
    /// more), or <see cref="QueueAdministrationCodes.MessageLeased"/> when the event bus is relaying
    /// it right now.
    /// </summary>
    /// <param name="Module">The name of the module.</param>
    /// <param name="Queue"><see cref="ModuleQueue.Outbox"/>, <see cref="ModuleQueue.Inbox"/> or <see cref="ModuleQueue.WorkerInbox"/>.</param>
    /// <param name="MessageId">The message's <see cref="MonitoredMessage.Id"/>.</param>
    /// <param name="Reason">Why it is abandoned, kept as its error in the dead-letter queue.</param>
    public sealed record AbandonQueueMessageCommand(string Module, ModuleQueue Queue, string MessageId, string Reason) : ICommand, IQueueAdministrationRequest;

    /// <summary>
    /// Deletes a message of one of <paramref name="Module"/>'s dead-letter queues for good (see
    /// <see cref="IDeadLetterQueueMonitor.DeleteAsync"/>). Fails with
    /// <see cref="QueueAdministrationCodes.MessageNotFound"/> when it is not there (any more).
    /// </summary>
    /// <param name="Module">The name of the module.</param>
    /// <param name="Queue"><see cref="ModuleQueue.OutboxErrors"/>, <see cref="ModuleQueue.PoisonQueue"/> or <see cref="ModuleQueue.WorkerPoisonQueue"/>.</param>
    /// <param name="MessageId">The message's <see cref="MonitoredMessage.Id"/>.</param>
    public sealed record DeleteErrorMessageCommand(string Module, ModuleQueue Queue, string MessageId) : ICommand, IQueueAdministrationRequest;

    /// <summary>
    /// Puts a message of one of <paramref name="Module"/>'s dead-letter queues back where it came
    /// from, then deletes it from the dead-letter queue: a message of the outbox's error queue goes
    /// back to the outbox, for the modules it was still to be delivered to (see
    /// <see cref="IOutboxErrorQueueMonitor.RequeueAsync"/>); a message of the poison queue goes back
    /// to the module's inbox (see <see cref="IPoisonQueueMonitor.RequeueAsync"/>), and a message of the
    /// worker poison queue to the module's worker inbox. For a message
    /// that can now succeed (fixed handler, fixed data, module deployed). Fails with
    /// <see cref="QueueAdministrationCodes.MessageNotFound"/>,
    /// <see cref="QueueAdministrationCodes.MessageNotRequeueable"/> or
    /// <see cref="QueueAdministrationCodes.NotSupported"/>, leaving the message where it is.
    /// </summary>
    /// <param name="Module">The name of the module.</param>
    /// <param name="Queue"><see cref="ModuleQueue.OutboxErrors"/>, <see cref="ModuleQueue.PoisonQueue"/> or <see cref="ModuleQueue.WorkerPoisonQueue"/>.</param>
    /// <param name="MessageId">The message's <see cref="MonitoredMessage.Id"/>.</param>
    public sealed record RequeueErrorMessageCommand(string Module, ModuleQueue Queue, string MessageId) : ICommand, IQueueAdministrationRequest;

    /// <summary>
    /// Deletes for good every message of one of <paramref name="Module"/>'s dead-letter queues that
    /// failed before <paramref name="FailedBefore"/>, or all of them when it is <c>null</c> (see
    /// <see cref="IDeadLetterQueueMonitor.PurgeAsync"/>).
    /// </summary>
    /// <param name="Module">The name of the module.</param>
    /// <param name="Queue"><see cref="ModuleQueue.OutboxErrors"/>, <see cref="ModuleQueue.PoisonQueue"/> or <see cref="ModuleQueue.WorkerPoisonQueue"/>.</param>
    /// <param name="FailedBefore">Only delete messages that failed before this time; <c>null</c> for all of them.</param>
    public sealed record PurgeErrorQueueCommand(string Module, ModuleQueue Queue, DateTimeOffset? FailedBefore = null) : ICommand, IQueueAdministrationRequest;
}
