using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Results;
using Shop.Catalog.Domain;
using Shop.Catalog.Infrastructure;
using Shop.Contracts.Catalog;

namespace Shop.Catalog.Application
{
    /// <summary>Registers an item, once: a caller retrying the same command changes nothing.</summary>
    internal sealed class RegisterItemCommandHandler : ICommandHandler<RegisterItemCommand>
    {
        private readonly CatalogUnitOfWork unitOfWork;

        public RegisterItemCommandHandler(CatalogUnitOfWork unitOfWork)
        {
            this.unitOfWork = unitOfWork;
        }

        public async ValueTask<CommandResult> HandleAsync(RegisterItemCommand command, CancellationToken cancellationToken)
        {
            if (await unitOfWork.Items.GetByIdAsync(command.ItemId, cancellationToken) is null)
            {
                _ = await unitOfWork.Items.AddAsync(Item.Register(command.ItemId, command.Name), cancellationToken);
                await unitOfWork.CommitAsync(cancellationToken);
            }

            return CommandResult.Success();
        }
    }
}
