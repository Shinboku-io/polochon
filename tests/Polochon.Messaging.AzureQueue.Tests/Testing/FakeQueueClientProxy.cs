using Azure;
using Azure.Storage.Queues.Models;
using Polochon.Messaging.AzureQueue.Proxy;

namespace Polochon.Messaging.AzureQueue.Tests.Testing
{
    /// <summary>
    /// In-memory <see cref="IQueueClientProxy"/> behaving like an Azure Storage Queue: a received
    /// message stays in the queue, invisible until its visibility timeout expires (on the given
    /// clock), and gets a new pop receipt on every receive or visibility update. Deleting or
    /// updating it with an outdated pop receipt fails with a 404, as Azure does.
    /// </summary>
    internal sealed class FakeQueueClientProxy : IQueueClientProxy
    {
        private static readonly TimeSpan DefaultVisibilityTimeout = TimeSpan.FromSeconds(30);

        private readonly object gate = new();
        private readonly List<Stored> messages = [];
        private readonly TimeProvider time;

        public FakeQueueClientProxy(TimeProvider? time = null)
        {
            this.time = time ?? TimeProvider.System;
        }

        /// <summary>Every message ever sent to this queue, in send order - kept even after being received/deleted.</summary>
        public List<string> SentMessages { get; } = [];

        /// <summary>The message ids deleted from this queue.</summary>
        public List<string> DeletedMessageIds { get; } = [];

        /// <summary>How many deletes or updates were refused because of an outdated pop receipt or a missing message.</summary>
        public int RejectedReceipts { get; private set; }

        /// <summary>How many times a message's visibility was extended.</summary>
        public int VisibilityUpdates { get; private set; }

        /// <summary>When set, every send throws it, as if the queue were unavailable.</summary>
        public Exception? SendFailure { get; set; }

        /// <summary>The bodies of the messages still in the queue, visible or not.</summary>
        public IReadOnlyList<string> Remaining
        {
            get
            {
                lock (gate)
                {
                    return messages.Select(x => x.Body).ToList();
                }
            }
        }

        /// <summary>The dequeue count of each message still in the queue.</summary>
        public IReadOnlyList<long> DequeueCounts
        {
            get
            {
                lock (gate)
                {
                    return messages.Select(x => x.DequeueCount).ToList();
                }
            }
        }

        public Task<Response> CreateIfNotExistsAsync() => Task.FromResult<Response>(new FakeAzureResponse());

        public Task<Response<bool>> DeleteIfExistsAsync() => Task.FromResult(Response.FromValue(true, new FakeAzureResponse()));

        public Task<Response<bool>> ExistsAsync() => Task.FromResult(Response.FromValue(true, new FakeAzureResponse()));

        public Task<Response<SendReceipt>> SendMessageAsync(string messageText, CancellationToken cancellationToken = default)
        {
            if (SendFailure is { } failure)
            {
                throw failure;
            }

            var stored = Add(messageText, dequeueCount: 0);
            lock (gate)
            {
                SentMessages.Add(messageText);
            }

            var now = time.GetUtcNow();
            var receipt = QueuesModelFactory.SendReceipt(stored.Id, now, now.AddDays(7), stored.PopReceipt, now);
            return Task.FromResult(Response.FromValue(receipt, new FakeAzureResponse()));
        }

        /// <summary>
        /// Puts a message on the queue that will be received with the given dequeue count, as if
        /// earlier attempts had received it without deleting it.
        /// </summary>
        public void EnqueueRedelivered(string messageText, long dequeueCount)
            => Add(messageText, dequeueCount - 1);

        public Task<Response<PeekedMessage[]>> PeekMessagesAsync(int? maxMessages = 32, CancellationToken cancellationToken = default)
        {
            var now = time.GetUtcNow();
            lock (gate)
            {
                var peeked = messages.Where(x => x.VisibleAt <= now).Take(maxMessages ?? 1)
                    .Select(x => QueuesModelFactory.PeekedMessage(x.Id, x.Body, x.DequeueCount, now, now.AddDays(7)))
                    .ToArray();
                return Task.FromResult(Response.FromValue(peeked, (Response)new FakeAzureResponse()));
            }
        }

        public Task<Response<QueueProperties>> GetPropertiesAsync(CancellationToken cancellationToken = default)
        {
            lock (gate)
            {
                var properties = QueuesModelFactory.QueueProperties(new Dictionary<string, string>(), messages.Count);
                return Task.FromResult(Response.FromValue(properties, (Response)new FakeAzureResponse()));
            }
        }

        public Task<Response<QueueMessage[]>> ReceiveMessagesAsync(int maxMessages = 32, TimeSpan? visibilityTimeout = default, CancellationToken cancellationToken = default)
        {
            var now = time.GetUtcNow();
            var received = new List<QueueMessage>();
            lock (gate)
            {
                foreach (var stored in messages.Where(x => x.VisibleAt <= now).Take(maxMessages))
                {
                    stored.DequeueCount++;
                    stored.PopReceipt = Guid.NewGuid().ToString();
                    stored.VisibleAt = now + (visibilityTimeout ?? DefaultVisibilityTimeout);
                    received.Add(QueuesModelFactory.QueueMessage(stored.Id, stored.PopReceipt, stored.Body, stored.DequeueCount));
                }
            }

            return Task.FromResult(Response.FromValue(received.ToArray(), (Response)new FakeAzureResponse()));
        }

        public Task<Response> DeleteMessageAsync(string messageId, string popReceipt, CancellationToken cancellationToken = default)
        {
            lock (gate)
            {
                var stored = Find(messageId, popReceipt);
                _ = messages.Remove(stored);
                DeletedMessageIds.Add(messageId);
            }

            return Task.FromResult<Response>(new FakeAzureResponse());
        }

        public Task<Response<UpdateReceipt>> UpdateMessageVisibilityAsync(string messageId, string popReceipt, TimeSpan visibilityTimeout, CancellationToken cancellationToken = default)
        {
            lock (gate)
            {
                var stored = Find(messageId, popReceipt);
                stored.PopReceipt = Guid.NewGuid().ToString();
                stored.VisibleAt = time.GetUtcNow() + visibilityTimeout;
                VisibilityUpdates++;
                return Task.FromResult(Response.FromValue(QueuesModelFactory.UpdateReceipt(stored.PopReceipt, stored.VisibleAt), (Response)new FakeAzureResponse()));
            }
        }

        public Task<Response> ClearMessagesAsync(CancellationToken cancellationToken = default)
        {
            lock (gate)
            {
                messages.Clear();
            }

            return Task.FromResult<Response>(new FakeAzureResponse());
        }

        private Stored Add(string body, long dequeueCount)
        {
            var stored = new Stored(Guid.NewGuid().ToString(), body)
            {
                DequeueCount = dequeueCount,
                PopReceipt = Guid.NewGuid().ToString(),
                VisibleAt = time.GetUtcNow(),
            };

            lock (gate)
            {
                messages.Add(stored);
            }

            return stored;
        }

        // Called under the lock.
        private Stored Find(string messageId, string popReceipt)
        {
            var stored = messages.SingleOrDefault(x => x.Id == messageId);
            if (stored is null || stored.PopReceipt != popReceipt)
            {
                RejectedReceipts++;
                throw new RequestFailedException(404, "The specified message does not exist, or the pop receipt does not match.");
            }

            return stored;
        }

        private sealed class Stored(string id, string body)
        {
            public string Id { get; } = id;

            public string Body { get; } = body;

            public long DequeueCount { get; set; }

            public string PopReceipt { get; set; } = string.Empty;

            public DateTimeOffset VisibleAt { get; set; }
        }
    }
}
