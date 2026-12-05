namespace Polochon.Messaging.AzureQueue
{
    /// <summary>
    /// Wire format for a message sent to the poison queue: the original message - as best as it
    /// could be captured - plus what was wrong with it and where it came from.
    /// </summary>
    public class ErrorMessageEnvelope
    {
        /// <summary>
        /// The original message's type, in the same "Namespace.ClassName, AssemblyName" format as
        /// <see cref="MessageEnvelope.MessageType"/> - or <c>"unknown"</c> if the message could not
        /// be identified at all (e.g. its envelope was invalid).
        /// </summary>
        public required string MessageType { get; set; }

        /// <summary>
        /// The original message's content, kept for inspection and replay: the event's payload when
        /// its envelope could be read, otherwise the raw queue message.
        /// </summary>
        public required string Payload { get; set; }

        /// <summary>The exception (message and stack trace) saying why the message is invalid.</summary>
        public required string Error { get; set; }

        /// <summary>When this message was moved to the poison queue.</summary>
        public DateTimeOffset FailedAt { get; set; } = DateTimeOffset.UtcNow;

        /// <summary>The queue the message was received from, when it came from one.</summary>
        public string? SourceQueue { get; set; }

        /// <summary>The message's ID in <see cref="SourceQueue"/>, when it came from one.</summary>
        public string? SourceMessageId { get; set; }

        /// <summary>How many times the message had been received from <see cref="SourceQueue"/>, when it came from one.</summary>
        public long? DequeueCount { get; set; }
    }
}
