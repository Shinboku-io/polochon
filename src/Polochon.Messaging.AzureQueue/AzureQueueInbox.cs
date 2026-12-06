using System.Runtime.CompilerServices;
using System.Text.Json;
using Azure.Storage.Queues.Models;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Messaging.AzureQueue.Proxy;

namespace Polochon.Messaging.AzureQueue
{
    /// <summary>
    /// Azure Storage Queue-backed <see cref="IInbox"/>. A message leaves the queue only once its
    /// outcome is written: deleted once handled, or written to the module's <see cref="IPoisonQueue"/>
    /// and then deleted when it is invalid. A valid message whose handling fails is never deleted
    /// nor dead-lettered: it is hidden for <see cref="PersistentInboxOptions.RetryDelay"/> and
    /// received again.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Messages are received one at a time, each invisible to other readers for
    /// <see cref="PersistentInboxOptions.VisibilityTimeout"/>, renewed every half of it until the
    /// message is settled - so a long handling does not let another reader receive it too.
    /// </para>
    /// <para>
    /// A message whose type this process does not know (e.g. sent by a newer version of another
    /// module during a rolling deployment) is left in the queue, with a warning, until a process
    /// that knows the type receives it. Only a message that cannot be read (invalid envelope or
    /// JSON, a type that is not an integration event) is dead-lettered as unreadable.
    /// </para>
    /// <para>
    /// Its monitor is limited by what Azure Storage Queues offer (<see cref="QueueMonitorCapabilities.None"/>):
    /// an approximate count, the first visible messages only, and abandoning a message only while
    /// it is visible.
    /// </para>
    /// </remarks>
    public class AzureQueueInbox : IInbox, IInboxMonitor
    {
        private const string UnknownMessageType = "unknown";

        private readonly IQueueClientProxyFactory queueClientProxy;
        private readonly PersistentInboxOptions options;
        private readonly string inboxQueueName;
        private readonly IPoisonQueue errorQueue;
        private readonly ILogger<AzureQueueInbox> logger;
        private readonly TimeProvider timeProvider;
        private readonly JsonSerializerOptions internalJsonOptions = AzureQueueMonitoring.CreateJsonOptions();

        /// <summary>
        /// Initializes a new instance of the <see cref="AzureQueueInbox"/> class.
        /// </summary>
        /// <param name="queueClientProxy">Creates the proxy used to talk to the inbox queue.</param>
        /// <param name="options">The queue endpoint and name this inbox reads from and writes to, and its delays.</param>
        /// <param name="errorQueue">Where an invalid or abandoned message is written before it is deleted: the module's poison queue.</param>
        /// <param name="logger">Logger, resolved through the standard Microsoft.Extensions.Logging pipeline.</param>
        /// <param name="timeProvider">Paces the renewal of a received message's visibility. Defaults to <see cref="TimeProvider.System"/>.</param>
        /// <exception cref="ArgumentNullException">A required argument is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid - see <see cref="PersistentInboxOptions"/>.</exception>
        /// <exception cref="ArgumentException"><see cref="PersistentInboxOptions.InboxQueueName"/> is not set: only <c>WithAzureQueueInbox</c> names it after the module.</exception>
        public AzureQueueInbox(IQueueClientProxyFactory queueClientProxy, PersistentInboxOptions options, IPoisonQueue errorQueue, ILogger<AzureQueueInbox> logger, TimeProvider? timeProvider = null)
        {
            ArgumentNullException.ThrowIfNull(queueClientProxy);
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(errorQueue);
            ArgumentNullException.ThrowIfNull(logger);
            options.Validate();

            this.queueClientProxy = queueClientProxy;
            this.options = options;
            inboxQueueName = options.InboxQueueName
                ?? throw new ArgumentException("InboxQueueName must be set to create an AzureQueueInbox directly: only WithAzureQueueInbox names it after the module.", nameof(options));
            this.errorQueue = errorQueue;
            this.logger = logger;
            this.timeProvider = timeProvider ?? TimeProvider.System;
        }

        /// <inheritdoc/>
        public QueueMonitorCapabilities Capabilities => QueueMonitorCapabilities.None;

        /// <summary>Gets a proxy for this inbox's own queue.</summary>
        protected IQueueClientProxy GetClientProxy()
            => queueClientProxy.GetProxy(options.QueueEndpoint, inboxQueueName);

