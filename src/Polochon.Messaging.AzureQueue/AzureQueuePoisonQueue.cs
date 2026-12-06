using System.Text.Json;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;
using Polochon.Messaging.AzureQueue.Proxy;

namespace Polochon.Messaging.AzureQueue
{
    /// <summary>
    /// Azure Storage Queue-backed <see cref="IPoisonQueue"/>: each invalid or abandoned message is
    /// written to <see cref="PersistentInboxOptions.PoisonQueueName"/> as an
    /// <see cref="ErrorMessageEnvelope"/> (content, reason, origin). Registered by
    /// <c>WithAzureQueueInbox</c>; a write that fails throws, so the message stays where it was.
    /// </summary>
    /// <remarks>
    /// Its monitor is limited by what Azure Storage Queues offer
    /// (<see cref="QueueMonitorCapabilities.None"/>): an approximate count, the first visible
    /// messages only, and deleting a message only while it is visible.
    /// </remarks>
    public sealed class AzureQueuePoisonQueue : IPoisonQueue, IPoisonQueueMonitor
    {
        private readonly IQueueClientProxyFactory queueClientProxy;
        private readonly PersistentInboxOptions options;
        private readonly string poisonQueueName;
        private readonly ILogger<AzureQueuePoisonQueue> logger;
        private readonly JsonSerializerOptions jsonOptions = AzureQueueMonitoring.CreateJsonOptions();

        /// <summary>
        /// Initializes a new instance of the <see cref="AzureQueuePoisonQueue"/> class.
        /// </summary>
        /// <param name="queueClientProxy">Creates the proxy used to talk to the poison queue.</param>
        /// <param name="options">The queue endpoint and the poison queue's name.</param>
        /// <param name="logger">Logger, resolved through the standard Microsoft.Extensions.Logging pipeline.</param>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"><see cref="PersistentInboxOptions.PoisonQueueName"/> is not set: only <c>WithAzureQueueInbox</c> names it after the module.</exception>
        public AzureQueuePoisonQueue(IQueueClientProxyFactory queueClientProxy, PersistentInboxOptions options, ILogger<AzureQueuePoisonQueue> logger)
        {
            ArgumentNullException.ThrowIfNull(queueClientProxy);
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(logger);

            this.queueClientProxy = queueClientProxy;
            this.options = options;
            poisonQueueName = options.PoisonQueueName
                ?? throw new ArgumentException("PoisonQueueName must be set to create an AzureQueuePoisonQueue directly: only WithAzureQueueInbox names it after the module.", nameof(options));
            this.logger = logger;
        }

        /// <inheritdoc/>
        public QueueMonitorCapabilities Capabilities => QueueMonitorCapabilities.None;

        private IQueueClientProxy Queue => queueClientProxy.GetProxy(options.QueueEndpoint, poisonQueueName);

        /// <inheritdoc/>
        /// <exception cref="Exception">The poison queue could not be written to.</exception>
        public async ValueTask PublishFailedMessageAsync(IQueuedMessage message, Exception exception, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(exception);

            var type = message.GetType();
            await SendAsync(
                new ErrorMessageEnvelope
                {
                    MessageType = JsonRoundTrip.TypeName(type),
                    Payload = JsonSerializer.Serialize(message, type, jsonOptions),
                    Error = exception.ToString(),
                    SourceMessageId = (message as INotification)?.Id.ToString(),
                },
                cancellationToken);
        }

        /// <inheritdoc/>
        /// <exception cref="Exception">The poison queue could not be written to.</exception>
        public async ValueTask PublishUnreadableMessageAsync(UnreadableMessage message, Exception exception, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(exception);

            await SendAsync(
                new ErrorMessageEnvelope
                {
                    MessageType = message.MessageType,
                    Payload = message.Content,
                    Error = exception.ToString(),
                    SourceQueue = message.Source,
                    SourceMessageId = message.MessageId,
                    DequeueCount = message.Attempt,
                },
                cancellationToken);
        }

        /// <inheritdoc/>
        /// <remarks>Approximate: Azure Storage Queues only give an approximate count.</remarks>
        public ValueTask<long> CountAsync(CancellationToken cancellationToken) => AzureQueueMonitoring.CountAsync(Queue, cancellationToken);

