using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Results;

namespace Shop.Notifications.Application
{
    /// <summary>
    /// Validates a <see cref="SendOrderConfirmation"/> in the Worker's message pipeline, before its handler:
    /// a message it rejects can never succeed, so it goes to the worker poison queue instead of being retried.
    /// Registered only where the module runs as a Worker, like the handler.
    /// </summary>
    internal sealed class SendOrderConfirmationValidator : IMessageValidator<SendOrderConfirmation, CommandResult>
    {
        public ValueTask ValidateAsync(SendOrderConfirmation request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);

            return request.Quantity <= 0 || string.IsNullOrWhiteSpace(request.ItemName)
                ? throw new MessageValidationException(NotificationsErrors.InvalidConfirmation, $"Order {request.OrderId} has no item name or a quantity that is not positive.")
                : ValueTask.CompletedTask;
        }
    }
}
