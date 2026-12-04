using System.Diagnostics.Metrics;
using System.Globalization;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Telemetry;

namespace Polochon.Messaging
{
    /// <summary>
    /// The store behind the in-memory outbox and inbox: a queue whose entries each carry the date
    /// from which readers see them (<see cref="Entry.VisibleAt"/>). That one date is both the
    /// retry delay and the read lease: reading an entry pushes it to the end of the lease, so other
    /// readers skip it until it is settled or the lease expires. Thread-safe.
    /// </summary>
    /// <remarks>
    /// In-memory transports never drop a valid message, so its backlog is published on the
    /// module's meter (<see cref="PendingMetric"/>, <see cref="WaitingMetric"/>,
    /// <see cref="OldestAgeMetric"/>, <see cref="MaxAttemptMetric"/>, <see cref="PostponedMetric"/>),
    /// so a growing queue or a stuck message gets noticed.
    /// </remarks>
    /// <typeparam name="T">The queued item.</typeparam>
    internal sealed class MemoryQueue<T>
        where T : class
    {
        /// <summary>Gauge: messages in the queue, readable or waiting.</summary>
        public const string PendingMetric = "polochon.messaging.memory.pending";

        /// <summary>Gauge: messages waiting for a retry or leased by a reader.</summary>
        public const string WaitingMetric = "polochon.messaging.memory.waiting";

        /// <summary>Gauge: how long, in seconds, the oldest message has been in the queue.</summary>
        public const string OldestAgeMetric = "polochon.messaging.memory.oldest_age";

        /// <summary>Gauge: the highest attempt number in the queue; above 1, a message is being retried.</summary>
        public const string MaxAttemptMetric = "polochon.messaging.memory.max_attempt";

        /// <summary>Counter: messages given back for a later attempt.</summary>
        public const string PostponedMetric = "polochon.messaging.postponed";

        /// <summary>Tag naming the queue measured: <c>inbox</c> or <c>outbox</c>.</summary>
        public const string QueueTag = "polochon.queue";

        private readonly object gate = new();
        private readonly List<Entry> entries = [];
        private readonly TimeProvider time;
        private readonly Counter<long>? postponed;
        private readonly KeyValuePair<string, object?>[] tags = [];
        private long lastSequence;

        public MemoryQueue(string queueName, TimeProvider time, IModuleTelemetry? telemetry)
        {
            this.time = time;
            if (telemetry is null)
            {
                return;
            }

            tags =
            [
                new(PolochonTelemetry.ModuleTag, telemetry.ModuleName),
                new(QueueTag, queueName),
            ];

            var meter = telemetry.Meter;
            _ = meter.CreateObservableGauge(PendingMetric, () => new Measurement<int>(Count, tags), "{message}", "Messages in the module's in-memory queue.");
            _ = meter.CreateObservableGauge(WaitingMetric, () => new Measurement<int>(Measure().Waiting, tags), "{message}", "Messages of the module's in-memory queue waiting for a retry or leased.");
            _ = meter.CreateObservableGauge(OldestAgeMetric, () => new Measurement<double>(Measure().OldestAge.TotalSeconds, tags), "s", "How long the oldest message of the module's in-memory queue has been there.");
            _ = meter.CreateObservableGauge(MaxAttemptMetric, () => new Measurement<int>(Measure().MaxAttempt, tags), "{attempt}", "The highest attempt number in the module's in-memory queue.");
            postponed = meter.CreateCounter<long>(PostponedMetric, "{message}", "Messages given back for a later attempt.");
        }

        public int Count
        {
            get
            {
                lock (gate)
                {
                    return entries.Count;
                }
            }
        }

        /// <summary>The sequence of the last entry queued: a read stops there, so what it gives back is left for the next one.</summary>
        public long LastSequence => Interlocked.Read(ref lastSequence);

        public DateTimeOffset Now => time.GetUtcNow();

        /// <summary>Queues <paramref name="item"/>, readable at once, for <paramref name="destinations"/> when given.</summary>
        public Entry Enqueue(T item, IReadOnlyCollection<string>? destinations = null)
        {
            var now = time.GetUtcNow();
            var entry = new Entry(Guid.CreateVersion7().ToString(), item, now) { VisibleAt = now, Destinations = destinations };
            lock (gate)
            {
                entry.Sequence = ++lastSequence;
                entries.Add(entry);
            }

            return entry;
        }

        /// <summary>
        /// Leases the first entry readable now with a sequence in (<paramref name="after"/>,
        /// <paramref name="upTo"/>]: hidden from other readers for <paramref name="lease"/>, its
        /// attempt counted.
        /// </summary>
        public bool TryLease(long after, long upTo, TimeSpan lease, out Entry entry, out Guid leaseId)
        {
            var now = time.GetUtcNow();
            lock (gate)
            {
                foreach (var candidate in entries)
                {
                    if (candidate.Sequence > after && candidate.Sequence <= upTo && candidate.VisibleAt <= now)
                    {
                        candidate.VisibleAt = now + lease;
                        candidate.LeaseId = Guid.NewGuid();
                        candidate.Attempt++;
                        entry = candidate;
                        leaseId = candidate.LeaseId.Value;
                        return true;
                    }
                }
            }

            entry = null!;
            leaseId = Guid.Empty;
            return false;
        }

        /// <summary>Removes a leased entry; <c>false</c> if the lease was lost (expired and taken over, or abandoned).</summary>
        public bool Complete(Entry entry, Guid leaseId)
        {
            lock (gate)
            {
                return entry.LeaseId == leaseId && entries.Remove(entry);
            }
        }

        /// <summary>
        /// Gives a leased entry back at the end of the queue, readable again after <paramref name="delay"/>.
        /// </summary>
        public bool Requeue(Entry entry, Guid leaseId, TimeSpan delay, string? lastError, IReadOnlyCollection<string>? destinations)
        {
            lock (gate)
            {
                if (entry.LeaseId != leaseId || !entries.Remove(entry))
                {
                    return false;
                }

                entry.LeaseId = null;
                entry.VisibleAt = time.GetUtcNow() + delay;
                entry.LastError = lastError ?? entry.LastError;
                entry.Destinations = destinations ?? entry.Destinations;
                entry.Sequence = ++lastSequence;
                entries.Add(entry);
            }

            if (delay > TimeSpan.Zero)
            {
                postponed?.Add(1, tags);
            }

            return true;
        }

        /// <summary>Makes a leased entry readable again at once, where it is in the queue.</summary>
        public void Release(Entry entry, Guid leaseId)
        {
            lock (gate)
            {
                if (entry.LeaseId == leaseId)
                {
                    entry.LeaseId = null;
                    entry.VisibleAt = time.GetUtcNow();
                }
            }
        }

        public Entry? Find(string id)
        {
            lock (gate)
            {
                return entries.Find(x => x.Id == id);
            }
        }

        public bool Remove(Entry entry)
        {
            lock (gate)
            {
                return entries.Remove(entry);
            }
        }

        /// <summary>
        /// Removes the entry <paramref name="id"/> unless a reader holds a live lease on it, in which
        /// case it stays (<see cref="AbandonOutcome.Leased"/>).
        /// </summary>
        public AbandonOutcome TryTake(string id, out Entry? entry)
        {
            var now = time.GetUtcNow();
            lock (gate)
            {
                entry = entries.Find(x => x.Id == id);
                if (entry is null)
                {
                    return AbandonOutcome.NotFound;
                }

                if (entry.LeaseId is not null && entry.VisibleAt > now)
                {
                    return AbandonOutcome.Leased;
                }

                _ = entries.Remove(entry);
                return AbandonOutcome.Abandoned;
            }
        }

        /// <summary>A page of entries in queue order, readable or not, after <paramref name="cursor"/>.</summary>
        public (IReadOnlyList<Entry> Page, string? NextCursor) Peek(string? cursor, int pageSize)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);

