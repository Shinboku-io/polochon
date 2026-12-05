using System.Text.Json;
using Azure.Storage.Queues.Models;
using Polochon.Messaging.AzureQueue.Proxy;

namespace Polochon.Messaging.AzureQueue
{
    /// <summary>
    /// What an Azure Storage Queue lets a monitor do, shared by the inbox and the poison queue: an
    /// approximate count, a peek at the first visible messages only, and taking a message by id
    /// only while it is visible (it must be received to get the pop receipt that deletes it).
    /// </summary>
    internal static class AzureQueueMonitoring
    {
        /// <summary>The most messages Azure Storage Queues peek or receive at once.</summary>
        public const int MaxMessages = 32;

        /// <summary>How long messages received while looking for one stay invisible if releasing them fails.</summary>
        private static readonly TimeSpan ScanVisibility = TimeSpan.FromSeconds(30);

        /// <summary>The JSON options of every envelope written to an Azure queue.</summary>
        public static JsonSerializerOptions CreateJsonOptions()
        {
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.KebabCaseLower };
            options.Converters.Add(new JsonStringDateTimeConverter());
            return options;
        }

        public static async ValueTask<long> CountAsync(IQueueClientProxy queue, CancellationToken cancellationToken)
            => (await queue.GetPropertiesAsync(cancellationToken)).Value.ApproximateMessagesCountLong;

        /// <summary>The first visible messages: Azure cannot page further, nor show invisible ones.</summary>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="pageSize"/> is less than 1.</exception>
        /// <exception cref="ArgumentException"><paramref name="cursor"/> is not <c>null</c>.</exception>
        public static async ValueTask<PeekedMessage[]> PeekAsync(IQueueClientProxy queue, string? cursor, int pageSize, CancellationToken cancellationToken)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
            if (cursor is not null)
            {
                throw new ArgumentException("An Azure Storage Queue monitor only peeks the first visible messages: it has no next page.", nameof(cursor));
            }

            return (await queue.PeekMessagesAsync(Math.Min(pageSize, MaxMessages), cancellationToken)).Value;
        }

        /// <summary>
        /// Receives the visible message <paramref name="messageId"/>, if it is among the first
        /// <see cref="MaxMessages"/> visible ones, and makes the others visible again at once. The
        /// message returned stays invisible: delete it, or make it visible again.
        /// </summary>
        public static async ValueTask<QueueMessage?> TryTakeAsync(IQueueClientProxy queue, string messageId, CancellationToken cancellationToken)
        {
            var received = (await queue.ReceiveMessagesAsync(MaxMessages, ScanVisibility, cancellationToken)).Value;
            QueueMessage? taken = null;
            foreach (var message in received)
            {
                if (taken is null && message.MessageId == messageId)
                {
                    taken = message;
                    continue;
                }

                await ReleaseAsync(queue, message.MessageId, message.PopReceipt);
            }

            return taken;
        }

        /// <summary>Makes a received message visible again at once; best effort, it reappears anyway once its visibility expires.</summary>
        public static async ValueTask ReleaseAsync(IQueueClientProxy queue, string messageId, string popReceipt)
        {
            try
            {
                _ = await queue.UpdateMessageVisibilityAsync(messageId, popReceipt, TimeSpan.Zero, CancellationToken.None);
            }
            catch (Azure.RequestFailedException)
            {
                // Reappears once its visibility expires.
            }
        }
    }
}
