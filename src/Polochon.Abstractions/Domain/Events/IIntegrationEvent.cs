using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;

namespace Polochon.Abstractions.Domain
{
    /// <summary>
    /// A versioned, published fact meant for other modules. Published to the outbox only after
    /// the owning transaction has committed. Must not also be an <see cref="IDomainEvent"/>: the
    /// two model different concerns and changing one must not force a breaking change onto the
    /// other. See <see cref="Entity{TIdentifier}.AddEvent"/>, which enforces this. It travels
    /// through the module's queues like any <see cref="IQueuedMessage"/>.
    /// </summary>
    public interface IIntegrationEvent : INotification, IQueuedMessage
    {
    }
}
