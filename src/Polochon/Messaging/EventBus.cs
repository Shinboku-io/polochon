using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Modules;

namespace Polochon.Messaging
{
    /// <summary>
    /// Cross-module relay: on a fixed clock, reads each module's outbox and delivers every message
    /// to the inbox of every other module concerned, then settles it in the outbox.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For each module, two checks: (1) does it have a handler for the event's type
    /// (<c>CanHandleIntegrationEvent</c>)? If not, it is not a destination. (2) Can its inbox store
    /// the event (<see cref="IInboxWriter.Validate"/>)? If not - or if writing to it fails - the
    /// other destinations still get it, and the message is given back to the outbox for that
    /// module only (<see cref="IOutboxReader.RetryLaterAsync"/>, after
    /// <see cref="EventBusOptions.InvalidForInboxRetryDelay"/> or
    /// <see cref="EventBusOptions.DeliveryFailureRetryDelay"/>). Once every destination has it, the
    /// message is completed. A message is never dropped by the bus.
    /// </para>
    /// <para>
    /// Nor is a destination: a retried message still owed to a module this process does not
    /// register, or that does not handle the event here, is given back for that module (after
    /// <see cref="EventBusOptions.UnreachableDestinationRetryDelay"/>, with an error logged), never
    /// completed. With a durable outbox relayed by several processes, every process running the
    /// event bus must register every module - at least as a facade - and is deployed first.
    /// </para>
    /// <para>
    /// Only as durable as the outboxes and inboxes it relays between. With durable ones, a message
    /// is delivered at least once: integration events are immutable records, and their handlers
    /// must be idempotent.
    /// </para>
    /// <para>
    /// Only integration events are relayed. An outbox message of another kind of
    /// <see cref="IQueuedMessage"/> has no route here: it is moved to the outbox's error queue
    /// (<see cref="IOutboxReader.DeadLetterAsync"/>), from which an operator can requeue it.
    /// </para>
    /// </remarks>
    public class EventBus : BackgroundService
    {
        private const int BusClockInSeconds = 1;

        private readonly IEnumerable<IModularModule> modules;

        private readonly EventBusOptions options;

        private readonly ILogger<EventBus> logger;

        private readonly SemaphoreSlim processingLock = new(1, 1);

        /// <summary>
        /// Initializes a new instance of the <see cref="EventBus"/> class.
        /// </summary>
        /// <param name="modules">Every registered module, used both as message sources and destinations.</param>
        /// <param name="logger">Logger, resolved through the standard Microsoft.Extensions.Logging pipeline (see <c>AddPolochonLogging</c>/<c>WithSerilog</c>).</param>
        public EventBus(IEnumerable<IModularModule> modules, ILogger<EventBus> logger)
            : this(modules, new EventBusOptions(), logger)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="EventBus"/> class.
        /// </summary>
        /// <param name="modules">Every registered module, used both as message sources and destinations.</param>
        /// <param name="options">The retry delays.</param>
        /// <param name="logger">Logger, resolved through the standard Microsoft.Extensions.Logging pipeline.</param>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid.</exception>
        public EventBus(IEnumerable<IModularModule> modules, EventBusOptions options, ILogger<EventBus> logger)
        {
            ArgumentNullException.ThrowIfNull(options);
            options.Validate();

            this.modules = modules;
            this.options = options;
            this.logger = logger;
        }

        /// <inheritdoc/>
        public override Task StartAsync(CancellationToken cancellationToken)
        {
            logger.LogInformation("Event bus start");
            return base.StartAsync(cancellationToken);
        }

        /// <inheritdoc/>
        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            logger.LogInformation("Event bus stopping - waiting for current iteration to complete");

            // Wait to acquire the lock, which ensures the current iteration is complete
            await processingLock.WaitAsync(cancellationToken);
            _ = processingLock.Release();

            logger.LogInformation("Event bus stop");
            await base.StopAsync(cancellationToken);
        }

