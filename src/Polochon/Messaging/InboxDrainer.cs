using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Security;
using Polochon.Mediation;
using Polochon.Modules;
using Polochon.Security;

namespace Polochon.Messaging
{
    /// <summary>
    /// Reads a module's inbox until it is empty and republishes every integration event through the
    /// module's own notification pipeline - or reads its worker inbox and runs every worker message through
    /// the module's message pipeline, as a command. Shared by the <see cref="InboxProcessor"/> background loop and the drains
    /// (<see cref="ModuleBase.ProcessInboxAsync"/>, <c>DrainWorkersAsync</c>), so all handle a message
    /// exactly the same way.
    /// </summary>
    /// <remarks>
    /// A message leaves the inbox only once its outcome is written:
    /// <list type="bullet">
    ///   <item>handled: completed (removed);</item>
    ///   <item>invalid (see <see cref="PoisonMessageException.IsPoison"/>), or of a kind this inbox does not handle (anything but an integration event in an inbox, anything but a worker message of a handled type in a worker inbox): moved to the poison queue, then removed - if the poison queue fails, it stays and the drain stops;</item>
    ///   <item>any other failure: the message is valid, so the failure is the process's. It is given back (<see cref="InboxMessage.RetryLaterAsync"/>: left in the inbox, readable again after the inbox's retry delay), and the drain goes on with the next message so one failing message does not hold the others back - unless <c>maxConsecutiveFailures</c> messages in a row failed, which points to a shared dependency being down: the drain then stops.</item>
    /// </list>
    /// The result reports the first failure in <see cref="InboxDrainResult.Error"/>, so the caller
    /// backs off before the next drain.
    /// </remarks>
    internal static class InboxDrainer
    {
        public static Task<InboxDrainResult> DrainAsync(ModuleBase module, ILogger logger, CancellationToken cancellationToken)
            => DrainAsync(module, logger, InboxProcessingOptions.DefaultMaxConsecutiveFailures, cancellationToken);

        public static Task<InboxDrainResult> DrainAsync(ModuleBase module, ILogger logger, int maxConsecutiveFailures, CancellationToken cancellationToken)
            => DrainAsync(
                module,
                module.GetRequiredService<IInboxReader>(),
                "inbox",
                $"{module.Name} inbox processor",
                HandleEventAsync,
                logger,
                maxConsecutiveFailures,
                cancellationToken);

        public static Task<InboxDrainResult> DrainWorkerAsync(ModuleBase module, ILogger logger, int maxConsecutiveFailures, CancellationToken cancellationToken)
            => DrainAsync(
                module,
                module.ServiceProvider.GetRequiredKeyedService<IInboxReader>(PolochonQueueKeys.Worker),
                "worker inbox",
                $"{module.Name} worker",
                HandleWorkerMessageAsync,
                logger,
                maxConsecutiveFailures,
                cancellationToken);

