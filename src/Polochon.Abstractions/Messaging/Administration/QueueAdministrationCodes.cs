using Polochon.Abstractions.Results;

namespace Polochon.Abstractions.Messaging.Administration
{
    /// <summary>
    /// The failure codes of queue administration requests (see <see cref="IQueueAdministrationRequest"/>).
    /// </summary>
    public static class QueueAdministrationCodes
    {
        /// <summary>The module has no <see cref="IQueueAdministrationPolicy"/>: queue administration is not enabled for it.</summary>
        public static readonly ResultCode NotEnabled = new() { Code = -10, Status = "QUEUE_ADMINISTRATION_NOT_ENABLED" };

        /// <summary>For policies: the caller may not administer this module's queues.</summary>
        public static readonly ResultCode Forbidden = new() { Code = -11, Status = "QUEUE_ADMINISTRATION_FORBIDDEN" };

        /// <summary>No message has this id in the queue (any more).</summary>
        public static readonly ResultCode MessageNotFound = new() { Code = -12, Status = "QUEUE_MESSAGE_NOT_FOUND" };

        /// <summary>The dead-letter queue message cannot be put back: it cannot be rebuilt as an integration event, or its queue rejects it.</summary>
        public static readonly ResultCode MessageNotRequeueable = new() { Code = -13, Status = "QUEUE_MESSAGE_NOT_REQUEUEABLE" };

        /// <summary>The queue's provider cannot perform this operation (e.g. requeue from a poison queue that does not support it).</summary>
        public static readonly ResultCode NotSupported = new() { Code = -14, Status = "QUEUE_OPERATION_NOT_SUPPORTED" };

        /// <summary>The event bus is relaying the outbox message right now (it holds its lease): try again once it is settled.</summary>
        public static readonly ResultCode MessageLeased = new() { Code = -15, Status = "QUEUE_MESSAGE_LEASED" };
    }
}
