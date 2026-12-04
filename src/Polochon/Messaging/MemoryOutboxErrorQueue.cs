using System.Globalization;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;

namespace Polochon.Messaging
{
    /// <summary>
    /// The error queue of a <see cref="MemoryOutbox"/>: the integration events it could not relay,
    /// each with the modules it was still to be delivered to. <b>Not durable</b>, like its outbox:
    /// kept for the lifetime of the process, and logged as errors.
    /// </summary>
    /// <remarks>
    /// Keeps only the last <see cref="Capacity"/> messages, so a stream of failures cannot exhaust
    /// memory: every message is logged as an error, so older ones remain in the logs. A requeued
    /// message goes back to its outbox, for its remaining destinations.
    /// </remarks>
    internal sealed class MemoryOutboxErrorQueue : IOutboxErrorQueueMonitor
    {
        /// <summary>How many messages are kept in memory; older ones are discarded.</summary>
        public const int Capacity = 1000;

        private readonly object gate = new();
        private readonly LinkedList<Failure> failures = new();
        private readonly Action<IIntegrationEvent, IReadOnlyCollection<string>?> requeue;
        private readonly ILogger logger;
        private readonly TimeProvider time;
        private long lastSequence;

        /// <param name="requeue">Puts an event back into the outbox, for the given destinations (all of them when <c>null</c>).</param>
        /// <param name="logger">Logs every message added.</param>
        /// <param name="time">The clock dating failures.</param>
        public MemoryOutboxErrorQueue(Action<IIntegrationEvent, IReadOnlyCollection<string>?> requeue, ILogger logger, TimeProvider time)
        {
            this.requeue = requeue;
            this.logger = logger;
            this.time = time;
        }

        public QueueMonitorCapabilities Capabilities => QueueMonitorCapabilities.All;

        /// <summary>The integration events recorded and kept, oldest first, with their remaining destinations.</summary>
        public IReadOnlyCollection<(IIntegrationEvent Message, IReadOnlyCollection<string>? Destinations, Exception Exception)> Failures
        {
            get
            {
                lock (gate)
                {
                    return failures.Select(x => (x.Message, x.Destinations, x.Exception)).ToList();
                }
            }
        }

        /// <summary>Records an event the outbox could not relay.</summary>
        public void Add(IIntegrationEvent message, IReadOnlyCollection<string>? destinations, int attempt, Exception exception)
        {
            lock (gate)
            {
                var failure = new Failure(message, destinations, attempt, exception, time.GetUtcNow()) { Sequence = ++lastSequence };
                _ = failures.AddLast(failure);
                while (failures.Count > Capacity)
                {
                    failures.RemoveFirst();
                }
            }

            logger.LogError(exception, "Outbox message {MessageType} ({MessageId}) moved to the outbox error queue, still owed to {Destinations}", message.GetType(), message.Id, (object?)destinations ?? "every module handling it");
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
                    .Select(x => new MonitoredMessage(
                        x.Id,
                        MemoryMonitoring.TypeName(x.Message),
                        MemoryMonitoring.Content(x.Message),
                        x.Attempt,
                        x.FailedAt,
                        VisibleAt: null,
                        x.Exception.ToString(),
                        x.Destinations))
                    .ToList();
                return ValueTask.FromResult(new MessagePage(messages, next));
            }
        }

        public ValueTask<bool> DeleteAsync(string messageId, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
            return ValueTask.FromResult(Take(messageId) is not null);
        }

        /// <inheritdoc/>
        public ValueTask<RequeueResult> RequeueAsync(string messageId, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(messageId);

            // Taken first, so two requeues of the same message put it back only once.
            if (Take(messageId) is not { } failure)
            {
                return ValueTask.FromResult(RequeueResult.NotFound);
            }

            requeue(failure.Message, failure.Destinations);
            logger.LogInformation("Message {MessageId} ({MessageType}) requeued from the outbox error queue for {Destinations}", messageId, failure.Message.GetType(), (object?)failure.Destinations ?? "every module handling it");
            return ValueTask.FromResult(RequeueResult.Requeued);
        }

        private Failure? Take(string messageId)
        {
            lock (gate)
            {
                var node = failures.First;
                while (node is not null && node.Value.Id != messageId)
                {
                    node = node.Next;
                }

                if (node is null)
                {
                    return null;
                }

                failures.Remove(node);
                return node.Value;
            }
        }

        private sealed class Failure(IIntegrationEvent message, IReadOnlyCollection<string>? destinations, int attempt, Exception exception, DateTimeOffset failedAt)
        {
            public string Id { get; } = Guid.CreateVersion7().ToString();

            public IIntegrationEvent Message { get; } = message;

            public IReadOnlyCollection<string>? Destinations { get; } = destinations;

            public int Attempt { get; } = attempt;

            public Exception Exception { get; } = exception;

            public DateTimeOffset FailedAt { get; } = failedAt;

            public long Sequence { get; init; }
        }
    }
}
