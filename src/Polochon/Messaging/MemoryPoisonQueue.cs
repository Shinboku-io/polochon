using System.Globalization;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;

namespace Polochon.Messaging
{
    /// <summary>
    /// In-memory, non-durable implementation of <see cref="IPoisonQueue"/>: logs each message and
    /// keeps it for inspection through <see cref="IPoisonQueueMonitor"/>, for the lifetime of the
    /// process. Registered by default for every module, so an invalid message is always recorded
    /// somewhere, even for a module without a durable inbox.
    /// </summary>
    /// <remarks>
    /// Keeps only the last <see cref="Capacity"/> messages, so a stream of invalid messages cannot
    /// exhaust memory: every message is logged as an error, so older ones remain in the logs.
    /// </remarks>
    internal sealed class MemoryPoisonQueue : IPoisonQueue, IPoisonQueueMonitor
    {
        /// <summary>How many messages are kept in memory; older ones are discarded.</summary>
        public const int Capacity = 1000;

        private readonly object gate = new();
        private readonly LinkedList<Failure> failures = new();
        private readonly ILogger<MemoryPoisonQueue> logger;
        private readonly TimeProvider time;
        private long lastSequence;

        public MemoryPoisonQueue(ILogger<MemoryPoisonQueue>? logger = null, TimeProvider? timeProvider = null)
        {
            this.logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<MemoryPoisonQueue>.Instance;
            time = timeProvider ?? TimeProvider.System;
        }

        public QueueMonitorCapabilities Capabilities => QueueMonitorCapabilities.All;

        /// <summary>The integration events recorded and kept, oldest first.</summary>
        public IReadOnlyCollection<(IIntegrationEvent Message, Exception Exception)> Failures
        {
            get
            {
                lock (gate)
                {
                    return failures.Where(x => x.Message is not null).Select(x => (x.Message!, x.Exception)).ToList();
                }
            }
        }

        /// <summary>The unreadable messages recorded and kept, oldest first.</summary>
        public IReadOnlyCollection<(UnreadableMessage Message, Exception Exception)> Unreadable
        {
            get
            {
                lock (gate)
                {
                    return failures.Where(x => x.Unreadable is not null).Select(x => (x.Unreadable!, x.Exception)).ToList();
                }
            }
        }

        public ValueTask PublishFailedMessageAsync(IIntegrationEvent message, Exception exception, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(exception);

            Add(new Failure(MemoryMonitoring.TypeName(message), MemoryMonitoring.Content(message), exception, time.GetUtcNow()) { Message = message });
            logger.LogError(exception, "Message {MessageType} ({MessageId}) moved to the poison queue", message.GetType(), message.Id);

            return ValueTask.CompletedTask;
        }

        public ValueTask PublishUnreadableMessageAsync(UnreadableMessage message, Exception exception, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(exception);

            Add(new Failure(message.MessageType, message.Content, exception, time.GetUtcNow()) { Unreadable = message });
            logger.LogError(exception, "Unreadable message {MessageId} ({MessageType}) from {Source} moved to the poison queue", message.MessageId, message.MessageType, message.Source);

            return ValueTask.CompletedTask;
        }

        public ValueTask<long> CountAsync(CancellationToken cancellationToken)
        {
            lock (gate)
            {
                return ValueTask.FromResult((long)failures.Count);
            }
        }

        public ValueTask<MessagePage> PeekAsync(string? cursor, int pageSize, CancellationToken cancellationToken)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);

            long after = 0;
            if (cursor is not null && !long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out after))
            {
                throw new ArgumentException("The cursor was not returned by this monitor.", nameof(cursor));
            }

            lock (gate)
            {
                var page = failures.Where(x => x.Sequence > after).Take(pageSize + 1).ToList();
                var next = page.Count > pageSize ? page[pageSize - 1].Sequence.ToString(CultureInfo.InvariantCulture) : null;
                var messages = page.Take(pageSize)
                    .Select(x => new MonitoredMessage(x.Id, x.MessageType, x.Content, x.Unreadable?.Attempt ?? 1, x.FailedAt, null, x.Exception.ToString(), null))
                    .ToList();

                return ValueTask.FromResult(new MessagePage(messages, next));
            }
        }

        public ValueTask<bool> DeleteAsync(string messageId, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(messageId);

            lock (gate)
            {
                var node = failures.First;
                while (node is not null && node.Value.Id != messageId)
                {
                    node = node.Next;
                }

                if (node is null)
                {
                    return ValueTask.FromResult(false);
                }

                failures.Remove(node);
                return ValueTask.FromResult(true);
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Only a failed integration event can be requeued: an unreadable message has no event to
        /// deliver (<see cref="RequeueOutcome.Unreadable"/>).
        /// </remarks>
        public async ValueTask<RequeueResult> RequeueAsync(string messageId, IInboxWriter inbox, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
            ArgumentNullException.ThrowIfNull(inbox);

            Failure? failure;
            lock (gate)
            {
                failure = failures.FirstOrDefault(x => x.Id == messageId);
            }

            if (failure is null)
            {
                return RequeueResult.NotFound;
            }

            if (failure.Message is not { } message)
            {
                return new RequeueResult(RequeueOutcome.Unreadable, $"Message '{messageId}' is unreadable ({failure.MessageType}): it holds no integration event to deliver.");
            }

            var validation = inbox.Validate(message);
            if (!validation.IsValid)
            {
                return new RequeueResult(RequeueOutcome.RejectedByInbox, validation.Reason);
            }

            await inbox.PublishMessageAsync(message, cancellationToken);
            _ = await DeleteAsync(messageId, cancellationToken);

            return RequeueResult.Requeued;
        }

        private void Add(Failure failure)
        {
            lock (gate)
            {
                failure.Sequence = ++lastSequence;
                _ = failures.AddLast(failure);
                while (failures.Count > Capacity)
                {
                    failures.RemoveFirst();
                }
            }
        }

        private sealed class Failure(string messageType, string content, Exception exception, DateTimeOffset failedAt)
        {
            public string Id { get; } = Guid.CreateVersion7().ToString();

            public string MessageType { get; } = messageType;

            public string Content { get; } = content;

            public Exception Exception { get; } = exception;

            public DateTimeOffset FailedAt { get; } = failedAt;

            public long Sequence { get; set; }

            public IIntegrationEvent? Message { get; init; }

            public UnreadableMessage? Unreadable { get; init; }
        }
    }
}
