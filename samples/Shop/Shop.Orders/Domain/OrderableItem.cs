using Polochon.Abstractions.Domain;

namespace Shop.Orders.Domain
{
    /// <summary>An item the orders module learned from the catalog: its own copy, so it never asks the catalog.</summary>
    internal sealed class OrderableItem : Entity<Guid>
    {
        public OrderableItem(Guid identifier, string name)
            : base(identifier)
        {
            Name = name;
        }

        public string Name { get; private set; }

        public void Rename(string name) => Name = name;
    }
}
