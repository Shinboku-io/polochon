using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Messaging.Administration;
using Polochon.Abstractions.Modules;
using Polochon.Abstractions.Results;
using Polochon.Messaging;
using Polochon.Modules;
using Polochon.Tests.Domain;
using Xunit;

namespace Polochon.Tests.Messaging
{
    /// <summary>
    /// Tests for the queue administration requests sent through the host's dispatcher: routed to
    /// the module they name, checked by its policy, and handled on its in-memory queues.
    /// </summary>
    public sealed class QueueAdministrationTests
    {
        /// <summary>A module without a policy rejects every request: queue administration is off by default.</summary>
        [Fact(DisplayName = "Queue administration is rejected for a module without a policy")]
        public async Task RejectedWithoutPolicy()
        {
            await using var provider = await StartAsync(withPolicy: false);
            var dispatcher = provider.GetRequiredService<IPolochonDispatcher>();

            var query = await Assert.ThrowsAsync<MessageValidationException>(() => dispatcher.SendQueryAsync(new GetQueueStatisticsQuery(Sales)).AsTask());
            var command = await dispatcher.SendCommandAsync(new PurgeErrorQueueCommand(Sales, ModuleQueue.PoisonQueue));

            Assert.Equal(QueueAdministrationCodes.NotEnabled, query.Error);
            Assert.Equal(QueueAdministrationCodes.NotEnabled, command.Result);
        }

        /// <summary>The policy sees each request, in the request's scope, and its errors reach the caller.</summary>
        [Fact(DisplayName = "The module's policy decides which queue administration requests run")]
        public async Task PolicyDecides()
        {
            await using var provider = await StartAsync();
            var dispatcher = provider.GetRequiredService<IPolochonDispatcher>();
            await PoisonQueue(provider, Sales).PublishFailedMessageAsync(new TestIntegrationEvent("kept"), new InvalidOperationException("boom"), CancellationToken.None);
            ReadOnlyPolicy.Enabled = true;

            try
            {
                var purge = await dispatcher.SendCommandAsync(new PurgeErrorQueueCommand(Sales, ModuleQueue.PoisonQueue));
                var statistics = await dispatcher.SendQueryAsync(new GetQueueStatisticsQuery(Sales));

                Assert.Equal(QueueAdministrationCodes.Forbidden, purge.Result);
                Assert.Equal(ReadOnlyPolicy.Reason, Assert.Single(purge.Errors).Message);
                Assert.Equal(1, statistics.PoisonQueue.Count);
            }
            finally
            {
                ReadOnlyPolicy.Enabled = false;
            }
        }

        /// <summary>A request is routed to the module it names, whichever module handles it first.</summary>
        [Fact(DisplayName = "Queue administration requests are routed to the module they name")]
        public async Task RoutedToTheNamedModule()
        {
            await using var provider = await StartAsync();
            await Outbox(provider, Billing).PublishMessageAsync(new TestIntegrationEvent("billing"), CancellationToken.None);
            var dispatcher = provider.GetRequiredService<IPolochonDispatcher>();

            var sales = await dispatcher.SendQueryAsync(new GetQueueStatisticsQuery(Sales));
            var billing = await dispatcher.SendQueryAsync(new GetQueueStatisticsQuery(Billing));

            Assert.Equal(Sales, sales.Module);
            Assert.Equal(0, sales.Outbox.Count);
            Assert.Equal(Billing, billing.Module);
            Assert.Equal(1, billing.Outbox.Count);
            _ = await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.SendQueryAsync(new GetQueueStatisticsQuery("unknown")).AsTask());
        }

        /// <summary>Statistics give each queue's count, oldest message, waiting messages and highest attempt.</summary>
        [Fact(DisplayName = "Queue statistics report every queue of the module")]
        public async Task StatisticsReportEveryQueue()
        {
            await using var provider = await StartAsync();
            await Outbox(provider, Sales).PublishMessageAsync(new TestIntegrationEvent("pending"), CancellationToken.None);

            var statistics = await provider.GetRequiredService<IPolochonDispatcher>().SendQueryAsync(new GetQueueStatisticsQuery(Sales));

            Assert.Equal(new QueueStatistics(1, true, statistics.Outbox.OldestEnqueuedAt, 0, 0), statistics.Outbox);
            Assert.NotNull(statistics.Outbox.OldestEnqueuedAt);
            Assert.Equal(new QueueStatistics(0, true, null, 0, null), statistics.Inbox);
            Assert.Equal(0, statistics.PoisonQueue.Count);
            Assert.True(statistics.PoisonQueue.IsExactCount);
        }

