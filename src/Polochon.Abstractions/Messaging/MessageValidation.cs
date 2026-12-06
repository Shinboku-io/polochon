namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// Whether an outbox or inbox can store a message (see <see cref="IQueuedMessage"/>) and read it back unchanged (see
    /// <see cref="IOutboxWriter.Validate"/> and <see cref="IInboxWriter.Validate"/>). An in-memory
    /// queue keeps the event itself, so it accepts any event; a persistent one checks that the
    /// event is the same after a round trip through its own serialization.
    /// </summary>
    public sealed record MessageValidation
    {
        private MessageValidation(bool isValid, IReadOnlyList<string> paths, string? reason, string? payload)
        {
            IsValid = isValid;
            Paths = paths;
            Reason = reason;
            Payload = payload;
        }

        /// <summary>A valid result.</summary>
        public static MessageValidation Valid { get; } = new(true, [], null, null);

        /// <summary>Whether the event can be stored and read back unchanged.</summary>
        public bool IsValid { get; }

        /// <summary>
        /// The JSON paths whose values change after the round trip (e.g. <c>$.Items[0].Price</c>),
        /// never the values themselves; empty when valid, or when the event could not be read back at all.
        /// </summary>
        public IReadOnlyList<string> Paths { get; }

        /// <summary>Why the event is invalid, without any of its values; <c>null</c> when valid.</summary>
        public string? Reason { get; }

        /// <summary>
        /// The event's full serialization, only when the queue was configured to include it for
        /// debugging (it may hold personal data); otherwise <c>null</c>.
        /// </summary>
        public string? Payload { get; }

        /// <summary>Creates an invalid result.</summary>
        /// <param name="reason">Why the event is invalid, without any of its values.</param>
        /// <param name="paths">The JSON paths whose values change after the round trip.</param>
        /// <param name="payload">The event's full serialization, only when configured for debugging.</param>
        /// <returns>The invalid result.</returns>
        /// <exception cref="ArgumentException"><paramref name="reason"/> is empty.</exception>
        public static MessageValidation Invalid(string reason, IReadOnlyList<string>? paths = null, string? payload = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(reason);

            return new(false, paths ?? [], reason, payload);
        }
    }
}
