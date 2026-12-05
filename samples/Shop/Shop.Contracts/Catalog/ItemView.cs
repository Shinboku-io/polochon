namespace Shop.Contracts.Catalog
{
    /// <summary>An item, as a query returns it.</summary>
    /// <param name="ItemId">The item's identifier.</param>
    /// <param name="Name">The item's name.</param>
    public sealed record ItemView(Guid ItemId, string Name);
}
