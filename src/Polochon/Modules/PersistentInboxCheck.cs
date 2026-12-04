using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Messaging;
using Polochon.Messaging;

namespace Polochon.Modules
{
    /// <summary>
    /// Rejects an inbox facade whose inbox is still the in-memory one: events relayed to it would
    /// be lost when the process stops, since no handler of this process ever reads them.
    /// </summary>
    internal sealed class PersistentInboxCheck : IModuleStartupCheck
    {
        /// <inheritdoc/>
        public void Check(IServiceProvider moduleServices)
        {
            if (moduleServices.GetRequiredService<IInbox>() is MemoryInbox)
            {
                throw new InvalidOperationException(
                    "it is an inbox facade without a persistent inbox, so the events relayed to it would be lost: give it one (e.g. WithAzureQueueInbox).");
            }
        }
    }
}
