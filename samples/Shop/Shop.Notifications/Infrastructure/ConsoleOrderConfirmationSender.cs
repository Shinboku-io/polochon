using Microsoft.Extensions.Logging;
using Shop.Notifications.Application;

namespace Shop.Notifications.Infrastructure
{
    /// <summary>
    /// A fake <see cref="IOrderConfirmationSender"/> that logs the confirmation instead of sending it. It
    /// stands for a client holding a secret, which only a Worker registers.
    /// </summary>
    internal sealed partial class ConsoleOrderConfirmationSender : IOrderConfirmationSender
    {
        private readonly ILogger<ConsoleOrderConfirmationSender> logger;

        public ConsoleOrderConfirmationSender(ILogger<ConsoleOrderConfirmationSender> logger)
        {
            this.logger = logger;
        }

        public Task SendAsync(Guid orderId, string itemName, int quantity, CancellationToken cancellationToken)
        {
            LogConfirmationSent(orderId, quantity, itemName);
            return Task.CompletedTask;
        }

        [LoggerMessage(Level = LogLevel.Information, Message = "Order confirmation sent for order {OrderId}: {Quantity} x {ItemName}")]
        private partial void LogConfirmationSent(Guid orderId, int quantity, string itemName);
    }
}