            long after = 0;
            if (cursor is not null && !long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out after))
            {
                throw new ArgumentException("The cursor was not returned by this monitor.", nameof(cursor));
            }

            lock (gate)
            {
                var page = entries.Where(x => x.Sequence > after).Take(pageSize + 1).ToList();
                if (page.Count <= pageSize)
                {
                    return (page, null);
                }

                page.RemoveAt(pageSize);
                return (page, page[^1].Sequence.ToString(CultureInfo.InvariantCulture));
            }
        }

        /// <summary>The queue's key figures, for <see cref="IQueueMonitor.GetStatisticsAsync"/>.</summary>
        public QueueStatistics Statistics()
        {
            var now = time.GetUtcNow();
            lock (gate)
            {
                return entries.Count == 0
                    ? new QueueStatistics(0, IsExactCount: true, OldestEnqueuedAt: null, Waiting: 0, MaxAttempt: null)
                    : new QueueStatistics(entries.Count, IsExactCount: true, entries.Min(x => x.EnqueuedAt), entries.Count(x => x.VisibleAt > now), entries.Max(x => x.Attempt));
            }
        }

        private (int Waiting, TimeSpan OldestAge, int MaxAttempt) Measure()
        {
            var now = time.GetUtcNow();
            lock (gate)
            {
                if (entries.Count == 0)
                {
                    return (0, TimeSpan.Zero, 0);
                }

                return (
                    entries.Count(x => x.VisibleAt > now),
                    now - entries.Min(x => x.EnqueuedAt),
                    entries.Max(x => x.Attempt));
            }
        }

        /// <summary>A queued item and its delivery state. Mutated only under the queue's lock.</summary>
        internal sealed class Entry(string id, T item, DateTimeOffset enqueuedAt)
        {
            public string Id { get; } = id;

            public T Item { get; } = item;

            public DateTimeOffset EnqueuedAt { get; } = enqueuedAt;

            public long Sequence { get; set; }

            public DateTimeOffset VisibleAt { get; set; }

            public Guid? LeaseId { get; set; }

            public int Attempt { get; set; }

            public string? LastError { get; set; }

            public IReadOnlyCollection<string>? Destinations { get; set; }
        }
    }
}
