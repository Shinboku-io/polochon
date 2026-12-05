using Polochon.Abstractions.CQRS;

namespace Shop.Contracts.Catalog
{
    /// <summary>Registers an item in the catalog. Idempotent: registering a known item again does nothing.</summary>
    public sealed record RegisterItemCommand : ICommand
    {
        /// <summary>Gets the item's identifier, chosen by the caller.</summary>
        public required Guid ItemId { get; init; }

        /// <summary>Gets the item's name.</summary>
        public required string Name { get; init; }
    }
}
