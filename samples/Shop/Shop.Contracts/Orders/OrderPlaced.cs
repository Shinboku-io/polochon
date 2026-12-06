using Polochon.Abstractions.Domain;

namespace Shop.Contracts.Orders
{
    /// <summary>
    /// Published by the orders module when an order is placed: a contract other modules depend on, so an
    /// immutable record, and its handlers are idempotent (delivery is at least once).
    /// </summary>
    /// <param name="OrderId">The placed order's identifier.</param>
    /// <param name="ItemId">The ordered item's identifier.</param>
    /// <param name="ItemName">The ordered item's name, as the orders module knows it.</param>
    /// <param name="Quantity">How many items are ordered.</param>
    public sealed record OrderPlaced(Guid OrderId, Guid ItemId, string ItemName, int Quantity) : IIntegrationEvent
    {
        /// <inheritdoc/>
        public Guid Id { get; init; } = Guid.NewGuid();

        /// <inheritdoc/>
        public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
    }
}
