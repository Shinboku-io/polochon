using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Messaging;
using Polochon.Messaging;

namespace Polochon.Modules
{
    /// <summary>
    /// Rejects a module run by a host without the event bus (<c>WithoutEventBus</c>) whose outbox is
    /// the in-memory one: another process relays the module's outbox, and it cannot read one held
    /// in this process's memory, so every event the module publishes would be lost.
    /// </summary>
    internal sealed class DurableOutboxCheck : IModuleStartupCheck
    {
        public void Check(IServiceProvider moduleServices)
        {
            if (moduleServices.GetRequiredService<IOutbox>() is MemoryOutbox)
            {
                throw new InvalidOperationException(
                    "this host runs without the event bus, so another process relays the module's outbox, which it cannot do from this process's memory: give the module a durable outbox (e.g. WithSqlServerOutbox).");
            }
        }
    }
}
