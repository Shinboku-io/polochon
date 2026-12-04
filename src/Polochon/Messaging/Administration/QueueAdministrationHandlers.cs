using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Messaging.Administration;
using Polochon.Abstractions.Results;

namespace Polochon.Messaging.Administration
{
    /// <summary>
    /// The handlers of the queue administration requests, added to every module's dispatcher: they
    /// work on the module's own queue monitors. Each request reaches its handler only once
    /// <see cref="QueueAdministrationGuard{TRequest, TResponse}"/> accepted it.
    /// </summary>
    internal static class QueueAdministrationHandlers
    {
        /// <summary>
        /// Registers the guard of every queue administration request: called after the module's
        /// kernel behaviors, so it runs inside them and before anything the application adds.
        /// </summary>
        public static void AddGuards(IServiceCollection services)
        {
            Guard<GetQueueStatisticsQuery, ModuleQueueStatistics>(services);
            Guard<PeekQueueMessagesQuery, MessagePage>(services);
            Guard<AbandonQueueMessageCommand, CommandResult>(services);
            Guard<DeleteErrorMessageCommand, CommandResult>(services);
            Guard<RequeueErrorMessageCommand, CommandResult>(services);
            Guard<PurgeErrorQueueCommand, CommandResult>(services);
        }

        /// <summary>The handler types, scanned with the module's own handlers.</summary>
        public static readonly Type[] Types =
        [
            typeof(GetQueueStatisticsHandler),
            typeof(PeekQueueMessagesHandler),
            typeof(AbandonQueueMessageHandler),
            typeof(DeleteErrorMessageHandler),
            typeof(RequeueErrorMessageHandler),
            typeof(PurgeErrorQueueHandler),
        ];

        private static void Guard<TRequest, TResponse>(IServiceCollection services)
            where TRequest : IMessage<TResponse>, IQueueAdministrationRequest
            => services.AddScoped<IPipelineBehavior<TRequest, TResponse>, QueueAdministrationGuard<TRequest, TResponse>>();

        internal static CommandResult NotFound(string messageId)
            => CommandResult.Failure(QueueAdministrationCodes.MessageNotFound, [Error(QueueAdministrationCodes.MessageNotFound, $"Message '{messageId}' is not in the queue (any more).", "MessageId")]);

        internal static ValidationError Error(ResultCode code, string message, string? memberName = null)
            => new() { Code = code, Message = message, MemberName = memberName };
    }

    internal sealed class GetQueueStatisticsHandler(IOutboxMonitor outbox, IInboxMonitor inbox, IErrorQueueMonitor errorQueue)
        : IQueryHandler<GetQueueStatisticsQuery, ModuleQueueStatistics>
    {
        public async ValueTask<ModuleQueueStatistics> HandleAsync(GetQueueStatisticsQuery request, CancellationToken cancellationToken)
            => new(
                request.Module,
                await outbox.GetStatisticsAsync(cancellationToken),
                await inbox.GetStatisticsAsync(cancellationToken),
                await errorQueue.GetStatisticsAsync(cancellationToken));
    }

    internal sealed class PeekQueueMessagesHandler(IOutboxMonitor outbox, IInboxMonitor inbox, IErrorQueueMonitor errorQueue)
        : IQueryHandler<PeekQueueMessagesQuery, MessagePage>
    {
        public ValueTask<MessagePage> HandleAsync(PeekQueueMessagesQuery request, CancellationToken cancellationToken)
        {
            IQueueMonitor monitor = request.Queue switch
            {
                ModuleQueue.Outbox => outbox,
                ModuleQueue.Inbox => inbox,
                _ => errorQueue,
            };

            return monitor.PeekAsync(request.Cursor, request.PageSize, cancellationToken);
        }
    }

    internal sealed class AbandonQueueMessageHandler(IOutboxMonitor outbox, IInboxMonitor inbox) : ICommandHandler<AbandonQueueMessageCommand>
    {
        public async ValueTask<CommandResult> HandleAsync(AbandonQueueMessageCommand command, CancellationToken cancellationToken = default)
        {
            var abandoned = command.Queue == ModuleQueue.Outbox
                ? await outbox.AbandonAsync(command.MessageId, command.Reason, cancellationToken)
                : await inbox.AbandonAsync(command.MessageId, command.Reason, cancellationToken);

            return abandoned ? CommandResult.Success() : QueueAdministrationHandlers.NotFound(command.MessageId);
        }
    }

    internal sealed class DeleteErrorMessageHandler(IErrorQueueMonitor errorQueue) : ICommandHandler<DeleteErrorMessageCommand>
    {
        public async ValueTask<CommandResult> HandleAsync(DeleteErrorMessageCommand command, CancellationToken cancellationToken = default)
            => await errorQueue.DeleteAsync(command.MessageId, cancellationToken)
                ? CommandResult.Success()
                : QueueAdministrationHandlers.NotFound(command.MessageId);
    }

    internal sealed class RequeueErrorMessageHandler(IErrorQueueMonitor errorQueue, IInboxWriter inbox, InboxSignal signal)
        : ICommandHandler<RequeueErrorMessageCommand>
    {
        public async ValueTask<CommandResult> HandleAsync(RequeueErrorMessageCommand command, CancellationToken cancellationToken = default)
        {
            RequeueResult result;
            try
            {
                // Through the signaling writer, as the event bus delivers: an in-process inbox
                // processor handles the event at once instead of on its next poll.
                result = await errorQueue.RequeueAsync(command.MessageId, new SignalingInboxWriter(inbox, signal), cancellationToken);
            }
            catch (NotSupportedException ex)
            {
                return CommandResult.Failure(QueueAdministrationCodes.NotSupported, [QueueAdministrationHandlers.Error(QueueAdministrationCodes.NotSupported, ex.Message)]);
            }

            return result.Outcome switch
            {
                RequeueOutcome.Requeued => CommandResult.Success(),
                RequeueOutcome.NotFound => QueueAdministrationHandlers.NotFound(command.MessageId),
                _ => CommandResult.Failure(
                    QueueAdministrationCodes.MessageNotRequeueable,
                    [QueueAdministrationHandlers.Error(QueueAdministrationCodes.MessageNotRequeueable, result.Reason ?? $"Message '{command.MessageId}' cannot be requeued.", "MessageId")]),
            };
        }
    }

    internal sealed class PurgeErrorQueueHandler(IErrorQueueMonitor errorQueue) : ICommandHandler<PurgeErrorQueueCommand>
    {
        public async ValueTask<CommandResult> HandleAsync(PurgeErrorQueueCommand command, CancellationToken cancellationToken = default)
        {
            _ = await errorQueue.PurgeAsync(command.FailedBefore, cancellationToken);
            return CommandResult.Success();
        }
    }
}
