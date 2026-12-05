using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Polochon.Abstractions.Domain;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Modules;
using Polochon.Messaging;

namespace Polochon.Tests
{
    /// <summary>
    /// Declares a module with test queues standing for a durable pair: a declared module needs a
    /// durable inbox and a durable poison queue, which tests do without a real store.
    /// </summary>
    internal static class TestDurableQueues
    {
        /// <summary>Gives the module <paramref name="inbox"/> as its durable inbox, with a <see cref="TestDurablePoisonQueue"/>.</summary>
        /// <param name="builder">The module's declaration.</param>
        /// <param name="inbox">Creates the inbox standing for a durable one.</param>
        /// <returns>The declaration, now durable.</returns>
        public static IDurableModuleDeclaration WithTestDurableInbox(this IModuleInboxChoice builder, Func<IServiceProvider, IInbox> inbox)
            => builder
                .WithDurableInbox(inbox)
                .ConfigureInfrastructure((services, _, _) =>
                {
                    services.RemoveAll<IPoisonQueue>();
                    _ = services.AddSingleton<IPoisonQueue, TestDurablePoisonQueue>();
                });
    }

    /// <summary>
    /// Stands for a durable poison queue: an in-memory one under another type, so the checks on
    /// declared modules take it for durable.
    /// </summary>
    internal sealed class TestDurablePoisonQueue : IPoisonQueue, IPoisonQueueMonitor
    {
        private readonly MemoryPoisonQueue inner = new();

        /// <inheritdoc/>
        public QueueMonitorCapabilities Capabilities => ((IPoisonQueueMonitor)inner).Capabilities;

        /// <inheritdoc/>
        public ValueTask PublishFailedMessageAsync(IIntegrationEvent message, Exception exception, CancellationToken cancellationToken)
            => inner.PublishFailedMessageAsync(message, exception, cancellationToken);

        /// <inheritdoc/>
        public ValueTask PublishUnreadableMessageAsync(UnreadableMessage message, Exception exception, CancellationToken cancellationToken)
            => inner.PublishUnreadableMessageAsync(message, exception, cancellationToken);

        /// <inheritdoc/>
        public ValueTask<long> CountAsync(CancellationToken cancellationToken)
            => ((IPoisonQueueMonitor)inner).CountAsync(cancellationToken);

        /// <inheritdoc/>
        public ValueTask<MessagePage> PeekAsync(string? cursor, int pageSize, CancellationToken cancellationToken)
            => ((IPoisonQueueMonitor)inner).PeekAsync(cursor, pageSize, cancellationToken);

        /// <inheritdoc/>
        public ValueTask<bool> DeleteAsync(string messageId, CancellationToken cancellationToken)
            => ((IPoisonQueueMonitor)inner).DeleteAsync(messageId, cancellationToken);

        /// <inheritdoc/>
        public ValueTask<RequeueResult> RequeueAsync(string messageId, IInboxWriter inbox, CancellationToken cancellationToken)
            => ((IPoisonQueueMonitor)inner).RequeueAsync(messageId, inbox, cancellationToken);
    }
}
