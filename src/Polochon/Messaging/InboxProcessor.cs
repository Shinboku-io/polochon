using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;
using Polochon.Modules;

namespace Polochon.Messaging
{
    /// <summary>
    /// A module's message pump: reads the module's inbox until the process stops, and republishes every
    /// integration event through the module's own notification pipeline - which is where a registered
    /// <see cref="IntegrationEventToCommandHandler{TEvent, TCommand}"/>, or any other
    /// <see cref="INotificationHandler{TNotification}"/>, reacts to it. For a module run as a Worker with
    /// continuous processing, it reads the worker inbox instead, and runs every worker message through the
    /// module's message pipeline (behaviors, validators) to its <see cref="IWorkerMessageHandler{TMessage}"/>,
    /// as a command.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Registered by <c>AddPolochon</c> for every module run as a Host (unless <c>WithoutInboxProcessing</c>
    /// turns it off) and every Worker with <c>WithContinuousProcessing</c>, one instance per module. It reads
    /// the inbox once when it starts, then each time this process delivers a message to it, and, for a durable
    /// inbox, on <see cref="InboxProcessingOptions.Clock"/>, since other processes deliver to it too. An
    /// in-memory inbox is also read once idle for <see cref="InboxProcessingOptions.IdleSweep"/>, for the
    /// messages given back for a retry.
    /// </para>
    /// <para>
    /// A pass handles each message as a drain does: see <see cref="ModuleBase.ProcessInboxAsync"/>.
    /// </para>
    /// </remarks>
    public sealed class InboxProcessor : BackgroundService
    {
        /// <summary>How often a durable inbox is read by default (see <see cref="InboxProcessingOptions.Clock"/>).</summary>
        public static readonly TimeSpan DefaultClock = TimeSpan.FromSeconds(1);

        private readonly ModuleBase module;
        private readonly InboxProcessingOptions options;
        private readonly ILogger<InboxProcessor> logger;
        private readonly bool worker;

        /// <summary>
        /// Initializes a new instance of the <see cref="InboxProcessor"/> class, reading a durable inbox on
        /// <paramref name="clock"/>.
        /// </summary>
        /// <param name="module">The module whose own inbox this instance reads. Not <see cref="Abstractions.Modules.IModularModule"/> - it needs the concrete <see cref="ModuleBase"/> to reach the module's own internal container, where <see cref="IInboxReader"/> and <see cref="INotificationPublisher"/> live.</param>
        /// <param name="clock">How often to read a durable inbox (see <see cref="InboxProcessingOptions.Clock"/>).</param>
        /// <param name="logger">Logger, resolved through the standard Microsoft.Extensions.Logging pipeline.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="clock"/> is not positive.</exception>
        public InboxProcessor(ModuleBase module, TimeSpan clock, ILogger<InboxProcessor> logger)
            : this(module, new InboxProcessingOptions { Clock = clock }, logger)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="InboxProcessor"/> class.
        /// </summary>
        /// <param name="module">The module whose own inbox this instance reads - see the other constructor.</param>
        /// <param name="options">When to read the module's inbox.</param>
        /// <param name="logger">Logger, resolved through the standard Microsoft.Extensions.Logging pipeline.</param>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid - see <see cref="InboxProcessingOptions"/>.</exception>
        public InboxProcessor(ModuleBase module, InboxProcessingOptions options, ILogger<InboxProcessor> logger)
            : this(module, options, logger, worker: false)
        {
        }

        /// <summary>Initializes a processor of the module's inbox, or of its worker inbox when <paramref name="worker"/> is <c>true</c>.</summary>
        internal InboxProcessor(ModuleBase module, InboxProcessingOptions options, ILogger<InboxProcessor> logger, bool worker)
        {
            ArgumentNullException.ThrowIfNull(options);
            options.Validate();

            this.module = module;
            this.options = options;
            this.logger = logger;
            this.worker = worker;
        }

        private string QueueName => worker ? "worker inbox" : "inbox";

        /// <inheritdoc/>
        public override Task StartAsync(CancellationToken cancellationToken)
        {
            logger.LogInformation("Message pump starting for the {Queue} of module {Module}", QueueName, module.Name);
            return base.StartAsync(cancellationToken);
        }

        /// <inheritdoc/>
        public override Task StopAsync(CancellationToken cancellationToken)
        {
            logger.LogInformation("Message pump stopping for the {Queue} of module {Module}", QueueName, module.Name);
            return base.StopAsync(cancellationToken);
        }

        /// <inheritdoc/>
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                var signal = worker
                    ? module.ServiceProvider.GetRequiredKeyedService<InboxSignal>(PolochonQueueKeys.Worker)
                    : module.GetRequiredService<InboxSignal>();
                var inbox = worker
                    ? module.ServiceProvider.GetRequiredKeyedService<IInbox>(PolochonQueueKeys.Worker)
                    : module.GetRequiredService<IInbox>();

                // Other processes deliver to a durable inbox: poll it. Only this process delivers to an
                // in-memory one: a delivery wakes the pump, and the sweep picks up retried messages.
                var idle = inbox is MemoryInbox ? options.IdleSweep : options.Clock;

                // Once up front: nothing will signal what a previous run left in a durable inbox.
                var result = await DrainAsync(stoppingToken);

                while (!stoppingToken.IsCancellationRequested)
                {
                    await WaitForDeliveryAsync(signal, RetryAfter(result) ?? idle, stoppingToken);
                    result = await DrainAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected when stopping.
            }
        }

        private Task<InboxDrainResult> DrainAsync(CancellationToken stoppingToken)
            => worker
                ? InboxDrainer.DrainWorkerAsync(module, logger, options.MaxConsecutiveFailures, stoppingToken)
                : InboxDrainer.DrainAsync(module, logger, options.MaxConsecutiveFailures, stoppingToken);

        /// <summary>
        /// The delay before reading the inbox again when <paramref name="result"/> stopped on a
        /// failure, or <c>null</c> when the pass read the inbox to the end.
        /// </summary>
        private TimeSpan? RetryAfter(InboxDrainResult result)
        {
            if (result.Error is null)
            {
                return null;
            }

            logger.LogWarning("The {Queue} pass of module {Module} stopped on a failure: reading it again in {RetryDelay}", QueueName, module.Name, options.RetryDelay);
            return options.RetryDelay;
        }

        /// <summary>Waits for the next delivery into the inbox, or until <paramref name="timeout"/> has passed without one.</summary>
        private async Task WaitForDeliveryAsync(InboxSignal signal, TimeSpan timeout, CancellationToken stoppingToken)
        {
            using var idleSource = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            idleSource.CancelAfter(timeout);
            try
            {
                await signal.WaitAsync(idleSource.Token);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogDebug("No delivery into the {Queue} of module {Module} for {Wait}, reading it anyway", QueueName, module.Name, timeout);
            }
        }
    }
}