        /// <summary>
        /// Deserializes a raw queue message into the integration event it carries, or <c>null</c>
        /// if its envelope is malformed or its message type is unknown. May also throw when the
        /// payload cannot be deserialized.
        /// </summary>
        /// <param name="message">The raw queue message to deserialize.</param>
        /// <returns>The deserialized integration event, or <c>null</c> if it could not be recognized.</returns>
        protected virtual IIntegrationEvent? Deserialize(QueueMessage message)
        {
            var envelope = JsonSerializer.Deserialize<MessageEnvelope>(message.Body.ToString(), internalJsonOptions);
            if (envelope == null)
            {
                return default;
            }

            var type = Type.GetType(envelope.MessageType);
            return type == null ? default : JsonSerializer.Deserialize(envelope.Payload, type, internalJsonOptions) as IIntegrationEvent;
        }

        /// <summary>Builds the wire envelope (type + payload) for <paramref name="message"/>.</summary>
        /// <param name="message">The integration event to envelope.</param>
        /// <returns>The envelope, ready to serialize.</returns>
        protected virtual MessageEnvelope CreateEnvelope(IIntegrationEvent message)
        {
            var messageType = message.GetType();
            return new MessageEnvelope
            {
                MessageType = JsonRoundTrip.TypeName(messageType),
                Payload = JsonSerializer.Serialize(message, messageType, internalJsonOptions),
            };
        }

        /// <summary>Serializes <paramref name="message"/> to its wire representation.</summary>
        /// <param name="message">The integration event to serialize.</param>
        /// <returns>The serialized envelope.</returns>
        protected virtual string Serialize(IIntegrationEvent message)
            => JsonSerializer.Serialize(CreateEnvelope(message), internalJsonOptions);

