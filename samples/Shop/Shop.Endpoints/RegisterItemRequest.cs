namespace Shop.Endpoints
{
    /// <summary>The body of <c>POST /catalog/items</c>.</summary>
    /// <param name="Name">The item's name.</param>
    public sealed record RegisterItemRequest(string Name);
}
