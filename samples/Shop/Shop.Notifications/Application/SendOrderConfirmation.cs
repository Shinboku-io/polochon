using Polochon.Abstractions.Messaging;

namespace Shop.Notifications.Application
{
    /// <summary>
    /// Asks the module's Worker to confirm an order: a worker message, internal to this module (no other
    /// module ever sees it), relayed through the module's outbox to its worker inbox. An immutable record,
    /// handled idempotently: delivery is at least once.
    /// </summary>
    /// <param name="OrderId">The order to confirm.</param>
    /// <param name="ItemName">The ordered item's name.</param>
    /// <param name="Quantity">How many items are ordered.</param>
    internal sealed record SendOrderConfirmation(Guid OrderId, string ItemName, int Quantity) : IWorkerMessage;
}
