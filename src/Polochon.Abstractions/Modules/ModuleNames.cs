using System.Text;

namespace Polochon.Abstractions.Modules
{
    /// <summary>
    /// The names infrastructure derives from a module's name, so a module's queues and tables are named
    /// after it by default: kebab-case for Azure Storage queues (<c>OrderHistory</c> → <c>order-history</c>),
    /// snake_case for SQL Server (<c>OrderHistory</c> → <c>order_history</c>).
    /// </summary>
    /// <remarks>
    /// Words are split between a lowercase letter or a digit and an uppercase letter
    /// (<c>OrderHistory</c>, <c>Orders2Archive</c>), before the last capital of an acronym followed by a
    /// lowercase letter (<c>IOTDevices</c> → <c>iot</c>, <c>devices</c>), and at every character that is not
    /// an ASCII letter or digit (<c>order history</c>, <c>order.history</c>, <c>order-history</c>). Every word is
    /// lowercased; empty words are dropped.
    /// </remarks>
    public static class ModuleNames
    {
        /// <summary>The module's name in kebab-case: <c>OrderHistory</c> → <c>order-history</c>.</summary>
        /// <param name="moduleName">The module's name.</param>
        /// <returns>The words of the name, lowercased and joined by <c>-</c>.</returns>
        /// <exception cref="ArgumentException">The name is empty, or has no ASCII letter or digit.</exception>
        public static string ToKebabCase(string moduleName) => Join(moduleName, '-');

        /// <summary>The module's name in snake_case: <c>OrderHistory</c> → <c>order_history</c>.</summary>
        /// <param name="moduleName">The module's name.</param>
        /// <returns>The words of the name, lowercased and joined by <c>_</c>.</returns>
        /// <exception cref="ArgumentException">The name is empty, or has no ASCII letter or digit.</exception>
        public static string ToSnakeCase(string moduleName) => Join(moduleName, '_');

        private static string Join(string moduleName, char separator)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(moduleName);

            var words = Words(moduleName);
            return words.Count > 0
                ? string.Join(separator, words)
                : throw new ArgumentException($"Module name '{moduleName}' has no ASCII letter or digit to derive a name from.", nameof(moduleName));
        }

        private static List<string> Words(string name)
        {
            var words = new List<string>();
            var word = new StringBuilder();

            for (var i = 0; i < name.Length; i++)
            {
                var c = name[i];
                if (!char.IsAsciiLetterOrDigit(c))
                {
                    Flush(words, word);
                    continue;
                }

                if (word.Length > 0 && StartsWord(name, i))
                {
                    Flush(words, word);
                }

                _ = word.Append(char.ToLowerInvariant(c));
            }

            Flush(words, word);
            return words;
        }

        // An uppercase letter starts a word after a lowercase letter or a digit (OrderHistory), or when it
        // is the last capital of an acronym, followed by a lowercase letter (IOTDevices: the D).
        private static bool StartsWord(string name, int i)
        {
            if (!char.IsAsciiLetterUpper(name[i]))
            {
                return false;
            }

            var previous = name[i - 1];
            if (char.IsAsciiLetterLower(previous) || char.IsAsciiDigit(previous))
            {
                return true;
            }

            return char.IsAsciiLetterUpper(previous) && i + 1 < name.Length && char.IsAsciiLetterLower(name[i + 1]);
        }

        private static void Flush(List<string> words, StringBuilder word)
        {
            if (word.Length > 0)
            {
                words.Add(word.ToString());
                _ = word.Clear();
            }
        }
    }
}