        private static async Task<InboxDrainResult> DrainAsync(
            ModuleBase module,
            IInboxReader reader,
            string queue,
            string identity,
            Func<IServiceProvider, IQueuedMessage, Task<Exception?>> handle,
            ILogger logger,
            int maxConsecutiveFailures,
            CancellationToken cancellationToken)
        {
            var messages = reader.ReceiveMessagesAsync(cancellationToken);

            // Messages are processed in the drain's own context, not on behalf of the user whose
            // command raised them: that command was already authorized when it mutated state.
            var systemPrincipal = SystemIdentity.CreatePrincipal(identity);

            var processed = 0;
            var failed = 0;
            var deadLettered = 0;
            var consecutiveFailures = 0;
            Exception? firstFailure = null;

            try
            {
                await foreach (var received in messages)
                {
                    processed++;
                    var message = received.Message;
                    logger.LogDebug("Processing {Queue} message {MessageType} ({MessageId}) for module {Module}", queue, message.GetType(), received.Id, module.Name);

                    var failure = await HandleAsync(module, systemPrincipal, received, handle);

                    // Settling is not cancelled by the caller's token: the outcome is known, write it.
                    if (failure is null)
                    {
                        consecutiveFailures = 0;
                        await received.CompleteAsync(CancellationToken.None);
                        continue;
                    }

                    failed++;

                    if (PoisonMessageException.IsPoison(failure))
                    {
                        // The process works; the message is wrong.
                        consecutiveFailures = 0;
                        logger.LogWarning(failure, "The {Queue} message {MessageType} ({MessageId}) of module {Module} is invalid: moving it to the poison queue", queue, message.GetType(), received.Id, module.Name);
                        await received.DeadLetterAsync(failure, CancellationToken.None);
                        deadLettered++;
                        continue;
                    }

                    logger.LogError(
                        failure,
                        "Handling the {Queue} message {MessageType} ({MessageId}) failed on attempt {Attempt} for module {Module}: it stays in the {Queue} to be retried",
                        queue,
                        message.GetType(),
                        received.Id,
                        received.Attempt,
                        module.Name,
                        queue);

                    await RetryLaterAsync(received, failure, module, queue, logger);
                    firstFailure ??= failure;

                    if (++consecutiveFailures >= maxConsecutiveFailures)
                    {
                        logger.LogWarning("{Count} {Queue} messages in a row failed for module {Module}: the drain stops, as something they depend on may be down", consecutiveFailures, queue, module.Name);
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // The inbox or the poison queue failed: whatever message was concerned stays in the inbox.
                logger.LogError(ex, "Reading or settling the {Queue} of module {Module} failed: the message concerned stays there, and the drain stops", queue, module.Name);
                return new InboxDrainResult(processed, failed) { DeadLettered = deadLettered, Error = firstFailure ?? ex };
            }

            return new InboxDrainResult(processed, failed) { DeadLettered = deadLettered, Error = firstFailure };
        }

        /// <summary>Handles one message in a DI scope of its own, as the system identity, returning what it threw, if anything.</summary>
        private static async Task<Exception?> HandleAsync(ModuleBase module, ClaimsPrincipal systemPrincipal, InboxMessage received, Func<IServiceProvider, IQueuedMessage, Task<Exception?>> handle)
        {
            // A fresh DI scope per message: handlers (and whatever they depend on transitively,
            // e.g. a unit of work) are meant to live for one unit of work, not for the whole drain.
            using var scope = module.ServiceProvider.CreateScope();
            using var identity = AmbientUserContext.Use(systemPrincipal);

            try
            {
                return await handle(scope.ServiceProvider, received.Message);
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        /// <summary>
        /// Publishes an integration event to the module's notification handlers. A message of another kind
        /// (e.g. a worker message, which belongs in the worker inbox) has no handler here: it is reported as
        /// poison, so it is moved to the poison queue rather than retried forever or dropped.
        /// </summary>
        private static async Task<Exception?> HandleEventAsync(IServiceProvider services, IQueuedMessage message)
        {
            if (message is not IIntegrationEvent integrationEvent)
            {
                return new PoisonMessageException(
                    $"No handler for queued messages of kind '{message.GetType().FullName}' in an inbox: an inbox only holds integration events ({nameof(IIntegrationEvent)}); worker messages go to the worker inbox.");
            }

            // Not the caller's token: let an in-flight message finish even while shutting down.
            await services.GetRequiredService<INotificationPublisher>().PublishAsync(integrationEvent, CancellationToken.None);
            return null;
        }

        /// <summary>
        /// Runs a worker message through the module's message pipeline, as a command: its pipeline behaviors and
        /// validators, then its one handler. A failed result is reported as a <see cref="WorkerMessageHandlingException"/>,
        /// poison when it is a validation failure. A message of another kind (e.g. an integration event, which
        /// belongs in the inbox), or one no handler handles here, is reported as poison.
        /// </summary>
        private static async Task<Exception?> HandleWorkerMessageAsync(IServiceProvider services, IQueuedMessage message)
        {
            if (message is not IWorkerMessage workerMessage)
            {
                return new PoisonMessageException(
                    $"No handler for queued messages of kind '{message.GetType().FullName}' in a worker inbox: a worker inbox only holds worker messages ({nameof(IWorkerMessage)}); integration events go to the inbox.");
            }

            // Not the caller's token: let an in-flight message finish even while shutting down.
            var result = await services.GetRequiredService<PolochonDispatcher>().SendWorkerMessageAsync(workerMessage, CancellationToken.None);
            return result switch
            {
                null => new PoisonMessageException($"No worker message handler (IWorkerMessageHandler<{message.GetType().Name}>) is registered for '{message.GetType().FullName}' in this Worker."),
                { IsSuccess: true } => null,
                _ => new WorkerMessageHandlingException(workerMessage, result),
            };
        }

        private static async Task RetryLaterAsync(InboxMessage received, Exception failure, ModuleBase module, string queue, ILogger logger)
        {
            try
            {
                await received.RetryLaterAsync(failure, CancellationToken.None);
            }
            catch (Exception ex)
            {
                // A durable inbox makes the message readable again on its own; only log.
                logger.LogWarning(ex, "Could not give the {Queue} message {MessageId} of module {Module} back", queue, received.Id, module.Name);
            }
        }
    }
}
