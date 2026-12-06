using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Results;
using Shop.Contracts.Orders;
using Shop.Orders.Domain;
using Shop.Orders.Infrastructure;

namespace Shop.Orders.Application
{
    /// <summary>Places an order for an item this module knows, publishing <see cref="OrderPlaced"/>. Idempotent on the order's identifier.</summary>
    internal sealed class PlaceOrderCommandHandler : ICommandHandler<PlaceOrderCommand>
    {
        private readonly OrdersUnitOfWork unitOfWork;

        public PlaceOrderCommandHandler(OrdersUnitOfWork unitOfWork)
        {
            this.unitOfWork = unitOfWork;
        }

        public async ValueTask<CommandResult> HandleAsync(PlaceOrderCommand command, CancellationToken cancellationToken)
        {
            if (command.Quantity <= 0)
            {
                return CommandResult.Failure(OrdersErrors.InvalidQuantity);
            }

            if (await unitOfWork.Orders.GetByIdAsync(command.OrderId, cancellationToken) is not null)
            {
                return CommandResult.Success();
            }

            // Known once the catalog's ItemRegistered event has been handled from this module's inbox.
            if (await unitOfWork.OrderableItems.GetByIdAsync(command.ItemId, cancellationToken) is not { } item)
            {
                return CommandResult.Failure(OrdersErrors.UnknownItem);
            }

            _ = await unitOfWork.Orders.AddAsync(Order.Place(command.OrderId, item, command.Quantity), cancellationToken);
            await unitOfWork.CommitAsync(cancellationToken);
            return CommandResult.Success();
        }
    }
}