        /// <inheritdoc/>
        /// <remarks>Only the first visible messages (at most 32): Azure Storage Queues cannot page further.</remarks>
        public async ValueTask<MessagePage> PeekAsync(string? cursor, int pageSize, CancellationToken cancellationToken)
        {
            var peeked = await AzureQueueMonitoring.PeekAsync(Queue, cursor, pageSize, cancellationToken);
            var messages = peeked.Select(x =>
            {
                var envelope = TryRead(x.Body.ToString());
                return new MonitoredMessage(
                    x.MessageId,
                    envelope?.MessageType ?? "unknown",
                    envelope?.Payload ?? x.Body.ToString(),
                    (int)Math.Clamp(envelope?.DequeueCount ?? 1, 1, int.MaxValue),
                    x.InsertedOn ?? envelope?.FailedAt ?? DateTimeOffset.MinValue,
                    VisibleAt: null,
                    envelope?.Error,
                    Destinations: null);
            }).ToList();

            return new MessagePage(messages, NextCursor: null);
        }

        /// <inheritdoc/>
        /// <remarks>Only a message among the first visible ones can be deleted; otherwise this returns <c>false</c>.</remarks>
        public async ValueTask<bool> DeleteAsync(string messageId, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(messageId);

            var queue = Queue;
            if (await AzureQueueMonitoring.TryTakeAsync(queue, messageId, cancellationToken) is not { } message)
            {
                return false;
            }

            _ = await queue.DeleteMessageAsync(message.MessageId, message.PopReceipt, cancellationToken);
            return true;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Like <see cref="DeleteAsync"/>, only finds the message among the first
        /// <see cref="AzureQueueMonitoring.MaxMessages"/> visible ones, which it hides while
        /// requeueing it: a message it cannot requeue is made visible again at once. The event is
        /// rebuilt from the envelope's type name and payload; an unreadable message (e.g. a
        /// poison inbox message) has none and stays.
        /// </remarks>
        public async ValueTask<RequeueResult> RequeueAsync(string messageId, IInboxWriter inbox, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
            ArgumentNullException.ThrowIfNull(inbox);

            var queue = Queue;
            if (await AzureQueueMonitoring.TryTakeAsync(queue, messageId, cancellationToken) is not { } taken)
            {
                return RequeueResult.NotFound;
            }

            var requeued = false;
            try
            {
                var envelope = TryRead(taken.Body.ToString());
                if (envelope is null || Rebuild(envelope) is not { } message)
                {
                    return new RequeueResult(RequeueOutcome.Unreadable, $"Message '{messageId}' cannot be read back as a queued message of type '{envelope?.MessageType ?? "unknown"}' by this process.");
                }

                var validation = inbox.Validate(message);
                if (!validation.IsValid)
                {
                    return new RequeueResult(RequeueOutcome.RejectedByInbox, validation.Reason);
                }

                await inbox.PublishMessageAsync(message, cancellationToken);
                requeued = true;
            }
            finally
            {
                if (!requeued)
                {
                    await AzureQueueMonitoring.ReleaseAsync(queue, taken.MessageId, taken.PopReceipt);
                }
            }

            _ = await queue.DeleteMessageAsync(taken.MessageId, taken.PopReceipt, cancellationToken);
            logger.LogInformation("Message {MessageId} requeued from poison queue {PoisonQueueName}", messageId, poisonQueueName);

            return RequeueResult.Requeued;
        }

        private IQueuedMessage? Rebuild(ErrorMessageEnvelope envelope)
        {
            var type = Type.GetType(envelope.MessageType, throwOnError: false);
            if (type is null || type.IsAbstract || !typeof(IQueuedMessage).IsAssignableFrom(type) || string.IsNullOrEmpty(envelope.Payload))
            {
                return null;
            }

            try
            {
                return JsonSerializer.Deserialize(envelope.Payload, type, jsonOptions) as IQueuedMessage;
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
            {
                return null;
            }
        }

        private async Task SendAsync(ErrorMessageEnvelope envelope, CancellationToken cancellationToken)
        {
            var text = JsonSerializer.Serialize(envelope, jsonOptions);
            try
            {
                _ = await Queue.SendMessageAsync(text, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Poison queue {PoisonQueueName} failed for message type {MessageType}: the message stays where it is", poisonQueueName, envelope.MessageType);
                throw;
            }

            logger.LogError("Message {MessageType} moved to poison queue {PoisonQueueName}: {Error}", envelope.MessageType, poisonQueueName, envelope.Error);
        }

        private ErrorMessageEnvelope? TryRead(string body)
        {
            try
            {
                return JsonSerializer.Deserialize<ErrorMessageEnvelope>(body, jsonOptions);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
