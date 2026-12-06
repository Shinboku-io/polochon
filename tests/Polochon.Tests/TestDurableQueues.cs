using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Modules;
using Polochon.Messaging;

namespace Polochon.Tests
{
    /// <summary>
    /// Declares a module with test queues standing for durable pairs, which tests do without a real
    /// store: an inbox pair, or a worker inbox pair, which is always durable.
    /// </summary>
    internal static class TestDurableQueues
    {
        /// <summary>Gives the module <paramref name="inbox"/> as its durable inbox, with a <see cref="TestDurablePoisonQueue"/>.</summary>
        /// <param name="builder">The module's declaration.</param>
        /// <param name="inbox">Creates the inbox standing for a durable one.</param>
        /// <returns>The same declaration, for chaining.</returns>
        public static IModuleDeclaration WithTestDurableInbox(this IModuleDeclaration builder, Func<IServiceProvider, IInbox> inbox)
            => builder
                .WithDurableInbox(inbox)
                .ConfigureInfrastructure((services, _, _) =>
                {
                    services.RemoveAll<IPoisonQueue>();
                    _ = services.AddSingleton<IPoisonQueue, TestDurablePoisonQueue>();
                });

        /// <summary>
        /// Gives the module a worker inbox standing for a durable one (a <see cref="TestDurableInbox"/>), with a
        /// <see cref="TestDurablePoisonQueue"/> as its worker poison queue.
        /// </summary>
        /// <param name="builder">The module's worker inbox declaration.</param>
        /// <returns>The worker inbox declaration, now durable.</returns>
        public static IDurableWorkerDeclaration WithTestDurableInbox(this IWorkerDeclaration builder)
            => builder
                .ConfigureInfrastructure((services, _, _) =>
                {
                    services.RemoveAllKeyed<IPoisonQueue>(PolochonQueueKeys.Worker);
                    _ = services.AddKeyedSingleton<IPoisonQueue, TestDurablePoisonQueue>(PolochonQueueKeys.Worker);
                })
                .WithDurableInbox(sp => new TestDurableInbox(sp.GetRequiredKeyedService<IPoisonQueue>(PolochonQueueKeys.Worker)));

        /// <summary>
        /// Gives the module an inbox standing for a durable one (a <see cref="TestDurableInbox"/>), with a
        /// <see cref="TestDurablePoisonQueue"/>: one that works, unlike a stand-in never read.
        /// </summary>
        /// <param name="builder">The module's declaration.</param>
        /// <returns>The same declaration, for chaining.</returns>
        public static IModuleDeclaration WithTestDurableInbox(this IModuleDeclaration builder)
            => builder.WithTestDurableInbox(sp => new TestDurableInbox(sp.GetRequiredService<IPoisonQueue>()));
    }

    /// <summary>
    /// Stands for a durable inbox: an in-memory one under another type, so the checks take it for durable,
    /// and a message pump polls it.
    /// </summary>
    internal sealed class TestDurableInbox : IInbox, IInboxMonitor
    {
        private readonly MemoryInbox inner;

        /// <summary>Initializes a new instance of the <see cref="TestDurableInbox"/> class.</summary>
        /// <param name="poisonQueue">Where the inbox dead-letters.</param>
        public TestDurableInbox(IPoisonQueue poisonQueue)
        {
            inner = new MemoryInbox(poisonQueue, new MemoryMessagingOptions());
        }

        /// <inheritdoc/>
        public QueueMonitorCapabilities Capabilities => inner.Capabilities;

        /// <inheritdoc/>
        public ValueTask PublishMessageAsync(IQueuedMessage message, CancellationToken cancellationToken) => inner.PublishMessageAsync(message, cancellationToken);

        /// <inheritdoc/>
        public MessageValidation Validate(IQueuedMessage message) => inner.Validate(message);

        /// <inheritdoc/>
        public IAsyncEnumerable<InboxMessage> ReceiveMessagesAsync(CancellationToken cancellationToken) => inner.ReceiveMessagesAsync(cancellationToken);

        /// <inheritdoc/>
        public IAsyncEnumerable<IQueuedMessage> ReadAllMessagesAsync(CancellationToken cancellationToken) => inner.ReadAllMessagesAsync(cancellationToken);

        /// <inheritdoc/>
        public ValueTask<long> CountAsync(CancellationToken cancellationToken) => inner.CountAsync(cancellationToken);

        /// <inheritdoc/>
        public ValueTask<MessagePage> PeekAsync(string? cursor, int pageSize, CancellationToken cancellationToken) => inner.PeekAsync(cursor, pageSize, cancellationToken);

        /// <inheritdoc/>
        public ValueTask<bool> AbandonAsync(string messageId, string reason, CancellationToken cancellationToken) => inner.AbandonAsync(messageId, reason, cancellationToken);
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
        public ValueTask PublishFailedMessageAsync(IQueuedMessage message, Exception exception, CancellationToken cancellationToken)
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
