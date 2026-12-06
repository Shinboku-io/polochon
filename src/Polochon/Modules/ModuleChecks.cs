using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Messaging;
using Polochon.Messaging;

namespace Polochon.Modules
{
    /// <summary>
    /// Rejects a declared module whose inbox is durable while its poison queue is the in-memory one: an
    /// inbox and its poison queue are a pair, of one technology, so the messages the inbox gives up on are
    /// kept as long as the ones it holds.
    /// </summary>
    /// <remarks>
    /// A custom durable inbox (<c>WithDurableInbox</c>) keeps the in-memory poison queue until it is given
    /// another one. A declaration choosing no inbox keeps the in-memory pair, which is consistent.
    /// </remarks>
    internal sealed class InboxPairCheck : IModuleStartupCheck
    {
        public void Check(IServiceProvider moduleServices)
        {
            if (moduleServices.GetRequiredService<IInbox>() is not MemoryInbox && moduleServices.GetRequiredService<IPoisonQueue>() is MemoryPoisonQueue)
            {
                throw new InvalidOperationException(
                    "it is declared with a durable inbox, but its poison queue is the in-memory one, so the messages it gives up on would be lost: give it a durable poison queue of the same technology as its inbox, registered with ConfigureInfrastructure before WithDurableInbox.");
            }
        }
    }

    /// <summary>
    /// Rejects, in a process running the event bus, a module whose inbox this process never reads (a facade,
    /// or a module run as a Worker) when that inbox is the in-memory one: the event bus would deliver events
    /// to this process's memory, where nothing ever reads them.
    /// </summary>
    internal sealed class UnreadInboxCheck : IModuleStartupCheck
    {
        private readonly string role;

        public UnreadInboxCheck(string role)
        {
            this.role = role;
        }

        public void Check(IServiceProvider moduleServices)
        {
            if (moduleServices.GetRequiredService<IInbox>() is MemoryInbox)
            {
                throw new InvalidOperationException(
                    $"it is {role} in this process, which runs the event bus, but its inbox is the in-memory one: the events delivered to it here would never be read. Declare a durable inbox for it (e.g. WithAzureQueueInbox), or run this process without the event bus (WithoutEventBus).");
            }
        }
    }
}
