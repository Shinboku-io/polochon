using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;

namespace Polochon.Messaging.SqlServer
{
    /// <summary>What a SQL Server queue throws when asked to store a message its <c>Validate</c> rejects.</summary>
    internal static class InvalidQueuedMessage
    {
        /// <summary>
        /// An <see cref="InvalidIntegrationEventException"/> for an integration event, as before
        /// queues carried other kinds of message; an <see cref="ArgumentException"/> otherwise.
        /// Neither includes the message's values.
        /// </summary>
        public static Exception For(IQueuedMessage message, MessageValidation validation, string queue)
        {
            if (message is IIntegrationEvent integrationEvent)
            {
                return new InvalidIntegrationEventException(integrationEvent, validation);
            }

            var paths = validation.Paths.Count > 0 ? $" Changed paths: {string.Join(", ", validation.Paths)}." : string.Empty;
            return new ArgumentException($"Message '{message.GetType().FullName}' cannot be stored by the {queue}: {validation.Reason}{paths}", nameof(message));
        }
    }
}
