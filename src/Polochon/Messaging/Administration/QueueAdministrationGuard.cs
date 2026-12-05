using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging.Administration;
using Polochon.Abstractions.Results;

namespace Polochon.Messaging.Administration
{
    /// <summary>
    /// Checks a queue administration request before anything else handles it: first its own
    /// arguments, then the module's <see cref="IQueueAdministrationPolicy"/> - rejecting every
    /// request when the module has none, so queue administration stays off until the application
    /// decides who may use it.
    /// </summary>
    /// <remarks>
    /// A pipeline behavior rather than a validator: registered right after the module's kernel
    /// behaviors, it always runs before the application's own validators and the handler, and a
    /// rejection still becomes a failed <see cref="CommandResult"/> for a command.
    /// </remarks>
    internal sealed class QueueAdministrationGuard<TRequest, TResponse>(IServiceProvider services) : IPipelineBehavior<TRequest, TResponse>
        where TRequest : IMessage<TResponse>, IQueueAdministrationRequest
    {
        public async ValueTask<TResponse> HandleAsync(TRequest request, MessageHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
        {
            await ValidateAsync(request, cancellationToken);
            return await next();
        }

        private async ValueTask ValidateAsync(TRequest request, CancellationToken cancellationToken)
        {
            var errors = Check(request);
            if (errors.Count > 0)
            {
                throw new MessageValidationException(errors);
            }

            if (services.GetService<IQueueAdministrationPolicy>() is not { } policy)
            {
                throw new MessageValidationException(
                [
                    QueueAdministrationHandlers.Error(
                        QueueAdministrationCodes.NotEnabled,
                        $"Queue administration is not enabled for module '{request.Module}': register WithQueueAdministration<TModule, TPolicy>() with a policy deciding who may use it."),
                ]);
            }

            var rejected = await policy.ValidateAsync(request, cancellationToken);
            if (rejected.Count > 0)
            {
                throw new MessageValidationException(rejected);
            }
        }

        private static List<ValidationError> Check(TRequest request)
        {
            var errors = new List<ValidationError>();
            switch (request)
            {
                case PeekQueueMessagesQuery peek:
                    Require(errors, Enum.IsDefined(peek.Queue), "Queue", $"Unknown queue '{peek.Queue}'.");
                    Require(errors, peek.PageSize is >= 1 and <= PeekQueueMessagesQuery.MaxPageSize, "PageSize", $"The page size must be between 1 and {PeekQueueMessagesQuery.MaxPageSize}.");
                    break;
                case AbandonQueueMessageCommand abandon:
                    Require(errors, abandon.Queue is ModuleQueue.Outbox or ModuleQueue.Inbox, "Queue", "Only an outbox or inbox message can be abandoned; delete a dead-letter queue message instead.");
                    RequireId(errors, abandon.MessageId);
                    Require(errors, !string.IsNullOrWhiteSpace(abandon.Reason), "Reason", "A reason is required: it is kept as the message's error.");
                    break;
                case DeleteErrorMessageCommand delete:
                    RequireDeadLetterQueue(errors, delete.Queue);
                    RequireId(errors, delete.MessageId);
                    break;
                case RequeueErrorMessageCommand requeue:
                    RequireDeadLetterQueue(errors, requeue.Queue);
                    RequireId(errors, requeue.MessageId);
                    break;
                case PurgeErrorQueueCommand purge:
                    RequireDeadLetterQueue(errors, purge.Queue);
                    break;
            }

            return errors;
        }

        private static void RequireDeadLetterQueue(List<ValidationError> errors, ModuleQueue queue)
            => Require(errors, queue is ModuleQueue.OutboxErrors or ModuleQueue.PoisonQueue, "Queue", "Only a dead-letter queue (OutboxErrors or PoisonQueue) holds messages to delete, requeue or purge.");

        private static void RequireId(List<ValidationError> errors, string messageId)
            => Require(errors, !string.IsNullOrWhiteSpace(messageId), "MessageId", "A message id is required.");

        private static void Require(List<ValidationError> errors, bool condition, string memberName, string message)
        {
            if (!condition)
            {
                errors.Add(QueueAdministrationHandlers.Error(ResultCode.ValidationFailed, message, memberName));
            }
        }
    }
}
