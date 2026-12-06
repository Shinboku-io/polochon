using Polochon.Abstractions.Domain;
using Shop.Contracts.Orders;

namespace Shop.Orders.Domain
{
    /// <summary>An order for an orderable item: the aggregate raising <see cref="OrderPlaced"/>.</summary>
    internal sealed class Order : Entity<Guid>
    {
        private Order(Guid identifier, Guid itemId, int quantity)
            : base(identifier)
        {
            ItemId = itemId;
            Quantity = quantity;
        }

        public Guid ItemId { get; private set; }

        public int Quantity { get; private set; }

        public static Order Place(Guid identifier, OrderableItem item, int quantity)
        {
            var order = new Order(identifier, item.Identifier, quantity);

            // Saved with the order, in the same transaction, by a durable outbox.
            order.AddEvent(new OrderPlaced(identifier, item.Identifier, item.Name, quantity));
            return order;
        }
    }
}
