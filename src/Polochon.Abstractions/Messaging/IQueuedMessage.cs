namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// A message that travels through a module's queues: its outbox and the outbox's error queue,
    /// its inbox and the inbox's poison queue. A durable queue stores it by its type name and its
    /// JSON payload (see <see cref="JsonRoundTrip"/>), so the kind of a stored message follows from
    /// its type.
    /// </summary>
    /// <remarks>
    /// Integration events (see <see cref="Domain.IIntegrationEvent"/>) are one kind of queued
    /// message; other kinds, internal to a module, travel through the same queues. Like an
    /// integration event, a queued message is an immutable record, and handled idempotently:
    /// delivery is at least once.
    /// </remarks>
    public interface IQueuedMessage
    {
    }
}
