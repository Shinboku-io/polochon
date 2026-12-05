namespace Shop.Endpoints
{
    /// <summary>The body of <c>POST /orders</c>.</summary>
    /// <param name="ItemId">The ordered item's identifier.</param>
    /// <param name="Quantity">How many items are ordered.</param>
    public sealed record PlaceOrderRequest(Guid ItemId, int Quantity);
}
