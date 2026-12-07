namespace Polochon.Abstractions.Messaging
{
    /// <summary>
    /// Thrown when a module cannot send a worker message (see <see cref="IWorkerMessageSender.Validate"/>): it
    /// declares no worker inbox, has no worker message handler for the message's type, or its outbox cannot
    /// store the message. Thrown by a unit of work before anything is saved, so neither the message nor the
    /// changes that raised it are saved; or by <see cref="IWorkerMessageSender.SendAsync"/>, which then
    /// writes nothing.
    /// </summary>
    /// <remarks>
    /// For debugging: <see cref="WorkerMessage"/> holds the message itself (never written by
    /// <see cref="Exception.ToString"/>), and <see cref="Validation"/> why it cannot be sent.
    /// </remarks>
    public sealed class InvalidWorkerMessageException : Exception
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="InvalidWorkerMessageException"/> class.
        /// </summary>
        /// <param name="workerMessage">The worker message that cannot be sent.</param>
        /// <param name="validation">Why it cannot be sent.</param>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        public InvalidWorkerMessageException(IWorkerMessage workerMessage, MessageValidation validation)
            : base(Describe(workerMessage, validation))
        {
            WorkerMessage = workerMessage;
            Validation = validation;
        }

        /// <summary>The worker message, for inspection. Never included in the exception's message.</summary>
        public IWorkerMessage WorkerMessage { get; }

        /// <summary>Why <see cref="WorkerMessage"/> cannot be sent.</summary>
        public MessageValidation Validation { get; }

        private static string Describe(IWorkerMessage workerMessage, MessageValidation validation)
        {
            ArgumentNullException.ThrowIfNull(workerMessage);
            ArgumentNullException.ThrowIfNull(validation);

            var paths = validation.Paths.Count > 0 ? $" Changed paths: {string.Join(", ", validation.Paths)}." : string.Empty;
            return $"Worker message '{workerMessage.GetType().FullName}' cannot be sent: {validation.Reason}{paths}";
        }
    }
}