        /// <summary>A page of any queue is read without removing its messages; bad arguments are rejected.</summary>
        [Fact(DisplayName = "Peeking a queue returns its messages and rejects bad arguments")]
        public async Task PeekReturnsMessages()
        {
            await using var provider = await StartAsync();
            await Outbox(provider, Sales).PublishMessageAsync(new TestIntegrationEvent("peeked"), CancellationToken.None);
            var dispatcher = provider.GetRequiredService<IPolochonDispatcher>();

            var page = await dispatcher.SendQueryAsync(new PeekQueueMessagesQuery(Sales, ModuleQueue.Outbox));
            var tooLarge = await Assert.ThrowsAsync<MessageValidationException>(
                () => dispatcher.SendQueryAsync(new PeekQueueMessagesQuery(Sales, ModuleQueue.Outbox, PageSize: PeekQueueMessagesQuery.MaxPageSize + 1)).AsTask());

            Assert.Contains("peeked", Assert.Single(page.Messages).Content, StringComparison.Ordinal);
            Assert.Equal("PageSize", Assert.Single(tooLarge.Errors).MemberName);
        }

        /// <summary>Abandoning moves a pending outbox message to the outbox's error queue; an unknown one is reported as not found.</summary>
        [Fact(DisplayName = "Abandoning an outbox message moves it to the outbox error queue")]
        public async Task AbandonMovesToOutboxErrorQueue()
        {
            await using var provider = await StartAsync();
            await Outbox(provider, Sales).PublishMessageAsync(new TestIntegrationEvent("abandoned"), CancellationToken.None);
            var dispatcher = provider.GetRequiredService<IPolochonDispatcher>();
            var id = Assert.Single((await dispatcher.SendQueryAsync(new PeekQueueMessagesQuery(Sales, ModuleQueue.Outbox))).Messages).Id;

            var abandoned = await dispatcher.SendCommandAsync(new AbandonQueueMessageCommand(Sales, ModuleQueue.Outbox, id, "operator"));
            var again = await dispatcher.SendCommandAsync(new AbandonQueueMessageCommand(Sales, ModuleQueue.Outbox, id, "operator"));
            var fromErrorQueue = await dispatcher.SendCommandAsync(new AbandonQueueMessageCommand(Sales, ModuleQueue.OutboxErrors, id, "operator"));
            var statistics = await dispatcher.SendQueryAsync(new GetQueueStatisticsQuery(Sales));

            Assert.True(abandoned.IsSuccess);
            Assert.Equal(QueueAdministrationCodes.MessageNotFound, again.Result);
            Assert.Equal(ResultCode.ValidationFailed, fromErrorQueue.Result);
            Assert.Equal(0, statistics.Outbox.Count);
            Assert.Equal(1, statistics.OutboxErrors.Count);
            Assert.Equal(0, statistics.PoisonQueue.Count);
        }

        /// <summary>
        /// Requeueing from the outbox's error queue puts the message back into the outbox, for the
        /// event bus to relay again (#40): not into the inbox of the module that published it.
        /// </summary>
        [Fact(DisplayName = "Requeueing an outbox error puts it back into the outbox, not the producer's inbox")]
        public async Task RequeueOutboxErrorGoesBackToOutbox()
        {
            await using var provider = await StartAsync();
            await Outbox(provider, Sales).PublishMessageAsync(new TestIntegrationEvent("relay-again"), CancellationToken.None);
            var dispatcher = provider.GetRequiredService<IPolochonDispatcher>();
            var id = Assert.Single((await dispatcher.SendQueryAsync(new PeekQueueMessagesQuery(Sales, ModuleQueue.Outbox))).Messages).Id;
            _ = await dispatcher.SendCommandAsync(new AbandonQueueMessageCommand(Sales, ModuleQueue.Outbox, id, "operator"));
            var errorId = Assert.Single((await dispatcher.SendQueryAsync(new PeekQueueMessagesQuery(Sales, ModuleQueue.OutboxErrors))).Messages).Id;

            var requeued = await dispatcher.SendCommandAsync(new RequeueErrorMessageCommand(Sales, ModuleQueue.OutboxErrors, errorId));
            var again = await dispatcher.SendCommandAsync(new RequeueErrorMessageCommand(Sales, ModuleQueue.OutboxErrors, errorId));
            var statistics = await dispatcher.SendQueryAsync(new GetQueueStatisticsQuery(Sales));

            Assert.True(requeued.IsSuccess);
            Assert.Equal(QueueAdministrationCodes.MessageNotFound, again.Result);
            Assert.Equal(1, statistics.Outbox.Count);
            Assert.Equal(0, statistics.OutboxErrors.Count);
            Assert.Equal(0, statistics.Inbox.Count);
        }

