using Polochon.Abstractions.Domain;

namespace Shop.Contracts.Catalog
{
    /// <summary>
    /// Published by the catalog when an item is registered: a contract other modules depend on, so
    /// an immutable record, and its handlers are idempotent (delivery is at least once).
    /// </summary>
    /// <param name="ItemId">The registered item's identifier.</param>
    /// <param name="Name">The registered item's name.</param>
    public sealed record ItemRegistered(Guid ItemId, string Name) : IIntegrationEvent
    {
        /// <inheritdoc/>
        public Guid Id { get; init; } = Guid.NewGuid();

        /// <inheritdoc/>
        public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
    }
}
