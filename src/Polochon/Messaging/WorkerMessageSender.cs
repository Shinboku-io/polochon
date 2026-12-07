using Polochon.Abstractions.Messaging;

namespace Polochon.Messaging
{
    /// <summary>
    /// A module's <see cref="IWorkerMessageSender"/>: checks the module can send a worker message - it
    /// declares a worker inbox, handles the message's type, and its outbox can store it - then writes it to
    /// the module's outbox.
    /// </summary>
    internal sealed class WorkerMessageSender : IWorkerMessageSender
    {
        private readonly IOutboxWriter outbox;
        private readonly WorkerMessageRoute route;

        public WorkerMessageSender(IOutboxWriter outbox, WorkerMessageRoute route)
        {
            this.outbox = outbox;
            this.route = route;
        }

        public MessageValidation Validate(IWorkerMessage message)
        {
            ArgumentNullException.ThrowIfNull(message);

            if (!route.HasWorkerInbox)
            {
                return MessageValidation.Invalid($"module '{route.ModuleName}' declares no worker inbox: declare one (WithWorker), and run the module as a Worker to handle its worker messages.");
            }

            if (!route.Handles(message.GetType()))
            {
                return MessageValidation.Invalid($"module '{route.ModuleName}' has no worker message handler (IWorkerMessageHandler<{message.GetType().Name}>) for it: only the module itself handles its worker messages.");
            }

            return outbox.Validate(message);
        }

        public async ValueTask SendAsync(IWorkerMessage message, CancellationToken cancellationToken)
        {
            var validation = Validate(message);
            if (!validation.IsValid)
            {
                throw new InvalidWorkerMessageException(message, validation);
            }

            await outbox.PublishMessageAsync(message, cancellationToken);
        }
    }

    /// <summary>
    /// Where a module's worker messages go: whether it declares a worker inbox, and the worker message types
    /// its handlers handle (read from its assemblies, so known where the handlers are not registered).
    /// </summary>
    internal sealed class WorkerMessageRoute
    {
        private readonly IReadOnlySet<Type> handled;

        public WorkerMessageRoute(string moduleName, bool hasWorkerInbox, IReadOnlySet<Type> handled)
        {
            ModuleName = moduleName;
            HasWorkerInbox = hasWorkerInbox;
            this.handled = handled;
        }

        public string ModuleName { get; }

        public bool HasWorkerInbox { get; }

        public bool Handles(Type messageType) => handled.Contains(messageType);
    }
}
