using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;

namespace Polochon.Messaging
{
    /// <summary>
    /// In-memory, non-durable implementation of <see cref="IErrorQueue"/>: logs the failure and
    /// keeps it in memory for inspection (e.g. by tests), for the lifetime of the current process.
    /// Registered by default for every module, so an invalid message is always recorded somewhere,
    /// even for a module that never opts into a persistent inbox/error queue provider.
    /// </summary>
    /// <remarks>
    /// Keeps only the last <see cref="Capacity"/> entries of each kind, so a stream of invalid
    /// messages cannot exhaust memory: every entry is logged as an error, so older ones remain in
    /// the logs.
    /// </remarks>
    internal sealed class MemoryErrorQueue : IErrorQueue
    {
        /// <summary>How many entries of each kind are kept in memory; older ones are discarded.</summary>
        public const int Capacity = 1000;

        private readonly ConcurrentQueue<(IIntegrationEvent Message, Exception Exception)> failures = new();
        private readonly ConcurrentQueue<(UnreadableMessage Message, Exception Exception)> unreadable = new();
        private readonly ILogger<MemoryErrorQueue> logger;

        public MemoryErrorQueue(ILogger<MemoryErrorQueue> logger)
        {
            this.logger = logger;
        }

        /// <summary>The last <see cref="Capacity"/> invalid messages recorded, oldest first.</summary>
        public IReadOnlyCollection<(IIntegrationEvent Message, Exception Exception)> Failures => failures.ToArray();

        /// <summary>The last <see cref="Capacity"/> unreadable messages recorded, oldest first.</summary>
        public IReadOnlyCollection<(UnreadableMessage Message, Exception Exception)> Unreadable => unreadable.ToArray();

        public ValueTask PublishFailedMessageAsync(IIntegrationEvent message, Exception exception, CancellationToken cancellationToken)
        {
            Add(failures, (message, exception));
            logger.LogError(exception, "Message {MessageType} ({MessageId}) moved to the error queue", message.GetType(), message.Id);

            return ValueTask.CompletedTask;
        }

        public ValueTask PublishUnreadableMessageAsync(UnreadableMessage message, Exception exception, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);

            Add(unreadable, (message, exception));
            logger.LogError(exception, "Unreadable message {MessageId} ({MessageType}) from {Source} moved to the error queue", message.MessageId, message.MessageType, message.Source);

            return ValueTask.CompletedTask;
        }

        private static void Add<T>(ConcurrentQueue<T> entries, T entry)
        {
            entries.Enqueue(entry);
            while (entries.Count > Capacity && entries.TryDequeue(out _))
            {
            }
        }
    }
}
