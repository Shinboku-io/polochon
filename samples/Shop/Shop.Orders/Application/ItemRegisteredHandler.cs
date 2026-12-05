using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;
using Shop.Contracts.Catalog;

namespace Shop.Orders.Application
{
    /// <summary>
    /// Turns the catalog's <see cref="ItemRegistered"/> event, read from this module's inbox, into
    /// one of its own commands: the command's validation and failures decide whether the message is
    /// retried or goes to the poison queue.
    /// </summary>
    internal sealed class ItemRegisteredHandler : IntegrationEventToCommandHandler<ItemRegistered, RecordOrderableItemCommand>
    {
        public ItemRegisteredHandler(IPolochonDispatcher dispatcher)
            : base(dispatcher)
        {
        }

        protected override RecordOrderableItemCommand Map(ItemRegistered integrationEvent)
            => new(integrationEvent.ItemId, integrationEvent.Name);
    }
}
