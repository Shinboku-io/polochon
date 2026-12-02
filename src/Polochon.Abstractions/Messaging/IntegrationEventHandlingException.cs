using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Results;

namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// Thrown by <see cref="IntegrationEventToCommandHandler{TEvent, TCommand}"/> when the command
    /// an integration event was mapped to reports a failure, so the event is reported as failed
    /// instead of being silently dropped.
    /// </summary>
    public sealed class IntegrationEventHandlingException : Exception
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="IntegrationEventHandlingException"/> class.
        /// </summary>
        public IntegrationEventHandlingException()
        {
            Result = CommandResult.Failure(ResultCode.UnexpectedError);
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="IntegrationEventHandlingException"/> class
        /// with a specified error message.
        /// </summary>
        /// <param name="message">The error message that explains the reason for the exception.</param>
        public IntegrationEventHandlingException(string message)
            : base(message)
        {
            Result = CommandResult.Failure(ResultCode.UnexpectedError);
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="IntegrationEventHandlingException"/> class
        /// with a specified error message and a reference to the inner exception that is the cause of this exception.
        /// </summary>
        /// <param name="message">The error message that explains the reason for the exception.</param>
        /// <param name="innerException">The exception that is the cause of the current exception.</param>
        public IntegrationEventHandlingException(string message, Exception innerException)
            : base(message, innerException)
        {
            Result = CommandResult.Failure(ResultCode.UnexpectedError);
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="IntegrationEventHandlingException"/> class
        /// for an event whose command reported <paramref name="result"/>.
        /// </summary>
        /// <remarks>
        /// <see cref="IsPoison"/> is set when the command failed validation (see <see cref="IsValidationFailure"/>).
        /// </remarks>
        /// <param name="integrationEvent">The event that failed.</param>
        /// <param name="result">The failed result of the command the event was mapped to.</param>
        public IntegrationEventHandlingException(IIntegrationEvent integrationEvent, CommandResult result)
            : this(integrationEvent, result, IsValidationFailure(result))
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="IntegrationEventHandlingException"/> class
        /// for an event whose command reported <paramref name="result"/>, saying whether the event
        /// is invalid.
        /// </summary>
        /// <param name="integrationEvent">The event that failed.</param>
        /// <param name="result">The failed result of the command the event was mapped to.</param>
        /// <param name="isPoison">Whether <paramref name="result"/> means the event itself is invalid, so it is moved to the error queue instead of being retried.</param>
        public IntegrationEventHandlingException(IIntegrationEvent integrationEvent, CommandResult result, bool isPoison)
            : base($"Handling integration event '{integrationEvent?.GetType().Name}' failed with '{result?.Result.Status}'.")
        {
            ArgumentNullException.ThrowIfNull(integrationEvent);
            ArgumentNullException.ThrowIfNull(result);

            Result = result;
            IsPoison = isPoison;
        }

        /// <summary>The failed result of the command the event was mapped to.</summary>
        public CommandResult Result { get; }

        /// <summary>
        /// Whether <see cref="Result"/> means the event itself is invalid: it is then moved to the
        /// error queue (see <see cref="PoisonMessageException.IsPoison"/>) instead of being retried.
        /// Set by <see cref="IntegrationEventToCommandHandler{TEvent, TCommand}"/> from its
        /// <c>IsPoison(CommandResult)</c>; by default, only for a validation failure.
        /// </summary>
        public bool IsPoison { get; }

        /// <summary>
        /// Whether <paramref name="result"/> reports that the command was rejected by its
        /// validation: <see cref="ResultCode.ValidationFailed"/>, or validation failures listed in
        /// <see cref="CommandResult.Errors"/>.
        /// </summary>
        /// <remarks>
        /// A validator rejecting a command with a code of its own and no validation failure list is
        /// not recognized: override <c>IsPoison(CommandResult)</c> on the converter for that code.
        /// </remarks>
        /// <param name="result">The result of the command.</param>
        /// <returns><c>true</c> if the command failed validation.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="result"/> is <c>null</c>.</exception>
        public static bool IsValidationFailure(CommandResult result)
        {
            ArgumentNullException.ThrowIfNull(result);

            return result.Result.Code == ResultCode.ValidationFailed.Code || result.Errors.Count > 0;
        }
    }
}