        /// <summary>
        /// Relays, right now, every integration event currently waiting in a module's outbox to the
        /// inbox of every other module with a handler for it - the same pass the bus runs on its
        /// own clock. Waits for a pass already in progress to finish first.
        /// </summary>
        /// <remarks>
        /// For a process about to exit, e.g. after <c>ModuleBase.ProcessInboxAsync</c> in a job:
        /// outboxes are in memory, so whatever the handled messages published and the clock has not
        /// relayed yet would otherwise be lost with the process. Delivery errors are logged, not
        /// thrown, as on the clock.
        /// </remarks>
        /// <param name="cancellationToken">Cancels waiting for a pass in progress, and stops reading outboxes; a message being delivered is still delivered.</param>
        /// <returns>A task that completes once the pass is done.</returns>
        public async Task RelayPendingMessagesAsync(CancellationToken cancellationToken = default)
        {
            await processingLock.WaitAsync(cancellationToken);
            try
            {
                logger.LogDebug("Looking for new messages at {Time}", DateTime.UtcNow);

                // Don't pass the cancellation token to the message processing to allow graceful completion of in-flight messages
                var token = CancellationToken.None;

                foreach (var module in modules)
                {
                    try
                    {
                        await foreach (var pending in module.Outbox.ReadPendingMessagesAsync(cancellationToken))
                        {
                            await RelayAsync(module, pending, token);
                        }
                    }
                    catch (Exception ex)
                    {
                        // Messages left unsettled are the outbox's to retry (a durable one does).
                        logger.LogError(ex, "Error reading outbox for module {Type}", module.GetType());
                    }
                }
            }
            finally
            {
                _ = processingLock.Release();
            }
        }

