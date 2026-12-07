namespace Shop.Notifications.Application
{
    /// <summary>
    /// Sends an order's confirmation to the customer. Registered only where the module runs as a Worker:
    /// in an application, the client of a mail or messaging service, holding its secret.
    /// </summary>
    internal interface IOrderConfirmationSender
    {
        /// <summary>Sends the confirmation of an order.</summary>
        /// <param name="orderId">The order's identifier.</param>
        /// <param name="itemName">The ordered item's name.</param>
        /// <param name="quantity">How many items are ordered.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes once the confirmation is sent.</returns>
        Task SendAsync(Guid orderId, string itemName, int quantity, CancellationToken cancellationToken);
    }
}
