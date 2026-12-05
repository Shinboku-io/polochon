using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Messaging;
using Polochon.Messaging;

namespace Polochon.Modules
{
    /// <summary>
    /// Rejects a declared module whose inbox or poison queue is still the in-memory one. Other
    /// processes reach a declared module through its inbox, so an in-memory one would lose their
    /// events when this process stops; and an inbox's poison queue is as durable as the inbox.
    /// </summary>
    /// <remarks>
    /// A backstop: a declaration ends with a durable inbox, but <c>WithDurableInbox</c> or a callback
    /// can still register an in-memory queue, and a custom durable inbox keeps the in-memory poison
    /// queue until it is given another one.
    /// </remarks>
    internal sealed class DurableDeclarationCheck : IModuleStartupCheck
    {
        public void Check(IServiceProvider moduleServices)
        {
            if (moduleServices.GetRequiredService<IInbox>() is MemoryInbox)
            {
                throw new InvalidOperationException(
                    "it is declared, but its inbox is the in-memory one, so the events other processes deliver to it would be lost: give it a durable inbox (e.g. WithAzureQueueInbox).");
            }

            if (moduleServices.GetRequiredService<IPoisonQueue>() is MemoryPoisonQueue)
            {
                throw new InvalidOperationException(
                    "it is declared with a durable inbox, but its poison queue is the in-memory one, so the messages it gives up on would be lost: give it a durable poison queue of the same technology as its inbox, registered with ConfigureInfrastructure before WithDurableInbox.");
            }
        }
    }
}
