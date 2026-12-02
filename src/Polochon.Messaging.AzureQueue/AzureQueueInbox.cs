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
    /// Azure Storage Queue-backed <see cref="IInbox"/>. Also implements <see cref="IErrorQueue"/>:
    /// both a message this inbox could not even read (invalid envelope or payload) and one whose
    /// handling said it is invalid end up in the same <see cref="PersistentInboxOptions.ErrorQueueName"/>
    /// queue, so there is a single place to look for anything this module's inbox rejected.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A message leaves the inbox queue only once its outcome is written: deleted once handled
    /// (<see cref="InboxMessage.CompleteAsync"/>), or written to the error queue and then deleted
    /// when it is invalid. A valid message whose handling fails is never deleted nor
    /// dead-lettered, however often it is received: it becomes visible again and is retried. So is
    /// a message whose type this process does not know (e.g. raised by a newer version of the
    /// sending module during a rolling deployment): it is left in the queue, with a warning, until a
    /// process that knows the type receives it.
    /// </para>
    /// <para>
    /// Messages are received one at a time, each invisible to other readers for
    /// <see cref="PersistentInboxOptions.VisibilityTimeout"/>, renewed every half of it until the
    /// message is settled - so a long handling does not let another reader receive it too.
    /// </para>
    /// </remarks>
    public class AzureQueueInbox : IInbox, IInboxReceiver, IErrorQueue
    {
        private const string UnknownMessageType = "unknown";

        private readonly IQueueClientProxyFactory queueClientProxy;
        private readonly PersistentInboxOptions options;
        private readonly ILogger<AzureQueueInbox> logger;
        private readonly TimeProvider timeProvider;
        private readonly JsonSerializerOptions internalJsonOptions;

        /// <summary>
        /// Initializes a new instance of the <see cref="AzureQueueInbox"/> class.
        /// </summary>
        /// <param name="queueClientProxy">Creates the proxy used to talk to the inbox and error queues.</param>
        /// <param name="options">The queue endpoint and names this inbox reads from and writes to.</param>
        /// <param name="logger">Logger, resolved through the standard Microsoft.Extensions.Logging pipeline.</param>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid - see <see cref="PersistentInboxOptions"/>.</exception>
        public AzureQueueInbox(IQueueClientProxyFactory queueClientProxy, PersistentInboxOptions options, ILogger<AzureQueueInbox> logger)
            : this(queueClientProxy, options, logger, TimeProvider.System)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="AzureQueueInbox"/> class.
        /// </summary>
        /// <param name="queueClientProxy">Creates the proxy used to talk to the inbox and error queues.</param>
        /// <param name="options">The queue endpoint and names this inbox reads from and writes to.</param>
        /// <param name="logger">Logger, resolved through the standard Microsoft.Extensions.Logging pipeline.</param>
        /// <param name="timeProvider">Paces the renewal of a received message's visibility.</param>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> or <paramref name="timeProvider"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> is invalid - see <see cref="PersistentInboxOptions"/>.</exception>
        public AzureQueueInbox(IQueueClientProxyFactory queueClientProxy, PersistentInboxOptions options, ILogger<AzureQueueInbox> logger, TimeProvider timeProvider)
        {
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(timeProvider);
            options.Validate();

            this.queueClientProxy = queueClientProxy;
            this.options = options;
            this.logger = logger;
            this.timeProvider = timeProvider;

            internalJsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.KebabCaseLower };
            internalJsonOptions.Converters.Add(new JsonStringDateTimeConverter());
        }

        /// <summary>Gets a proxy for this inbox's own queue.</summary>
        protected IQueueClientProxy GetClientProxy()
            => queueClientProxy.GetProxy(options.QueueEndpoint, options.InboxQueueName);

        /// <summary>Gets a proxy for this inbox's error queue.</summary>
        protected IQueueClientProxy GetErrorClientProxy()
            => queueClientProxy.GetProxy(options.QueueEndpoint, options.ErrorQueueName);

        /// <summary>
        /// Deserializes a raw queue message into the integration event it carries, or <c>null</c>
        /// if its envelope is malformed or its message type is unknown. May also throw when the
        /// payload cannot be deserialized; either way, the message is moved to the error queue.
        /// </summary>
        /// <param name="message">The raw queue message to deserialize.</param>
        /// <returns>The deserialized integration event, or <c>null</c> if it could not be recognized.</returns>
        protected virtual IIntegrationEvent? Deserialize(QueueMessage message)
        {
            var envelope = JsonSerializer.Deserialize<MessageEnvelope>(message.Body.ToString(), internalJsonOptions);
            if (envelope == null)
            {
                // Invalid message
                return default;
            }

            var queryType = Type.GetType(envelope.MessageType);
            if (queryType == null)
            {
                // Unknown type
                return default;
            }

            return JsonSerializer.Deserialize(envelope.Payload, queryType, internalJsonOptions) as IIntegrationEvent;
        }

        /// <summary>Builds the wire envelope (type + payload) for <paramref name="message"/>.</summary>
        /// <param name="message">The integration event to envelope.</param>
        /// <returns>The envelope, ready to serialize.</returns>
        protected virtual MessageEnvelope CreateEnvelope(IIntegrationEvent message)
        {
            var messageType = message.GetType();

            // Format: "Namespace.ClassName, AssemblyName" (no version, no public key).
            var type = $"{messageType.FullName}, {messageType.Assembly.GetName().Name}";
            var payload = JsonSerializer.Serialize(message, messageType, internalJsonOptions);

            return new MessageEnvelope { MessageType = type, Payload = payload };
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
        /// Each message stays invisible to other readers while it is handled, and is deleted only
        /// once settled with <see cref="InboxMessage.CompleteAsync"/> or
        /// <see cref="InboxMessage.DeadLetterAsync"/>. Abandoning it, or not settling it, leaves it
        /// in the queue: it becomes visible again within <see cref="PersistentInboxOptions.VisibilityTimeout"/>.
        /// A message that cannot be read is written to the error queue, then deleted; if the error
        /// queue fails, it stays in the inbox queue and the enumeration throws. A message whose type
        /// is unknown to this process is not returned either: it is left in the queue, visible
        /// again within <see cref="PersistentInboxOptions.VisibilityTimeout"/>.
        /// </remarks>
        /// <exception cref="Exception">The inbox queue could not be read, or the error queue could not be written to.</exception>
        public async IAsyncEnumerable<InboxMessage> ReceiveMessagesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var queueClient = GetClientProxy();
            var outstanding = new List<Received>();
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
                            options.InboxQueueName,
                            raw.DequeueCount);
                    }

                    var (message, envelope, readError) = Read(raw);
                    if (message is null && envelope is not null && IsUnknownType(envelope.MessageType))
                    {
                        // Valid as far as this process can tell: not dead-lettered, left for a
                        // process that knows the type (or this one, once updated).
                        logger.LogWarning(
                            "Inbox message {MessageId} in queue {InboxQueueName} has type {MessageType}, unknown to this process: it is left in the queue and retried",
                            raw.MessageId,
                            options.InboxQueueName,
                            envelope.MessageType);
                        continue;
                    }

                    if (message is null)
                    {
                        await DeadLetterUnreadableAsync(queueClient, raw, envelope?.MessageType, readError!, cancellationToken);
                        continue;
                    }

                    envelope ??= CreateEnvelope(message);
                    var received = new Received(this, queueClient, raw, message, envelope);
                    outstanding.Add(received);
                    received.StartRenewal();

                    yield return received;

                    _ = outstanding.RemoveAll(x => x.Settled);
                }
            }
            finally
            {
                foreach (var received in outstanding.Where(x => !x.Settled))
                {
                    await received.StopRenewalAsync();
                }
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Built on <see cref="ReceiveMessagesAsync"/>: a message is deleted once the next one is
        /// requested (or the enumeration reaches the end), and kept in the queue if the caller's
        /// loop stops before - e.g. its body throws - so it is received again later.
        /// </remarks>
        /// <exception cref="Exception">The inbox queue could not be read, or the error queue could not be written to.</exception>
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
        /// <exception cref="Exception">The error queue could not be written to.</exception>
        public async ValueTask PublishFailedMessageAsync(IIntegrationEvent message, Exception exception, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(exception);

            var envelope = CreateEnvelope(message);
            await SendToErrorQueueAsync(
                new ErrorMessageEnvelope { MessageType = envelope.MessageType, Payload = envelope.Payload, Error = exception.ToString() },
                cancellationToken);
        }

        /// <inheritdoc/>
        /// <exception cref="Exception">The error queue could not be written to.</exception>
        public async ValueTask PublishUnreadableMessageAsync(UnreadableMessage message, Exception exception, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(exception);

            await SendToErrorQueueAsync(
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

        /// <summary>
        /// Reads a raw queue message: the integration event it carries, or <c>null</c> with the
        /// reason when it cannot be read; and its envelope, when that much could be read.
        /// </summary>
        private (IIntegrationEvent? Message, MessageEnvelope? Envelope, Exception? Error) Read(QueueMessage raw)
        {
            MessageEnvelope? envelope = null;
            try
            {
                envelope = JsonSerializer.Deserialize<MessageEnvelope>(raw.Body.ToString(), internalJsonOptions);
            }
            catch (JsonException)
            {
                // Deserialize below reports it, unless it is overridden for another wire format.
            }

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

        /// <summary>
        /// Writes a message that cannot be read to the error queue, as it was received, then deletes
        /// it. If the error queue fails, the exception propagates and the message stays in the
        /// inbox queue, visible again once its visibility timeout expires.
        /// </summary>
        private async Task DeadLetterUnreadableAsync(IQueueClientProxy queueClient, QueueMessage raw, string? messageType, Exception reason, CancellationToken cancellationToken)
        {
            logger.LogWarning(reason, "Inbox message {MessageId} in queue {InboxQueueName} cannot be read: moving it to the error queue", raw.MessageId, options.InboxQueueName);

            await SendToErrorQueueAsync(
                new ErrorMessageEnvelope
                {
                    MessageType = messageType ?? UnknownMessageType,
                    Payload = raw.Body.ToString(),
                    Error = reason.ToString(),
                    SourceQueue = options.InboxQueueName,
                    SourceMessageId = raw.MessageId,
                    DequeueCount = raw.DequeueCount,
                },
                cancellationToken);

            _ = await queueClient.DeleteMessageAsync(raw.MessageId, raw.PopReceipt, CancellationToken.None);
        }

        /// <summary>Writes <paramref name="errorEnvelope"/> to the error queue; throws if it cannot.</summary>
        private async Task SendToErrorQueueAsync(ErrorMessageEnvelope errorEnvelope, CancellationToken cancellationToken)
        {
            var text = JsonSerializer.Serialize(errorEnvelope, internalJsonOptions);
            try
            {
                _ = await GetErrorClientProxy().SendMessageAsync(text, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error queue {ErrorQueueName} failed for message type {MessageType}: the message stays where it is", options.ErrorQueueName, errorEnvelope.MessageType);
                throw;
            }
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
            private readonly long dequeueCount;
            private readonly MessageEnvelope envelope;
            private readonly CancellationTokenSource renewal = new();
            private string popReceipt;
            private Task renewing = Task.CompletedTask;

            public Received(AzureQueueInbox inbox, IQueueClientProxy queue, QueueMessage raw, IIntegrationEvent message, MessageEnvelope envelope)
                : base(message, (int)Math.Clamp(raw.DequeueCount, 1, int.MaxValue))
            {
                this.inbox = inbox;
                this.queue = queue;
                this.envelope = envelope;
                messageId = raw.MessageId;
                popReceipt = raw.PopReceipt;
                dequeueCount = raw.DequeueCount;
            }

            public bool Settled { get; private set; }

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
                Settled = true;
            }

            public override async ValueTask DeadLetterAsync(Exception reason, CancellationToken cancellationToken)
            {
                ArgumentNullException.ThrowIfNull(reason);
                ThrowIfSettled();
                await StopRenewalAsync();

                // Throws if the error queue fails: the message is not deleted, and stays in the queue.
                await inbox.SendToErrorQueueAsync(
                    new ErrorMessageEnvelope
                    {
                        MessageType = envelope.MessageType,
                        Payload = envelope.Payload,
                        Error = reason.ToString(),
                        SourceQueue = inbox.options.InboxQueueName,
                        SourceMessageId = messageId,
                        DequeueCount = dequeueCount,
                    },
                    cancellationToken);

                _ = await queue.DeleteMessageAsync(messageId, popReceipt, CancellationToken.None);
                Settled = true;
            }

            public override async ValueTask AbandonAsync(Exception reason, CancellationToken cancellationToken)
            {
                ArgumentNullException.ThrowIfNull(reason);
                ThrowIfSettled();

                // Left in the queue: visible again once its current visibility timeout expires.
                await StopRenewalAsync();
                Settled = true;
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
                if (Settled)
                {
                    throw new InvalidOperationException("This inbox message has already been settled.");
                }
            }
        }
    }
}
