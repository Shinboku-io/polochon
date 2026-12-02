using System.Collections.Concurrent;
using System.Text.Json;

namespace Polochon.Messaging.SqlServer
{
    /// <summary>
    /// Checks, before an integration event is saved, that the outbox will read it back unchanged
    /// (see <see cref="SqlServerOutboxOptions.VerifyRoundTrip"/>). Catches at commit time, while
    /// the transaction can still be refused, what would otherwise only show up once relayed: an
    /// event that cannot be read back, or one read back with missing values.
    /// </summary>
    /// <remarks>
    /// Error messages name the JSON paths that differ, never their values: an event may carry
    /// personal data, and these messages end up in logs.
    /// </remarks>
    internal static class OutboxRoundTrip
    {
        private const int MaxReportedDifferences = 10;

        private const string Causes =
            "Usual causes: a property without a public setter or matching constructor parameter, or one declared as an abstract type or interface. "
            + "Fix the event type, or set SqlServerOutboxOptions.VerifyRoundTrip to false.";

        // Whether a type name resolves back to its type only depends on the type: checked once.
        private static readonly ConcurrentDictionary<Type, bool> ResolvableTypes = new();

        /// <summary>
        /// Throws if <paramref name="payload"/>, the JSON of an event of type <paramref name="type"/>
        /// stored as <paramref name="typeName"/>, would not be read back as the same event.
        /// </summary>
        /// <exception cref="InvalidOperationException">The event would not be read back unchanged.</exception>
        public static void Verify(Type type, string typeName, string payload, JsonSerializerOptions serializerOptions)
        {
            if (!ResolvableTypes.GetOrAdd(type, static (t, name) => Type.GetType(name, throwOnError: false) == t, typeName))
            {
                throw new InvalidOperationException(
                    $"The outbox cannot store integration event type '{type.FullName}': its stored name '{typeName}' does not resolve back to it (e.g. its assembly is loaded in a way Type.GetType cannot find).");
            }

            object? readBack;
            try
            {
                readBack = JsonSerializer.Deserialize(payload, type, serializerOptions);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
            {
                throw new InvalidOperationException(
                    $"The outbox cannot store integration event type '{type.FullName}': it serializes to JSON but cannot be read back ({ex.GetType().Name}). {Causes}",
                    ex);
            }

            if (readBack is null)
            {
                throw new InvalidOperationException(
                    $"The outbox cannot store integration event type '{type.FullName}': it is read back as null. {Causes}");
            }

            var rewritten = JsonSerializer.Serialize(readBack, type, serializerOptions);
            if (string.Equals(payload, rewritten, StringComparison.Ordinal))
            {
                return;
            }

            using var written = JsonDocument.Parse(payload);
            using var reread = JsonDocument.Parse(rewritten);
            var differences = new List<string>();
            CollectDifferences(written.RootElement, reread.RootElement, "$", differences);

            throw new InvalidOperationException(
                $"The outbox cannot store integration event type '{type.FullName}': it does not come back unchanged when read from the outbox. "
                + $"Values that change: {(differences.Count == 0 ? "(formatting only)" : string.Join(", ", differences))}. {Causes}");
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
