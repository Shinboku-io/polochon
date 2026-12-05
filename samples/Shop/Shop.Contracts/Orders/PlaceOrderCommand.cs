using Polochon.Abstractions.CQRS;

namespace Shop.Contracts.Orders
{
    /// <summary>Places an order for an item the orders module knows (see <see cref="ListOrderableItemsQuery"/>).</summary>
    public sealed record PlaceOrderCommand : ICommand
    {
        /// <summary>Gets the order's identifier, chosen by the caller.</summary>
        public required Guid OrderId { get; init; }

        /// <summary>Gets the ordered item's identifier.</summary>
        public required Guid ItemId { get; init; }

        /// <summary>Gets how many items are ordered.</summary>
        public required int Quantity { get; init; }
    }
}
