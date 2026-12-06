using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Security;
using Polochon.Modules;
using Polochon.Security;

namespace Polochon.Messaging
{
    /// <summary>
    /// Reads a module's inbox until it is empty and republishes every integration event through the
    /// module's own notification pipeline. Shared by the <see cref="InboxProcessor"/> background
    /// loop and the on-demand <see cref="ModuleBase.ProcessInboxAsync"/>, so both handle a message
    /// exactly the same way.
    /// </summary>
    /// <remarks>
    /// A message leaves the inbox only once its outcome is written:
    /// <list type="bullet">
    ///   <item>handled: completed (removed);</item>
    ///   <item>invalid (see <see cref="PoisonMessageException.IsPoison"/>), or not an integration event (no handler for its kind of <see cref="IQueuedMessage"/>): moved to the poison queue, then removed - if the poison queue fails, it stays and the drain stops;</item>
    ///   <item>any other failure: the message is valid, so the failure is the process's. It is given back (<see cref="InboxMessage.RetryLaterAsync"/>: left in the inbox, readable again after the inbox's retry delay), and the drain goes on with the next message so one failing message does not hold the others back - unless <c>maxConsecutiveFailures</c> messages in a row failed, which points to a shared dependency being down: the drain then stops.</item>
    /// </list>
    /// The result reports the first failure in <see cref="InboxDrainResult.Error"/>, so the caller
    /// backs off before the next drain.
    /// </remarks>
    internal static class InboxDrainer
    {
        public static Task<InboxDrainResult> DrainAsync(ModuleBase module, ILogger logger, CancellationToken cancellationToken)
            => DrainAsync(module, logger, InboxProcessingOptions.DefaultMaxConsecutiveFailures, cancellationToken);

        public static async Task<InboxDrainResult> DrainAsync(ModuleBase module, ILogger logger, int maxConsecutiveFailures, CancellationToken cancellationToken)
        {
            var messages = module.GetRequiredService<IInboxReader>().ReceiveMessagesAsync(cancellationToken);

            // Events are processed in the drain's own context, not on behalf of the user whose
            // command raised them: that command was already authorized when it mutated state.
            var systemPrincipal = SystemIdentity.CreatePrincipal($"{module.Name} inbox processor");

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
                    logger.LogDebug("Processing inbox message {MessageType} ({MessageId}) for module {Module}", message.GetType(), (message as INotification)?.Id, module.Name);

                    var failure = await HandleAsync(module, systemPrincipal, received);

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
                        logger.LogWarning(failure, "Inbox message {MessageType} ({MessageId}) of module {Module} is invalid: moving it to the poison queue", message.GetType(), (message as INotification)?.Id, module.Name);
                        await received.DeadLetterAsync(failure, CancellationToken.None);
                        deadLettered++;
                        continue;
                    }

                    logger.LogError(
                        failure,
                        "Handling inbox message {MessageType} ({MessageId}) failed on attempt {Attempt} for module {Module}: it stays in the inbox to be retried",
                        message.GetType(),
                        (message as INotification)?.Id,
                        received.Attempt,
                        module.Name);

                    await RetryLaterAsync(received, failure, module, logger);
                    firstFailure ??= failure;

                    if (++consecutiveFailures >= maxConsecutiveFailures)
                    {
                        logger.LogWarning("{Count} inbox messages in a row failed for module {Module}: the drain stops, as something they depend on may be down", consecutiveFailures, module.Name);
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
                logger.LogError(ex, "Reading or settling the inbox of module {Module} failed: the message concerned stays in the inbox, and the drain stops", module.Name);
                return new InboxDrainResult(processed, failed) { DeadLettered = deadLettered, Error = firstFailure ?? ex };
            }

            return new InboxDrainResult(processed, failed) { DeadLettered = deadLettered, Error = firstFailure };
        }

        /// <summary>
        /// Handles one message in a DI scope of its own, returning what it threw, if anything. A
        /// message that is not an integration event has no handler here: it is reported as poison,
        /// so it is moved to the poison queue rather than retried forever or dropped.
        /// </summary>
        private static async Task<Exception?> HandleAsync(ModuleBase module, ClaimsPrincipal systemPrincipal, InboxMessage received)
        {
            if (received.Message is not IIntegrationEvent integrationEvent)
            {
                return new PoisonMessageException(
                    $"No handler for queued messages of kind '{received.Message.GetType().FullName}': the inbox processor only handles integration events ({nameof(IIntegrationEvent)}).");
            }

            // A fresh DI scope per message: handlers (and whatever they depend on transitively,
            // e.g. a unit of work) are meant to live for one unit of work, not for the whole drain.
            using var scope = module.ServiceProvider.CreateScope();
            using var identity = AmbientUserContext.Use(systemPrincipal);
            var publisher = scope.ServiceProvider.GetRequiredService<INotificationPublisher>();

            try
            {
                // Not the caller's token: let an in-flight message finish even while shutting down.
                await publisher.PublishAsync(integrationEvent, CancellationToken.None);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        private static async Task RetryLaterAsync(InboxMessage received, Exception failure, ModuleBase module, ILogger logger)
        {
            try
            {
                await received.RetryLaterAsync(failure, CancellationToken.None);
            }
            catch (Exception ex)
            {
                // A durable inbox makes the message readable again on its own; only log.
                logger.LogWarning(ex, "Could not give inbox message {MessageId} of module {Module} back", (received.Message as INotification)?.Id, module.Name);
            }
        }
    }
}