        /// <summary>Only a dead-letter queue holds messages to delete, requeue or purge.</summary>
        [Fact(DisplayName = "Deleting, requeueing or purging rejects a queue that is not a dead-letter queue")]
        public async Task DeadLetterRequestsRejectOtherQueues()
        {
            await using var provider = await StartAsync();
            var dispatcher = provider.GetRequiredService<IPolochonDispatcher>();

            var delete = await dispatcher.SendCommandAsync(new DeleteErrorMessageCommand(Sales, ModuleQueue.Inbox, "id"));
            var requeue = await dispatcher.SendCommandAsync(new RequeueErrorMessageCommand(Sales, ModuleQueue.Outbox, "id"));
            var purge = await dispatcher.SendCommandAsync(new PurgeErrorQueueCommand(Sales, ModuleQueue.Inbox));

            Assert.All([delete, requeue, purge], x => Assert.Equal("Queue", Assert.Single(x.Errors).MemberName));
        }

        /// <summary>Deleting removes an error queue message for good; an unknown one is reported as not found.</summary>
        [Fact(DisplayName = "Deleting an error queue message removes it")]
        public async Task DeleteRemovesErrorMessage()
        {
            await using var provider = await StartAsync();
            var id = await FailAsync(provider, "deleted");
            var dispatcher = provider.GetRequiredService<IPolochonDispatcher>();

            var deleted = await dispatcher.SendCommandAsync(new DeleteErrorMessageCommand(Sales, ModuleQueue.PoisonQueue, id));
            var again = await dispatcher.SendCommandAsync(new DeleteErrorMessageCommand(Sales, ModuleQueue.PoisonQueue, id));

            Assert.True(deleted.IsSuccess);
            Assert.Equal(QueueAdministrationCodes.MessageNotFound, again.Result);
            Assert.Equal(0, await PoisonQueueMonitor(provider, Sales).CountAsync(CancellationToken.None));
        }

        /// <summary>Requeueing delivers the event to the module's inbox again and removes it from the error queue.</summary>
        [Fact(DisplayName = "Requeueing an error queue message delivers it to the module's inbox again")]
        public async Task RequeueDeliversToInbox()
        {
            await using var provider = await StartAsync();
            var id = await FailAsync(provider, "requeued");
            var dispatcher = provider.GetRequiredService<IPolochonDispatcher>();

            var requeued = await dispatcher.SendCommandAsync(new RequeueErrorMessageCommand(Sales, ModuleQueue.PoisonQueue, id));
            var statistics = await dispatcher.SendQueryAsync(new GetQueueStatisticsQuery(Sales));
            var inbox = await dispatcher.SendQueryAsync(new PeekQueueMessagesQuery(Sales, ModuleQueue.Inbox));

            Assert.True(requeued.IsSuccess);
            Assert.Equal(0, statistics.PoisonQueue.Count);
            Assert.Contains("requeued", Assert.Single(inbox.Messages).Content, StringComparison.Ordinal);
        }

        /// <summary>An unreadable message has no event to deliver: it stays in the error queue.</summary>
        [Fact(DisplayName = "Requeueing an unreadable error queue message fails and keeps it")]
        public async Task RequeueKeepsUnreadableMessage()
        {
            await using var provider = await StartAsync();
            await PoisonQueue(provider, Sales).PublishUnreadableMessageAsync(
                new UnreadableMessage("inbox", "source-id", "Unknown.Type, Unknown", "{}", 3),
                new InvalidOperationException("unreadable"),
                CancellationToken.None);
            var id = Assert.Single((await PoisonQueueMonitor(provider, Sales).PeekAsync(null, 10, CancellationToken.None)).Messages).Id;

            var result = await provider.GetRequiredService<IPolochonDispatcher>().SendCommandAsync(new RequeueErrorMessageCommand(Sales, ModuleQueue.PoisonQueue, id));

            Assert.Equal(QueueAdministrationCodes.MessageNotRequeueable, result.Result);
            Assert.Equal(1, await PoisonQueueMonitor(provider, Sales).CountAsync(CancellationToken.None));
        }

