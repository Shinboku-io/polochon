using Polochon.Abstractions.Results;

namespace Shop.Contracts.Orders
{
    /// <summary>The orders module's failure codes.</summary>
    public static class OrdersErrors
    {
        /// <summary>The ordered item is not known (yet) to the orders module.</summary>
        public static readonly ResultCode UnknownItem = new() { Code = -2001, Status = "UNKNOWN_ITEM" };

        /// <summary>The quantity is not positive.</summary>
        public static readonly ResultCode InvalidQuantity = new() { Code = -2002, Status = "INVALID_QUANTITY" };
    }
}
