using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Results;
using Shop.Notifications.Domain;
using Shop.Notifications.Infrastructure;

namespace Shop.Notifications.Application
{
    /// <summary>
    /// The second hop: sends the confirmation of a <see cref="SendOrderConfirmation"/> read from the worker
    /// inbox, in a Worker only - its sender is registered by the module's <c>ConfigureWorkerServices</c>.
    /// Idempotent on the order: a confirmation already recorded is not sent again.
    /// </summary>
    internal sealed class SendOrderConfirmationHandler : IWorkerMessageHandler<SendOrderConfirmation>
    {
        private readonly NotificationsUnitOfWork unitOfWork;
        private readonly IOrderConfirmationSender sender;

        public SendOrderConfirmationHandler(NotificationsUnitOfWork unitOfWork, IOrderConfirmationSender sender)
        {
            this.unitOfWork = unitOfWork;
            this.sender = sender;
        }

        public async ValueTask<CommandResult> HandleAsync(SendOrderConfirmation message, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(message);

            if (await unitOfWork.Confirmations.GetByIdAsync(message.OrderId, cancellationToken) is not null)
            {
                return CommandResult.Success();
            }

            // A failure here, or in the commit below, leaves the message in the worker inbox, to be retried:
            // a confirmation may then be sent twice, never lost.
            await sender.SendAsync(message.OrderId, message.ItemName, message.Quantity, cancellationToken);

            _ = await unitOfWork.Confirmations.AddAsync(new SentConfirmation(message.OrderId, DateTimeOffset.UtcNow), cancellationToken);
            await unitOfWork.CommitAsync(cancellationToken);
            return CommandResult.Success();
        }
    }
}
