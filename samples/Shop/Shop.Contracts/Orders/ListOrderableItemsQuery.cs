using Polochon.Abstractions.CQRS;
using Shop.Contracts.Catalog;

namespace Shop.Contracts.Orders
{
    /// <summary>
    /// Lists the items the orders module learned from the catalog's <see cref="ItemRegistered"/>
    /// events: those that can be ordered.
    /// </summary>
    public sealed record ListOrderableItemsQuery : IQuery<IReadOnlyList<ItemView>>;
}