        /// <summary>
        /// Delivers one outbox message to its destinations - every other module with a handler for
        /// it, or only those still to deliver to when it was retried - then settles it: completed
        /// when every destination has it, given back for the others otherwise.
        /// </summary>
        private async Task RelayAsync(IModularModule module, OutboxMessage pending, CancellationToken token)
        {
            logger.LogDebug("Found message {MessageType} ({MessageId}) in module {Type}", pending.Message.GetType(), pending.MessageId, module.GetType());

            if (pending.Message is not IIntegrationEvent item)
            {
                await DeadLetterUnroutableAsync(module, pending, token);
                return;
            }

            var (destinations, unreachable) = Destinations(module, pending, item);
            var remaining = new List<string>(unreachable);
            TimeSpan? delay = null;

            if (unreachable.Count > 0)
            {
                // Never dropped: with a durable outbox relayed by several hosts, "not registered
                // here" is not "gone". Every host running the event bus must know every module.
                logger.LogError(
                    "Message {MessageType} ({MessageId}) of module {Module} is still to be delivered to {Destinations}, which this process does not register or which do not handle it here: every process running the event bus must register every module (at least as a facade). Retried for them in {RetryDelay}",
                    item.GetType(),
                    pending.MessageId,
                    module.Name,
                    unreachable,
                    options.UnreachableDestinationRetryDelay);
                delay = options.UnreachableDestinationRetryDelay;
            }

            foreach (var destination in destinations)
            {
                // Check 2: can this module's inbox store the event? If not, it stays in the outbox
                // for this module, e.g. until it runs a version that reads the event's type.
                var validation = destination.Inbox.Validate(item);
                if (!validation.IsValid)
                {
                    logger.LogWarning(
                        "Message {MessageType} ({MessageId}) cannot be stored by the inbox of module {Module}: {Reason} (paths: {Paths}). Retried for that module in {RetryDelay}",
                        item.GetType(),
                        pending.MessageId,
                        destination.Name,
                        validation.Reason,
                        validation.Paths,
                        options.InvalidForInboxRetryDelay);
                    remaining.Add(destination.Name);
                    delay = Shortest(delay, options.InvalidForInboxRetryDelay);
                    continue;
                }

                try
                {
                    await destination.Inbox.PublishMessageAsync(item, token);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Error sending message {MessageId} to module {Module}: retried for that module in {RetryDelay}", pending.MessageId, destination.Name, options.DeliveryFailureRetryDelay);
                    remaining.Add(destination.Name);
                    delay = Shortest(delay, options.DeliveryFailureRetryDelay);
                }
            }

            try
            {
                if (remaining.Count == 0)
                {
                    await module.Outbox.CompleteAsync(pending, token);
                }
                else if (options.MaxDeliveryAttempts is { } maxAttempts && pending.Attempt >= maxAttempts)
                {
                    // Not dropped: visible in the outbox's error queue, and requeueable for these modules only.
                    logger.LogError(
                        "Message {MessageType} ({MessageId}) of module {Module} was not delivered to {Destinations} after {Attempts} attempts: moved to the outbox error queue",
                        item.GetType(),
                        pending.MessageId,
                        module.Name,
                        remaining,
                        pending.Attempt);
                    await module.Outbox.DeadLetterAsync(
                        pending,
                        remaining,
                        new InvalidOperationException($"Not delivered to {string.Join(", ", remaining)} after {pending.Attempt} attempts (EventBusOptions.MaxDeliveryAttempts)."),
                        token);
                }
                else
                {
                    await module.Outbox.RetryLaterAsync(pending, delay!.Value, remaining, token);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error settling message {MessageId} in the outbox of module {Type}", pending.MessageId, module.GetType());
            }
        }

        /// <summary>
        /// Moves an outbox message that is not an integration event to the outbox's error queue:
        /// the bus has no route for its kind, and never drops a message. If the error queue fails,
        /// the message stays in the outbox, to be read again.
        /// </summary>
        private async Task DeadLetterUnroutableAsync(IModularModule module, OutboxMessage pending, CancellationToken token)
        {
            var type = pending.Message.GetType();
            logger.LogError(
                "Message {MessageType} ({MessageId}) of module {Module} is not an integration event, and the event bus has no route for its kind: moved to the outbox error queue",
                type,
                pending.MessageId,
                module.Name);

            try
            {
                await module.Outbox.DeadLetterAsync(
                    pending,
                    pending.Destinations ?? [],
                    new InvalidOperationException($"No route for queued messages of kind '{type.FullName}': the event bus only relays integration events ({nameof(IIntegrationEvent)})."),
                    token);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error moving message {MessageId} to the outbox error queue of module {Type}", pending.MessageId, module.GetType());
            }
        }

        /// <summary>
        /// The modules to deliver <paramref name="pending"/> to. Check 1: only modules with a handler
        /// for the event's type - mirroring how a command or query is routed to the module owning
        /// it, except an event may have several. A retried message only goes to the modules still
        /// to deliver to; those of them this process cannot deliver to (not registered, or not
        /// handling the event here) are returned as unreachable, to be kept, never dropped.
        /// </summary>
        private (IReadOnlyList<IModularModule> Destinations, IReadOnlyList<string> Unreachable) Destinations(IModularModule source, OutboxMessage pending, IIntegrationEvent integrationEvent)
        {
            if (pending.Destinations is not { } names)
            {
                return ([.. modules.Where(x => x != source && x.CanHandleIntegrationEvent(integrationEvent))], []);
            }

            var destinations = new List<IModularModule>();
            var unreachable = new List<string>();
            foreach (var name in names)
            {
                var destination = modules.FirstOrDefault(x => x != source && string.Equals(x.Name, name, StringComparison.Ordinal));
                if (destination is not null && destination.CanHandleIntegrationEvent(integrationEvent))
                {
                    destinations.Add(destination);
                }
                else
                {
                    unreachable.Add(name);
                }
            }

            return (destinations, unreachable);
        }

        private static TimeSpan Shortest(TimeSpan? current, TimeSpan candidate)
            => current is { } value && value < candidate ? value : candidate;

        /// <inheritdoc/>
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var timer = new PeriodicTimer(TimeSpan.FromSeconds(BusClockInSeconds));

            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                    if (stoppingToken.IsCancellationRequested)
                    {
                        logger.LogInformation("Event bus processing cancel requesting ; breaking loop");
                        break;
                    }

                    await RelayPendingMessagesAsync(stoppingToken);
                }
            }
            catch (TaskCanceledException)
            {
                logger.LogInformation("Internal task cancelled");
            }
            catch (OperationCanceledException)
            {
                // Expected when stopping
                logger.LogInformation("Event bus iteration cancelled");
            }
        }
    }
}
