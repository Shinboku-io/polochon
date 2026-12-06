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

        /// <summary>The dead-letter queue a request names (checked by the guard: the outbox's error queue, the poison queue, or the worker poison queue).</summary>
        internal static IDeadLetterQueueMonitor DeadLetterQueue(ModuleQueue queue, IOutboxMonitor outbox, IPoisonQueueMonitor poisonQueue, IServiceProvider services)
            => queue switch
            {
                ModuleQueue.OutboxErrors => outbox.ErrorQueue,
                ModuleQueue.WorkerPoisonQueue => WorkerPoisonQueue(services),
                _ => poisonQueue,
            };

        /// <summary>The module's worker inbox monitor (the guard checked the module declares one).</summary>
        internal static IInboxMonitor WorkerInbox(IServiceProvider services)
            => services.GetRequiredKeyedService<IInboxMonitor>(PolochonQueueKeys.Worker);

        /// <summary>The module's worker poison queue monitor (the guard checked the module declares one).</summary>
        internal static IPoisonQueueMonitor WorkerPoisonQueue(IServiceProvider services)
            => services.GetRequiredKeyedService<IPoisonQueueMonitor>(PolochonQueueKeys.Worker);

        internal static ValidationError Error(ResultCode code, string message, string? memberName = null)
            => new() { Code = code, Message = message, MemberName = memberName };
    }

    internal sealed class GetQueueStatisticsHandler(IOutboxMonitor outbox, IInboxMonitor inbox, IPoisonQueueMonitor poisonQueue, IServiceProvider services)
        : IQueryHandler<GetQueueStatisticsQuery, ModuleQueueStatistics>
    {
        public async ValueTask<ModuleQueueStatistics> HandleAsync(GetQueueStatisticsQuery request, CancellationToken cancellationToken)
        {
            var workerInbox = services.GetKeyedService<IInboxMonitor>(PolochonQueueKeys.Worker);
            var workerPoisonQueue = services.GetKeyedService<IPoisonQueueMonitor>(PolochonQueueKeys.Worker);
            return new(
                request.Module,
                await outbox.GetStatisticsAsync(cancellationToken),
                await outbox.ErrorQueue.GetStatisticsAsync(cancellationToken),
                await inbox.GetStatisticsAsync(cancellationToken),
                await poisonQueue.GetStatisticsAsync(cancellationToken),
                workerInbox is null ? null : await workerInbox.GetStatisticsAsync(cancellationToken),
                workerPoisonQueue is null ? null : await workerPoisonQueue.GetStatisticsAsync(cancellationToken));
        }
    }

    internal sealed class PeekQueueMessagesHandler(IOutboxMonitor outbox, IInboxMonitor inbox, IPoisonQueueMonitor poisonQueue, IServiceProvider services)
        : IQueryHandler<PeekQueueMessagesQuery, MessagePage>
    {
        public ValueTask<MessagePage> HandleAsync(PeekQueueMessagesQuery request, CancellationToken cancellationToken)
        {
            IQueueMonitor monitor = request.Queue switch
            {
                ModuleQueue.Outbox => outbox,
                ModuleQueue.OutboxErrors => outbox.ErrorQueue,
                ModuleQueue.Inbox => inbox,
                ModuleQueue.WorkerInbox => QueueAdministrationHandlers.WorkerInbox(services),
                ModuleQueue.WorkerPoisonQueue => QueueAdministrationHandlers.WorkerPoisonQueue(services),
                _ => poisonQueue,
            };

            return monitor.PeekAsync(request.Cursor, request.PageSize, cancellationToken);
        }
    }

    internal sealed class AbandonQueueMessageHandler(IOutboxMonitor outbox, IInboxMonitor inbox, IServiceProvider services) : ICommandHandler<AbandonQueueMessageCommand>
    {
        public async ValueTask<CommandResult> HandleAsync(AbandonQueueMessageCommand command, CancellationToken cancellationToken = default)
        {
            var outcome = command.Queue switch
            {
                ModuleQueue.Outbox => await outbox.AbandonAsync(command.MessageId, command.Reason, cancellationToken),
                ModuleQueue.WorkerInbox => await QueueAdministrationHandlers.WorkerInbox(services).AbandonAsync(command.MessageId, command.Reason, cancellationToken) ? AbandonOutcome.Abandoned : AbandonOutcome.NotFound,
                _ => await inbox.AbandonAsync(command.MessageId, command.Reason, cancellationToken) ? AbandonOutcome.Abandoned : AbandonOutcome.NotFound,
            };

            return outcome switch
            {
                AbandonOutcome.Abandoned => CommandResult.Success(),
                AbandonOutcome.Leased => CommandResult.Failure(
                    QueueAdministrationCodes.MessageLeased,
                    [QueueAdministrationHandlers.Error(QueueAdministrationCodes.MessageLeased, $"Message '{command.MessageId}' is being relayed right now: try again once it is settled.", "MessageId")]),
                _ => QueueAdministrationHandlers.NotFound(command.MessageId),
            };
        }
    }

    internal sealed class DeleteErrorMessageHandler(IOutboxMonitor outbox, IPoisonQueueMonitor poisonQueue, IServiceProvider services) : ICommandHandler<DeleteErrorMessageCommand>
    {
        public async ValueTask<CommandResult> HandleAsync(DeleteErrorMessageCommand command, CancellationToken cancellationToken = default)
            => await QueueAdministrationHandlers.DeadLetterQueue(command.Queue, outbox, poisonQueue, services).DeleteAsync(command.MessageId, cancellationToken)
                ? CommandResult.Success()
                : QueueAdministrationHandlers.NotFound(command.MessageId);
    }

    internal sealed class RequeueErrorMessageHandler(IOutboxMonitor outbox, IPoisonQueueMonitor poisonQueue, IInboxWriter inbox, InboxSignal signal, IServiceProvider services)
        : ICommandHandler<RequeueErrorMessageCommand>
    {
        public async ValueTask<CommandResult> HandleAsync(RequeueErrorMessageCommand command, CancellationToken cancellationToken = default)
        {
            RequeueResult result;
            try
            {
                // An outbox error goes back to its outbox; a poison message to its inbox (a worker poison
                // message to the worker inbox), through the signaling writer as the event bus delivers, so
                // a message pump of this process handles it at once instead of on its next poll.
                result = command.Queue switch
                {
                    ModuleQueue.OutboxErrors => await outbox.ErrorQueue.RequeueAsync(command.MessageId, cancellationToken),
                    ModuleQueue.WorkerPoisonQueue => await QueueAdministrationHandlers.WorkerPoisonQueue(services).RequeueAsync(
                        command.MessageId,
                        new SignalingInboxWriter(
                            services.GetRequiredKeyedService<IInboxWriter>(PolochonQueueKeys.Worker),
                            services.GetRequiredKeyedService<InboxSignal>(PolochonQueueKeys.Worker)),
                        cancellationToken),
                    _ => await poisonQueue.RequeueAsync(command.MessageId, new SignalingInboxWriter(inbox, signal), cancellationToken),
                };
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

    internal sealed class PurgeErrorQueueHandler(IOutboxMonitor outbox, IPoisonQueueMonitor poisonQueue, IServiceProvider services) : ICommandHandler<PurgeErrorQueueCommand>
    {
        public async ValueTask<CommandResult> HandleAsync(PurgeErrorQueueCommand command, CancellationToken cancellationToken = default)
        {
            _ = await QueueAdministrationHandlers.DeadLetterQueue(command.Queue, outbox, poisonQueue, services).PurgeAsync(command.FailedBefore, cancellationToken);
            return CommandResult.Success();
        }
    }
}
