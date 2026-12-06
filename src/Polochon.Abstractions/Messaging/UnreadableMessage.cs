namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// A message that could not be read back as an <see cref="IQueuedMessage"/> (invalid envelope,
    /// unknown type, invalid JSON), kept as it was found so it can be inspected and replayed from a
    /// dead-letter queue (see <see cref="IPoisonQueue.PublishUnreadableMessageAsync"/>).
    /// </summary>
    /// <param name="Source">Where the message was read from, e.g. a queue or table name.</param>
    /// <param name="MessageId">The message's identifier in <paramref name="Source"/>, if it has one.</param>
    /// <param name="MessageType">The message's type name as written, or <c>"unknown"</c> if it could not be read.</param>
    /// <param name="Content">The message's content as it was read.</param>
    /// <param name="Attempt">How many times the message has been read, this time included.</param>
    public sealed record UnreadableMessage(string Source, string? MessageId, string MessageType, string Content, int Attempt);
}
