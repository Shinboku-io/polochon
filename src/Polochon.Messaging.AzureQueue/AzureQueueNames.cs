using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Messaging.Administration;

namespace Polochon.Messaging.AzureQueue
{
    /// <summary>Azure Storage queue names: their rules, and the locations a module's queues are reported at.</summary>
    internal static class AzureQueueNames
    {
        /// <summary>The technology <see cref="QueueLocation"/>s of Azure Storage queues report.</summary>
        internal const string Technology = "Azure Storage Queue";

        private const int MinLength = 3;
        private const int MaxLength = 63;

        /// <summary>
        /// Throws unless <paramref name="name"/> is a valid queue name: 3 to 63 lowercase letters, digits and
        /// hyphens, starting and ending with a letter or a digit, with no two hyphens in a row.
        /// </summary>
        /// <param name="name">The queue name.</param>
        /// <param name="moduleName">The module the queue belongs to, for the message.</param>
        /// <param name="property">The option the name comes from, for the message.</param>
        /// <exception cref="ArgumentException">The name is not valid.</exception>
        internal static void ThrowIfInvalid(string name, string moduleName, string property)
        {
            if (!IsValid(name))
            {
                throw new ArgumentException(
                    $"'{name}' is not a valid Azure Storage queue name for module '{moduleName}' ({property}): a queue name has {MinLength} to {MaxLength} lowercase letters, digits and hyphens, starts and ends with a letter or a digit, and has no two hyphens in a row. Set {property} explicitly.",
                    property);
            }
        }

        /// <summary>Where a module's queue is, for the startup checks and logs: the account's endpoint, then the queue's name.</summary>
        /// <param name="queue">Which of the module's queues it is.</param>
        /// <param name="queueEndpoint">The queue service endpoint, or a development storage connection string.</param>
        /// <param name="name">The queue's name.</param>
        /// <returns>The queue's location, without any secret of the endpoint.</returns>
        internal static QueueLocation Location(ModuleQueue queue, string queueEndpoint, string name)
            => new(queue, Technology, $"{Account(queueEndpoint)}/{name}");

        private static bool IsValid(string name)
        {
            if (name.Length is < MinLength or > MaxLength || name[0] == '-' || name[^1] == '-' || name.Contains("--", StringComparison.Ordinal))
            {
                return false;
            }

            foreach (var c in name)
            {
                if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-')
                {
                    return false;
                }
            }

            return true;
        }

        // A service URI gives its host (and path, for an emulator's account). A development storage
        // connection string gives its queue endpoint or its account name, never its key.
        private static string Account(string queueEndpoint)
        {
            if (Uri.TryCreate(queueEndpoint, UriKind.Absolute, out var uri))
            {
                return Describe(uri);
            }

            string? accountName = null;
            foreach (var part in queueEndpoint.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var separator = part.IndexOf('=', StringComparison.Ordinal);
                if (separator <= 0)
                {
                    continue;
                }

                var key = part[..separator];
                var value = part[(separator + 1)..];
                if (key.Equals("QueueEndpoint", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(value, UriKind.Absolute, out var endpoint))
                {
                    return Describe(endpoint);
                }

                if (key.Equals("AccountName", StringComparison.OrdinalIgnoreCase))
                {
                    accountName = value;
                }
            }

            return accountName ?? "devstoreaccount1";
        }

        private static string Describe(Uri uri)
            => $"{uri.Host}{(uri.IsDefaultPort ? string.Empty : $":{uri.Port}")}{uri.AbsolutePath.TrimEnd('/')}";
    }
}
