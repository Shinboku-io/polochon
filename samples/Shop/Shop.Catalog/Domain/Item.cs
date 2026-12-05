using Polochon.Abstractions.Domain;
using Shop.Contracts.Catalog;

namespace Shop.Catalog.Domain
{
    /// <summary>A catalog item: the aggregate raising <see cref="ItemRegistered"/>.</summary>
    internal sealed class Item : Entity<Guid>
    {
        private Item(Guid identifier, string name)
            : base(identifier)
        {
            Name = name;
        }

        public string Name { get; private set; }

        public static Item Register(Guid identifier, string name)
        {
            var item = new Item(identifier, name);

            // Saved with the item, in the same transaction, by a durable outbox.
            item.AddEvent(new ItemRegistered(identifier, name));
            return item;
        }
    }
}
