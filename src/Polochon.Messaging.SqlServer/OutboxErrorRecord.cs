namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// A row of the outbox's error queue table (see <see cref="ModelBuilderExtensions.AddPolochonOutbox"/>):
    /// an outbox message that could not be relayed - unreadable, abandoned from the monitor, or past
    /// the event bus's delivery attempts - as it was stored, with the modules it was still owed to.
    /// </summary>
    public class OutboxErrorRecord
    {
        /// <summary>The row's position in the error queue, assigned by the database.</summary>
        public long Sequence { get; set; }

        /// <summary>Identifies the row (see <c>IOutboxErrorQueueMonitor</c>).</summary>
        public Guid Id { get; set; }

        /// <summary>The outbox message's <see cref="OutboxRecord.MessageId"/>, kept when it is requeued.</summary>
        public Guid MessageId { get; set; }

        /// <summary>The message's type name, as the outbox stored it.</summary>
        public string MessageType { get; set; } = string.Empty;

        /// <summary>The message's JSON, as the outbox stored it.</summary>
        public string Payload { get; set; } = string.Empty;

        /// <summary>The modules it was still to be delivered to, as JSON; <c>null</c> when it was never dispatched.</summary>
        public string? Destinations { get; set; }

        /// <summary>The exception (message and stack trace) saying why the message is here.</summary>
        public string Error { get; set; } = string.Empty;

        /// <summary>How many times the outbox had read the message when it came here.</summary>
        public int Attempts { get; set; }

        /// <summary>When the message came here, from the database clock (UTC).</summary>
        public DateTime FailedAt { get; set; }
    }
}
