namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// A row of the poison queue table (see <see cref="ModelBuilderExtensions.AddPolochonPoisonQueue"/>):
    /// a message that was invalid, or abandoned from a monitor, with why and where it came from.
    /// </summary>
    public class PoisonRecord
    {
        /// <summary>The row's position in the poison queue, assigned by the database.</summary>
        public long Sequence { get; set; }

        /// <summary>Identifies the row (see <c>IPoisonQueueMonitor</c>).</summary>
        public Guid Id { get; set; }

        /// <summary>The message's type name, or <c>"unknown"</c> if it could not be read.</summary>
        public string MessageType { get; set; } = string.Empty;

        /// <summary>The message's content: its JSON, or what was read when it could not be read back.</summary>
        public string Content { get; set; } = string.Empty;

        /// <summary>The exception (message and stack trace) saying why the message is here.</summary>
        public string Error { get; set; } = string.Empty;

        /// <summary>Where the message was read from (a queue or table), when known.</summary>
        public string? Source { get; set; }

        /// <summary>The message's identifier in <see cref="Source"/>, when known.</summary>
        public string? SourceMessageId { get; set; }

        /// <summary>How many times the message had been read when it came here.</summary>
        public int Attempt { get; set; }

        /// <summary>When the message came here, from the database clock (UTC).</summary>
        public DateTime FailedAt { get; set; }
    }
}
