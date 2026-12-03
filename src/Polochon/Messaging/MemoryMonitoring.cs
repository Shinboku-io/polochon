using System.Text.Json;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;

namespace Polochon.Messaging
{
    /// <summary>Shared helpers for the in-memory queues' monitors.</summary>
    internal static class MemoryMonitoring
    {
        /// <summary>The type name stored with a message: "Namespace.ClassName, AssemblyName".</summary>
        public static string TypeName(object message)
        {
            var type = message.GetType();
            return $"{type.FullName}, {type.Assembly.GetName().Name}";
        }

        /// <summary>The message as JSON for an operator, or an empty string if it cannot be serialized.</summary>
        public static string Content(object message)
        {
            try
            {
                return JsonSerializer.Serialize(message, message.GetType());
            }
            catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException)
            {
                return string.Empty;
            }
        }

        public static MonitoredMessage ToMonitored(MemoryQueue<IIntegrationEvent>.Entry entry, DateTimeOffset now)
            => new(
                entry.Id,
                TypeName(entry.Item),
                Content(entry.Item),
                entry.Attempt,
                entry.EnqueuedAt,
                entry.VisibleAt > now ? entry.VisibleAt : null,
                entry.LastError,
                entry.Destinations);

        public static MessagePage Page(MemoryQueue<IIntegrationEvent> queue, string? cursor, int pageSize)
        {
            var now = queue.Now;
            var (page, next) = queue.Peek(cursor, pageSize);
            return new MessagePage(page.Select(x => ToMonitored(x, now)).ToList(), next);
        }

        /// <summary>The reason recorded in the error queue for a message abandoned from a monitor.</summary>
        public static Exception Abandoned(string queue, string reason)
            => new InvalidOperationException($"Abandoned from the {queue} monitor: {reason}");
    }
}