        /// <inheritdoc/>
        public async ValueTask PublishMessageAsync(IIntegrationEvent message, CancellationToken cancellationToken)
        {
            var queueClient = GetClientProxy();
            var messageText = Serialize(message);
            _ = await queueClient.SendMessageAsync(messageText, cancellationToken);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Valid when the event comes back unchanged after a round trip through this inbox's own
        /// JSON settings (kebab-case property names), which may differ from the sender's outbox.
        /// </remarks>
        public MessageValidation Validate(IIntegrationEvent message)
        {
            ArgumentNullException.ThrowIfNull(message);

            return JsonRoundTrip.Check(message, internalJsonOptions, options.IncludePayloadInValidationErrors);
        }

        /// <inheritdoc/>
        /// <exception cref="Exception">The inbox queue could not be read, or the poison queue could not be written to.</exception>
        public async IAsyncEnumerable<InboxMessage> ReceiveMessagesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var queueClient = GetClientProxy();
            Received? current = null;
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var response = await queueClient.ReceiveMessagesAsync(maxMessages: 1, visibilityTimeout: options.VisibilityTimeout, cancellationToken: cancellationToken);
                    if (response.Value.Length == 0)
                    {
                        break;
                    }

                    var raw = response.Value[0];
                    if (raw.DequeueCount > options.DequeueCountWarningThreshold)
                    {
                        logger.LogWarning(
                            "Inbox message {MessageId} in queue {InboxQueueName} received {DequeueCount} times without being handled: it is kept and retried, check why its handling keeps failing",
                            raw.MessageId,
                            inboxQueueName,
                            raw.DequeueCount);
                    }

                    var (message, envelope, readError) = Read(raw);
                    if (message is null && envelope is not null && IsUnknownType(envelope.MessageType))
                    {
                        // Valid as far as this process can tell: left for a process that knows the type.
                        logger.LogWarning(
                            "Inbox message {MessageId} in queue {InboxQueueName} has type {MessageType}, unknown to this process: it is left in the queue and retried",
                            raw.MessageId,
                            inboxQueueName,
                            envelope.MessageType);
                        continue;
                    }

                    if (message is null)
                    {
                        await DeadLetterUnreadableAsync(queueClient, raw, envelope?.MessageType, readError!, cancellationToken);
                        continue;
                    }

                    current = new Received(this, queueClient, raw, message);
                    current.StartRenewal();

                    yield return current;

                    await current.StopRenewalAsync();
                    current = null;
                }
            }
            finally
            {
                if (current is not null)
                {
                    await current.StopRenewalAsync();
                }
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Built on <see cref="ReceiveMessagesAsync"/>: a message is deleted once the next one is
        /// requested (or the enumeration reaches the end), and kept in the queue if the caller's
        /// loop stops before - e.g. its body throws - so it is received again later.
        /// </remarks>
        /// <exception cref="Exception">The inbox queue could not be read, or the poison queue could not be written to.</exception>
        public async IAsyncEnumerable<IIntegrationEvent> ReadAllMessagesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var received in ReceiveMessagesAsync(cancellationToken))
            {
                yield return received.Message;

                // The caller is done with it: write the outcome even if it is cancelling now.
                await received.CompleteAsync(CancellationToken.None);
            }
        }

        /// <inheritdoc/>
        /// <remarks>Approximate: Azure Storage Queues only give an approximate count, invisible messages included.</remarks>
        public ValueTask<long> CountAsync(CancellationToken cancellationToken) => AzureQueueMonitoring.CountAsync(GetClientProxy(), cancellationToken);

        /// <inheritdoc/>
        /// <remarks>
        /// Only the first visible messages (at most 32): Azure Storage Queues cannot page further,
        /// nor show the messages waiting for a retry.
        /// </remarks>
        public async ValueTask<MessagePage> PeekAsync(string? cursor, int pageSize, CancellationToken cancellationToken)
        {
            var peeked = await AzureQueueMonitoring.PeekAsync(GetClientProxy(), cursor, pageSize, cancellationToken);
            var messages = peeked.Select(x =>
            {
                var envelope = TryReadEnvelope(x.Body.ToString());
                return new MonitoredMessage(
                    x.MessageId,
                    envelope?.MessageType ?? UnknownMessageType,
                    envelope?.Payload ?? x.Body.ToString(),
                    (int)Math.Clamp(x.DequeueCount, 0, int.MaxValue),
                    x.InsertedOn ?? DateTimeOffset.MinValue,
                    VisibleAt: null,
                    LastError: null,
                    Destinations: null);
            }).ToList();

            return new MessagePage(messages, NextCursor: null);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Only a message among the first visible ones can be abandoned: one waiting for a retry,
        /// or being handled, cannot be reached, and this returns <c>false</c>.
        /// </remarks>
        public async ValueTask<bool> AbandonAsync(string messageId, string reason, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
            ArgumentException.ThrowIfNullOrWhiteSpace(reason);

            var queueClient = GetClientProxy();
            if (await AzureQueueMonitoring.TryTakeAsync(queueClient, messageId, cancellationToken) is not { } raw)
            {
                return false;
            }

            var abandoned = new InvalidOperationException($"Abandoned from the inbox monitor: {reason}");
            var (message, envelope, _) = Read(raw);
            try
            {
                // Written to the poison queue first: if that fails, the message stays in the inbox.
                if (message is not null)
                {
                    await errorQueue.PublishFailedMessageAsync(message, abandoned, cancellationToken);
                }
                else
                {
                    await errorQueue.PublishUnreadableMessageAsync(Unreadable(raw, envelope?.MessageType), abandoned, cancellationToken);
                }
            }
            catch
            {
                await AzureQueueMonitoring.ReleaseAsync(queueClient, raw.MessageId, raw.PopReceipt);
                throw;
            }

            _ = await queueClient.DeleteMessageAsync(raw.MessageId, raw.PopReceipt, CancellationToken.None);
            return true;
        }

        /// <summary>
        /// Whether <paramref name="messageType"/> is a well-formed type name that this process
        /// cannot load - unlike a malformed one, which makes the message unreadable.
        /// </summary>
        private static bool IsUnknownType(string messageType)
        {
            try
            {
                return Type.GetType(messageType, throwOnError: false) is null;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or BadImageFormatException)
            {
                return false;
            }
        }

        private UnreadableMessage Unreadable(QueueMessage raw, string? messageType)
            => new(inboxQueueName, raw.MessageId, messageType ?? UnknownMessageType, raw.Body.ToString(), (int)Math.Clamp(raw.DequeueCount, 1, int.MaxValue));

        private MessageEnvelope? TryReadEnvelope(string body)
        {
            try
            {
                return JsonSerializer.Deserialize<MessageEnvelope>(body, internalJsonOptions);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>
        /// Reads a raw queue message: the integration event it carries, or <c>null</c> with the
        /// reason when it cannot be read; and its envelope, when that much could be read.
        /// </summary>
        private (IIntegrationEvent? Message, MessageEnvelope? Envelope, Exception? Error) Read(QueueMessage raw)
        {
            // Deserialize below reports a malformed envelope, unless it is overridden for another wire format.
            var envelope = TryReadEnvelope(raw.Body.ToString());

            try
            {
                var message = Deserialize(raw);
                return message is null
                    ? (null, envelope, new InvalidOperationException($"Inbox message '{raw.MessageId}' has an unrecognized or invalid envelope, or does not carry an integration event."))
                    : (message, envelope, null);
            }
            catch (Exception ex)
            {
                return (null, envelope, ex);
            }
        }

        /// <summary>
        /// Writes a message that cannot be read to the poison queue, as it was received, then deletes
        /// it. If the poison queue fails, the exception propagates and the message stays in the
        /// inbox queue, visible again once its visibility timeout expires.
        /// </summary>
        private async Task DeadLetterUnreadableAsync(IQueueClientProxy queueClient, QueueMessage raw, string? messageType, Exception reason, CancellationToken cancellationToken)
        {
            logger.LogWarning(reason, "Inbox message {MessageId} in queue {InboxQueueName} cannot be read: moving it to the poison queue", raw.MessageId, inboxQueueName);

            await errorQueue.PublishUnreadableMessageAsync(Unreadable(raw, messageType), reason, cancellationToken);
            _ = await queueClient.DeleteMessageAsync(raw.MessageId, raw.PopReceipt, CancellationToken.None);
        }

        /// <summary>
        /// A message received from the inbox queue: kept invisible to other readers until settled,
        /// by renewing its visibility timeout every half of it.
        /// </summary>
        private sealed class Received : InboxMessage
        {
            private readonly AzureQueueInbox inbox;
            private readonly IQueueClientProxy queue;
            private readonly string messageId;
            private readonly CancellationTokenSource renewal = new();
            private string popReceipt;
            private Task renewing = Task.CompletedTask;
            private bool settled;

            public Received(AzureQueueInbox inbox, IQueueClientProxy queue, QueueMessage raw, IIntegrationEvent message)
                : base(raw.MessageId, message, (int)Math.Clamp(raw.DequeueCount, 1, int.MaxValue))
            {
                this.inbox = inbox;
                this.queue = queue;
                messageId = raw.MessageId;
                popReceipt = raw.PopReceipt;
            }

            public void StartRenewal() => renewing = RenewAsync(renewal.Token);

            public async Task StopRenewalAsync()
            {
                if (!renewal.IsCancellationRequested)
                {
                    await renewal.CancelAsync();
                }

                // Waits for an update in flight, so the pop receipt used next is the current one.
                await renewing;
            }

            public override async ValueTask CompleteAsync(CancellationToken cancellationToken)
            {
                ThrowIfSettled();
                await StopRenewalAsync();

                _ = await queue.DeleteMessageAsync(messageId, popReceipt, cancellationToken);
                settled = true;
            }

            public override async ValueTask DeadLetterAsync(Exception reason, CancellationToken cancellationToken)
            {
                ArgumentNullException.ThrowIfNull(reason);
                ThrowIfSettled();
                await StopRenewalAsync();

                // Throws if the poison queue fails: the message is not deleted, and stays in the queue.
                await inbox.errorQueue.PublishFailedMessageAsync(Message, reason, cancellationToken);

                _ = await queue.DeleteMessageAsync(messageId, popReceipt, CancellationToken.None);
                settled = true;
            }

            public override async ValueTask RetryLaterAsync(Exception reason, CancellationToken cancellationToken)
            {
                ArgumentNullException.ThrowIfNull(reason);
                ThrowIfSettled();
                await StopRenewalAsync();

                // Hidden for the retry delay; if this fails, it reappears once its current visibility expires.
                var receipt = await queue.UpdateMessageVisibilityAsync(messageId, popReceipt, inbox.options.RetryDelay, cancellationToken);
                popReceipt = receipt.Value.PopReceipt;
                settled = true;
            }

            private async Task RenewAsync(CancellationToken stop)
            {
                var timeout = inbox.options.VisibilityTimeout;
                var interval = timeout / 2;
                while (true)
                {
                    try
                    {
                        await Task.Delay(interval, inbox.timeProvider, stop);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    try
                    {
                        // Not cancelled by stop: the new pop receipt must be known once it is issued.
                        var receipt = await queue.UpdateMessageVisibilityAsync(messageId, popReceipt, timeout, CancellationToken.None);
                        popReceipt = receipt.Value.PopReceipt;
                    }
                    catch (Exception ex)
                    {
                        inbox.logger.LogWarning(ex, "Could not keep inbox message {MessageId} invisible: another reader may receive it before it is settled", messageId);
                        return;
                    }
                }
            }

            private void ThrowIfSettled()
            {
                if (settled)
                {
                    throw new InvalidOperationException("This inbox message has already been settled.");
                }
            }
        }
    }
}
