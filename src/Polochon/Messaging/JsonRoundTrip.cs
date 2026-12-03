using System.Collections.Concurrent;
using System.Text.Json;
using Polochon.Abstractions.Messaging;

namespace Polochon.Messaging
{
    /// <summary>
    /// Checks that a message comes back unchanged after a round trip through JSON: its type name
    /// resolves back to its type, and serializing it, reading it back, then serializing it again
    /// gives the same JSON. Used by persistent queues to implement <see cref="IOutboxWriter.Validate"/>
    /// and <see cref="IInboxWriter.Validate"/>.
    /// </summary>
    /// <remarks>
    /// A failure names the JSON paths that change, never their values, so personal data does not
    /// end up in logs - unless the caller asks for the full payload, for debugging.
    /// </remarks>
    public static class JsonRoundTrip
    {
        private const int MaxReportedDifferences = 10;

        private const string Causes =
            "Usual causes: a property without a public setter or matching constructor parameter, or one declared as an abstract type or interface.";

        // Whether a type name resolves back to its type only depends on the type: checked once.
        private static readonly ConcurrentDictionary<Type, bool> ResolvableTypes = new();

        /// <summary>
        /// The name a persistent queue stores with a message: "Namespace.ClassName, AssemblyName"
        /// (no version, no public key), enough for <see cref="Type.GetType(string)"/> to resolve it.
        /// </summary>
        /// <param name="type">The message's type.</param>
        /// <returns>The type name to store.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="type"/> is <c>null</c>.</exception>
        public static string TypeName(Type type)
        {
            ArgumentNullException.ThrowIfNull(type);

            return $"{type.FullName}, {type.Assembly.GetName().Name}";
        }

        /// <summary>Checks that <paramref name="message"/> comes back unchanged after a round trip through JSON.</summary>
        /// <param name="message">The message to check.</param>
        /// <param name="serializerOptions">The options the queue serializes with.</param>
        /// <param name="includePayload">Whether a failure carries the full serialization, for debugging (it may hold personal data).</param>
        /// <returns>The outcome; never throws for a message that does not round-trip.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="message"/> or <paramref name="serializerOptions"/> is <c>null</c>.</exception>
        public static MessageValidation Check(object message, JsonSerializerOptions serializerOptions, bool includePayload = false)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(serializerOptions);

            var type = message.GetType();
            if (!ResolvableTypes.GetOrAdd(type, static t => Type.GetType(TypeName(t), throwOnError: false) == t))
            {
                return MessageValidation.Invalid($"its type name '{TypeName(type)}' does not resolve back to it (e.g. its assembly is loaded in a way Type.GetType cannot find).");
            }

            string payload;
            try
            {
                payload = JsonSerializer.Serialize(message, type, serializerOptions);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
            {
                return MessageValidation.Invalid($"it cannot be serialized to JSON ({ex.GetType().Name}).");
            }

            var debugPayload = includePayload ? payload : null;

            object? readBack;
            try
            {
                readBack = JsonSerializer.Deserialize(payload, type, serializerOptions);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
            {
                return MessageValidation.Invalid($"it serializes to JSON but cannot be read back ({ex.GetType().Name}). {Causes}", payload: debugPayload);
            }

            if (readBack is null)
            {
                return MessageValidation.Invalid($"it is read back as null. {Causes}", payload: debugPayload);
            }

            var rewritten = JsonSerializer.Serialize(readBack, type, serializerOptions);
            if (string.Equals(payload, rewritten, StringComparison.Ordinal))
            {
                return MessageValidation.Valid;
            }

            using var written = JsonDocument.Parse(payload);
            using var reread = JsonDocument.Parse(rewritten);
            var differences = new List<string>();
            CollectDifferences(written.RootElement, reread.RootElement, "$", differences);

            return MessageValidation.Invalid($"it does not come back unchanged when read back. {Causes}", differences, debugPayload);
        }

        private static void CollectDifferences(JsonElement written, JsonElement reread, string path, List<string> differences)
        {
            if (differences.Count >= MaxReportedDifferences)
            {
                return;
            }

            if (written.ValueKind != reread.ValueKind)
            {
                differences.Add(path);
                return;
            }

            switch (written.ValueKind)
            {
                case JsonValueKind.Object:
                    var rereadProperties = reread.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
                    foreach (var property in written.EnumerateObject())
                    {
                        if (rereadProperties.Remove(property.Name, out var rereadValue))
                        {
                            CollectDifferences(property.Value, rereadValue, $"{path}.{property.Name}", differences);
                        }
                        else
                        {
                            differences.Add($"{path}.{property.Name}");
                        }
                    }

                    differences.AddRange(rereadProperties.Keys.Select(name => $"{path}.{name}"));
                    break;

                case JsonValueKind.Array:
                    var writtenItems = written.EnumerateArray().ToList();
                    var rereadItems = reread.EnumerateArray().ToList();
                    if (writtenItems.Count != rereadItems.Count)
                    {
                        differences.Add(path);
                        break;
                    }

                    for (var i = 0; i < writtenItems.Count; i++)
                    {
                        CollectDifferences(writtenItems[i], rereadItems[i], $"{path}[{i}]", differences);
                    }

                    break;

                default:
                    if (!string.Equals(written.GetRawText(), reread.GetRawText(), StringComparison.Ordinal))
                    {
                        differences.Add(path);
                    }

                    break;
            }
        }
    }
}
