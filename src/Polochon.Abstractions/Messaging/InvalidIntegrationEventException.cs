using Polochon.Abstractions.Domain;

namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// Thrown by a unit of work, before anything is saved, when an integration event it raised
    /// cannot be stored by the module's outbox (see <see cref="IOutboxWriter.Validate"/>): the
    /// transaction is not committed, so neither the event nor the changes that raised it are saved.
    /// This is a bug in the event's type, reported to the code that committed.
    /// </summary>
    /// <remarks>
    /// For debugging: <see cref="IntegrationEvent"/> holds the event itself (visible in a debugger
    /// or to the caller, never written by <see cref="Exception.ToString"/>), and
    /// <see cref="Validation"/> the JSON paths that change. The full serialization is only in
    /// <see cref="MessageValidation.Payload"/> when the outbox is configured to include it.
    /// </remarks>
    public sealed class InvalidIntegrationEventException : Exception
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="InvalidIntegrationEventException"/> class.
        /// </summary>
        /// <param name="integrationEvent">The invalid event.</param>
        /// <param name="validation">Why the outbox cannot store it.</param>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        public InvalidIntegrationEventException(IIntegrationEvent integrationEvent, MessageValidation validation)
            : base(Describe(integrationEvent, validation))
        {
            IntegrationEvent = integrationEvent;
            Validation = validation;
        }

        /// <summary>The invalid event, for inspection. Never included in the exception's message.</summary>
        public IIntegrationEvent IntegrationEvent { get; }

        /// <summary>Why the outbox cannot store <see cref="IntegrationEvent"/>.</summary>
        public MessageValidation Validation { get; }

        private static string Describe(IIntegrationEvent integrationEvent, MessageValidation validation)
        {
            ArgumentNullException.ThrowIfNull(integrationEvent);
            ArgumentNullException.ThrowIfNull(validation);

            var paths = validation.Paths.Count > 0 ? $" Changed paths: {string.Join(", ", validation.Paths)}." : string.Empty;
            return $"Integration event '{integrationEvent.GetType().FullName}' cannot be stored by the outbox: {validation.Reason}{paths}";
        }
    }
}
