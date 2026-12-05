using Polochon.Abstractions.Domain;

namespace Shop.Orders.Domain
{
    /// <summary>An order for an orderable item.</summary>
    internal sealed class Order : Entity<Guid>
    {
        public Order(Guid identifier, Guid itemId, int quantity)
            : base(identifier)
        {
            ItemId = itemId;
            Quantity = quantity;
        }

        public Guid ItemId { get; private set; }

        public int Quantity { get; private set; }
    }
}
