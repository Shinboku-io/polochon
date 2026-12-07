using Polochon.Abstractions.Messaging;
using Shop.Contracts.Orders;

namespace Shop.Notifications.Application
{
    /// <summary>
    /// The first hop: maps the orders module's <see cref="OrderPlaced"/> event, read from this module's
    /// inbox by its Host, to a <see cref="SendOrderConfirmation"/> worker message, written to the module's
    /// outbox. The event bus then relays it to the module's worker inbox, the second hop. The Host only
    /// records the work: it holds no sender.
    /// </summary>
    internal sealed class OrderPlacedHandler : IntegrationEventToWorkerMessageHandler<OrderPlaced, SendOrderConfirmation>
    {
        public OrderPlacedHandler(IWorkerMessageSender sender)
            : base(sender)
        {
        }

        protected override SendOrderConfirmation Map(OrderPlaced integrationEvent)
            => new(integrationEvent.OrderId, integrationEvent.ItemName, integrationEvent.Quantity);
    }
}
