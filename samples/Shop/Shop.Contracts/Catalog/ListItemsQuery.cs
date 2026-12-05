using Polochon.Abstractions.CQRS;

namespace Shop.Contracts.Catalog
{
    /// <summary>Lists the catalog's items.</summary>
    public sealed record ListItemsQuery : IQuery<IReadOnlyList<ItemView>>;
}