        /// <summary>Purging deletes the messages failed before a time, or all of them.</summary>
        [Fact(DisplayName = "Purging the error queue deletes old messages, or all of them")]
        public async Task PurgeDeletesMessages()
        {
            await using var provider = await StartAsync();
            _ = await FailAsync(provider, "first");
            _ = await FailAsync(provider, "second");
            var dispatcher = provider.GetRequiredService<IPolochonDispatcher>();

            var none = await dispatcher.SendCommandAsync(new PurgeErrorQueueCommand(Sales, ModuleQueue.PoisonQueue, DateTimeOffset.UtcNow.AddHours(-1)));
            var kept = await PoisonQueueMonitor(provider, Sales).CountAsync(CancellationToken.None);
            var all = await dispatcher.SendCommandAsync(new PurgeErrorQueueCommand(Sales, ModuleQueue.PoisonQueue));

            Assert.True(none.IsSuccess);
            Assert.Equal(2, kept);
            Assert.True(all.IsSuccess);
            Assert.Equal(0, await PoisonQueueMonitor(provider, Sales).CountAsync(CancellationToken.None));
        }

        private const string Sales = "sales";

        private const string Billing = "billing";

        private static async Task<string> FailAsync(IServiceProvider provider, string payload)
        {
            await PoisonQueue(provider, Sales).PublishFailedMessageAsync(new TestIntegrationEvent(payload), new InvalidOperationException("boom"), CancellationToken.None);
            var page = await PoisonQueueMonitor(provider, Sales).PeekAsync(null, 100, CancellationToken.None);
            return page.Messages.Single(x => x.Content.Contains(payload, StringComparison.Ordinal)).Id;
        }

        private static ModuleBase Module(IServiceProvider provider, string name)
            => (ModuleBase)provider.GetServices<IModularModule>().Single(x => x.Name == name);

        private static IOutboxWriter Outbox(IServiceProvider provider, string name) => Module(provider, name).GetRequiredService<IOutboxWriter>();

        private static IPoisonQueue PoisonQueue(IServiceProvider provider, string name) => Module(provider, name).GetRequiredService<IPoisonQueue>();

        private static IPoisonQueueMonitor PoisonQueueMonitor(IServiceProvider provider, string name) => Module(provider, name).GetRequiredService<IPoisonQueueMonitor>();

        private static async Task<ServiceProvider> StartAsync(bool withPolicy = true)
        {
            var services = new ServiceCollection();
            _ = services.AddPolochon(p => p
                .Host<SalesModule>(h => ConfigurePolicy(h, withPolicy))
                .Host<BillingModule>(h => ConfigurePolicy(h, withPolicy)));

            var provider = services.BuildServiceProvider();
            foreach (var module in provider.GetServices<IModularModule>())
            {
                await module.InitializeAsync();
            }

            return provider;
        }

        private static void ConfigurePolicy(IHostedModuleBuilder module, bool withPolicy)
        {
            if (withPolicy)
            {
                _ = module.WithQueueAdministration<ReadOnlyPolicy>();
            }
        }

        /// <summary>Allows everything, or only queries while <see cref="Enabled"/> is set.</summary>
        private sealed class ReadOnlyPolicy(IServiceProvider moduleServices) : IQueueAdministrationPolicy
        {
            public const string Reason = "Read only.";

            public static bool Enabled { get; set; }

            public ValueTask<IReadOnlyList<ValidationError>> ValidateAsync(IQueueAdministrationRequest request, CancellationToken cancellationToken)
            {
                // Resolved in the request's scope, from the module's container.
                Assert.NotNull(moduleServices.GetService<IPoisonQueueMonitor>());

                return ValueTask.FromResult<IReadOnlyList<ValidationError>>(
                    Enabled && request is not IQuery<object>
                        ? [new ValidationError { Code = QueueAdministrationCodes.Forbidden, Message = Reason }]
                        : []);
            }
        }

        private sealed class SalesModule : ModuleBase
        {
            public SalesModule()
                : base(Sales, [])
            {
            }
        }

        private sealed class BillingModule : ModuleBase
        {
            public BillingModule()
                : base(Billing, [])
            {
            }
        }
    }
}
