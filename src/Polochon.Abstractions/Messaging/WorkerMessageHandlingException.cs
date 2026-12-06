using Polochon.Abstractions.Results;

namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// Reported by a Worker when the handler of a worker message (<see cref="IWorkerMessageHandler{TMessage}"/>)
    /// returned a failed <see cref="CommandResult"/>, so the message is settled as failed instead of being
    /// silently dropped: moved to the worker inbox's poison queue when <see cref="IsPoison"/>, and otherwise
    /// kept in the worker inbox and retried. It is what the poison queue and the drain's result
    /// (<c>InboxDrainResult.Error</c>) record for such a message.
    /// </summary>
    public sealed class WorkerMessageHandlingException : Exception
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="WorkerMessageHandlingException"/> class for a worker
        /// message whose handler reported <paramref name="result"/>.
        /// </summary>
        /// <remarks>
        /// <see cref="IsPoison"/> is set when the result is a validation failure (see
        /// <see cref="IntegrationEventHandlingException.IsValidationFailure"/>).
        /// </remarks>
        /// <param name="workerMessage">The worker message that failed.</param>
        /// <param name="result">The failed result of its handling.</param>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        public WorkerMessageHandlingException(IWorkerMessage workerMessage, CommandResult result)
            : base($"Handling worker message '{workerMessage?.GetType().Name}' failed with '{result?.Result.Status}'.")
        {
            ArgumentNullException.ThrowIfNull(workerMessage);
            ArgumentNullException.ThrowIfNull(result);

            Result = result;
            IsPoison = IntegrationEventHandlingException.IsValidationFailure(result);
        }

        /// <summary>The failed result of the worker message's handling.</summary>
        public CommandResult Result { get; }

        /// <summary>
        /// Whether <see cref="Result"/> means the worker message itself is invalid (a validation failure): it is
        /// then moved to the worker inbox's poison queue (see <see cref="PoisonMessageException.IsPoison"/>)
        /// instead of being retried.
        /// </summary>
        public bool IsPoison { get; }
    }
}
