using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Results;
using Shop.Orders.Domain;
using Shop.Orders.Infrastructure;

namespace Shop.Orders.Application
{
    /// <summary>Records an orderable item. Idempotent: the same event delivered twice leaves one item.</summary>
    internal sealed class RecordOrderableItemCommandHandler : ICommandHandler<RecordOrderableItemCommand>
    {
        private readonly OrdersUnitOfWork unitOfWork;

        public RecordOrderableItemCommandHandler(OrdersUnitOfWork unitOfWork)
        {
            this.unitOfWork = unitOfWork;
        }

        public async ValueTask<CommandResult> HandleAsync(RecordOrderableItemCommand command, CancellationToken cancellationToken)
        {
            var item = await unitOfWork.OrderableItems.GetByIdAsync(command.ItemId, cancellationToken);
            if (item is null)
            {
                _ = await unitOfWork.OrderableItems.AddAsync(new OrderableItem(command.ItemId, command.Name), cancellationToken);
            }
            else
            {
                item.Rename(command.Name);
            }

            await unitOfWork.CommitAsync(cancellationToken);
            return CommandResult.Success();
        }
    }
}
