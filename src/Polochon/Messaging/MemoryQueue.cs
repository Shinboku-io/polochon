using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Polochon.Abstractions.Telemetry;

namespace Polochon.Messaging
{
    /// <summary>
    /// The buffer behind <see cref="MemoryInbox"/> and <see cref="MemoryOutbox"/>: a FIFO queue
    /// that remembers, for each item, when it was first queued and its attempt number, and
    /// publishes its backlog as gauges on the module's meter. In-memory transports never drop a
    /// valid message, so a message that keeps failing stays queued until the process stops: these
    /// gauges are how a growing backlog or a stuck message gets noticed.
    /// </summary>
    /// <typeparam name="T">The queued item.</typeparam>
    internal sealed class MemoryQueue<T>
    {
        /// <summary>Gauge: messages waiting in a module's in-memory inbox or outbox.</summary>
        public const string PendingMetric = "polochon.messaging.memory.pending";

        /// <summary>Gauge: how long, in seconds, the oldest message has been waiting (since it was first queued, retries included).</summary>
        public const string OldestAgeMetric = "polochon.messaging.memory.oldest_age";

        /// <summary>Gauge: the highest attempt number among waiting messages; above 1, a message has failed and is being retried.</summary>
        public const string MaxAttemptMetric = "polochon.messaging.memory.max_attempt";

        /// <summary>Tag naming the queue measured: <c>inbox</c> or <c>outbox</c>.</summary>
        public const string QueueTag = "polochon.queue";

        private readonly ConcurrentQueue<Entry> entries = new();

        public MemoryQueue(string queueName, IModuleTelemetry? telemetry)
        {
            if (telemetry is null)
            {
                return;
            }

            var tags = new KeyValuePair<string, object?>[]
            {
                new(PolochonTelemetry.ModuleTag, telemetry.ModuleName),
                new(QueueTag, queueName),
            };

            _ = telemetry.Meter.CreateObservableGauge(PendingMetric, () => new Measurement<int>(entries.Count, tags), unit: "{message}", description: "Messages waiting in the module's in-memory queue.");
            _ = telemetry.Meter.CreateObservableGauge(OldestAgeMetric, () => new Measurement<double>(OldestAge().TotalSeconds, tags), unit: "s", description: "How long the oldest message of the module's in-memory queue has been waiting.");
            _ = telemetry.Meter.CreateObservableGauge(MaxAttemptMetric, () => new Measurement<int>(MaxAttempt(), tags), unit: "{attempt}", description: "The highest attempt number among the messages of the module's in-memory queue.");
        }

        /// <summary>How many items are queued now.</summary>
        public int Count => entries.Count;

        /// <summary>Queues a new item, at attempt 1.</summary>
        public void Enqueue(T item) => entries.Enqueue(new Entry(item, 1, Stopwatch.GetTimestamp()));

        /// <summary>Queues an item again for its next attempt, keeping when it was first queued.</summary>
        public void Requeue(Entry entry) => entries.Enqueue(entry with { Attempt = entry.Attempt + 1 });

        /// <summary>Takes the oldest item, if any.</summary>
        public bool TryDequeue(out Entry entry) => entries.TryDequeue(out entry!);

        /// <summary>How long the oldest item has been waiting, or zero when empty.</summary>
        public TimeSpan OldestAge()
        {
            // Not just the head: a requeued item keeps its first queuing time but goes to the back.
            long? oldest = null;
            foreach (var entry in entries)
            {
                oldest = oldest is { } current ? Math.Min(current, entry.QueuedAt) : entry.QueuedAt;
            }

            return oldest is { } timestamp ? Stopwatch.GetElapsedTime(timestamp) : TimeSpan.Zero;
        }

        /// <summary>The highest attempt number among queued items, or zero when empty.</summary>
        public int MaxAttempt()
        {
            var max = 0;
            foreach (var entry in entries)
            {
                max = Math.Max(max, entry.Attempt);
            }

            return max;
        }

        /// <summary>A queued item, its attempt number, and when it was first queued.</summary>
        public readonly record struct Entry(T Item, int Attempt, long QueuedAt);
    }
}
