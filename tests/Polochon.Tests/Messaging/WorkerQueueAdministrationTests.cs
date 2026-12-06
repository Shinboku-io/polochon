using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Messaging.Administration;
using Polochon.Abstractions.Modules;
using Polochon.Abstractions.Results;
using Polochon.Messaging;
using Polochon.Modules;
using Xunit;

namespace Polochon.Tests.Messaging
{
    /// <summary>
    /// Tests for the queue administration requests on a module's worker inbox pair: statistics, peek,
    /// abandon, delete, requeue (back to the worker inbox) and purge.
    /// </summary>
    public sealed class WorkerQueueAdministrationTests
    {
        private const string Module = Workers.WorkerModule.ModuleName;

        /// <summary>The statistics report the worker inbox pair when the module declares one, and <c>null</c> otherwise.</summary>
        [Fact(DisplayName = "Queue statistics report the worker pair when it is declared")]
        public async Task StatisticsReportTheWorkerPair()
        {
            await using var provider = await StartAsync();
            await using var withoutWorker = await StartAsync(withWorker: false);
            await WorkerInbox(provider).PublishMessageAsync(new Workers.DoWork("pending"), CancellationToken.None);

            var statistics = await Dispatcher(provider).SendQueryAsync(new GetQueueStatisticsQuery(Module));
            var without = await Dispatcher(withoutWorker).SendQueryAsync(new GetQueueStatisticsQuery(Module));

            Assert.Equal(1, statistics.WorkerInbox?.Count);
            Assert.Equal(0, statistics.WorkerPoisonQueue?.Count);
            Assert.Equal(0, statistics.Inbox.Count);
            Assert.Null(without.WorkerInbox);
            Assert.Null(without.WorkerPoisonQueue);
        }

        /// <summary>The worker inbox and its poison queue can be peeked.</summary>
        [Fact(DisplayName = "Peeking the worker queues returns their messages")]
        public async Task PeekReturnsTheWorkerQueuesMessages()
        {
            await using var provider = await StartAsync();
            await WorkerInbox(provider).PublishMessageAsync(new Workers.DoWork("peeked"), CancellationToken.None);
            await WorkerPoisonQueue(provider).PublishFailedMessageAsync(new Workers.DoWork("failed"), new InvalidOperationException("boom"), CancellationToken.None);

            var inbox = await Dispatcher(provider).SendQueryAsync(new PeekQueueMessagesQuery(Module, ModuleQueue.WorkerInbox));
            var poison = await Dispatcher(provider).SendQueryAsync(new PeekQueueMessagesQuery(Module, ModuleQueue.WorkerPoisonQueue));

            Assert.Contains("peeked", Assert.Single(inbox.Messages).Content, StringComparison.Ordinal);
            Assert.Contains("failed", Assert.Single(poison.Messages).Content, StringComparison.Ordinal);
        }

        /// <summary>
        /// Abandoning a worker inbox message moves it to the worker poison queue; requeueing it puts it back
        /// into the worker inbox, not the module's inbox.
        /// </summary>
        [Fact(DisplayName = "A worker message is abandoned to the worker poison queue and requeued to the worker inbox")]
        public async Task AbandonThenRequeueStaysInTheWorkerPair()
        {
            await using var provider = await StartAsync();
            var dispatcher = Dispatcher(provider);
            await WorkerInbox(provider).PublishMessageAsync(new Workers.DoWork("operator"), CancellationToken.None);
            var id = Assert.Single((await dispatcher.SendQueryAsync(new PeekQueueMessagesQuery(Module, ModuleQueue.WorkerInbox))).Messages).Id;

            var abandoned = await dispatcher.SendCommandAsync(new AbandonQueueMessageCommand(Module, ModuleQueue.WorkerInbox, id, "stuck"));
            var poisonId = Assert.Single((await dispatcher.SendQueryAsync(new PeekQueueMessagesQuery(Module, ModuleQueue.WorkerPoisonQueue))).Messages).Id;
            var requeued = await dispatcher.SendCommandAsync(new RequeueErrorMessageCommand(Module, ModuleQueue.WorkerPoisonQueue, poisonId));
            var statistics = await dispatcher.SendQueryAsync(new GetQueueStatisticsQuery(Module));

            Assert.True(abandoned.IsSuccess);
            Assert.True(requeued.IsSuccess);
            Assert.Equal(1, statistics.WorkerInbox?.Count);
            Assert.Equal(0, statistics.WorkerPoisonQueue?.Count);
            Assert.Equal(0, statistics.Inbox.Count);
            Assert.Equal(0, statistics.PoisonQueue.Count);
        }

        /// <summary>A worker poison queue message can be deleted, and the queue purged.</summary>
        [Fact(DisplayName = "The worker poison queue can be deleted from and purged")]
        public async Task DeleteAndPurgeTheWorkerPoisonQueue()
        {
            await using var provider = await StartAsync();
            var dispatcher = Dispatcher(provider);
            await WorkerPoisonQueue(provider).PublishFailedMessageAsync(new Workers.DoWork("first"), new InvalidOperationException("boom"), CancellationToken.None);
            await WorkerPoisonQueue(provider).PublishFailedMessageAsync(new Workers.DoWork("second"), new InvalidOperationException("boom"), CancellationToken.None);
            await WorkerPoisonQueue(provider).PublishFailedMessageAsync(new Workers.DoWork("third"), new InvalidOperationException("boom"), CancellationToken.None);
            var id = (await dispatcher.SendQueryAsync(new PeekQueueMessagesQuery(Module, ModuleQueue.WorkerPoisonQueue))).Messages[0].Id;

            var deleted = await dispatcher.SendCommandAsync(new DeleteErrorMessageCommand(Module, ModuleQueue.WorkerPoisonQueue, id));
            var afterDelete = await dispatcher.SendQueryAsync(new GetQueueStatisticsQuery(Module));
            var purged = await dispatcher.SendCommandAsync(new PurgeErrorQueueCommand(Module, ModuleQueue.WorkerPoisonQueue));
            var afterPurge = await dispatcher.SendQueryAsync(new GetQueueStatisticsQuery(Module));

            Assert.True(deleted.IsSuccess);
            Assert.Equal(2, afterDelete.WorkerPoisonQueue?.Count);
            Assert.True(purged.IsSuccess);
            Assert.Equal(0, afterPurge.WorkerPoisonQueue?.Count);
        }

        /// <summary>
        /// A request naming a worker queue of a module without a worker inbox is rejected, and only the worker
        /// poison queue - not the worker inbox - takes dead-letter requests.
        /// </summary>
        [Fact(DisplayName = "Worker queue requests are rejected when they do not apply")]
        public async Task WorkerQueueRequestsAreRejectedWhenTheyDoNotApply()
        {
            await using var withoutWorker = await StartAsync(withWorker: false);
            await using var provider = await StartAsync();

            var peek = await Assert.ThrowsAsync<MessageValidationException>(
                () => Dispatcher(withoutWorker).SendQueryAsync(new PeekQueueMessagesQuery(Module, ModuleQueue.WorkerInbox)).AsTask());
            var purge = await Dispatcher(withoutWorker).SendCommandAsync(new PurgeErrorQueueCommand(Module, ModuleQueue.WorkerPoisonQueue));
            var deleteFromInbox = await Dispatcher(provider).SendCommandAsync(new DeleteErrorMessageCommand(Module, ModuleQueue.WorkerInbox, "id"));
            var abandonFromPoison = await Dispatcher(provider).SendCommandAsync(new AbandonQueueMessageCommand(Module, ModuleQueue.WorkerPoisonQueue, "id", "why"));

            Assert.Contains("declares no worker inbox", Assert.Single(peek.Errors).Message, StringComparison.Ordinal);
            Assert.Equal(ResultCode.ValidationFailed, purge.Result);
            Assert.Equal(ResultCode.ValidationFailed, deleteFromInbox.Result);
            Assert.Equal(ResultCode.ValidationFailed, abandonFromPoison.Result);
        }

        /// <summary>A Worker's queues are administered like a Host's.</summary>
        [Fact(DisplayName = "A Worker's worker queues can be administered")]
        public async Task WorkerQueuesOfAWorkerCanBeAdministered()
        {
            await using var provider = await StartAsync(worker: true);
            await WorkerInbox(provider).PublishMessageAsync(new Workers.DoWork("pending"), CancellationToken.None);

            var statistics = await Dispatcher(provider).SendQueryAsync(new GetQueueStatisticsQuery(Module));

            Assert.Equal(1, statistics.WorkerInbox?.Count);
        }

        private static IPolochonDispatcher Dispatcher(IServiceProvider provider) => provider.GetRequiredService<IPolochonDispatcher>();

        private static ModuleBase WorkerModule(IServiceProvider provider) => provider.GetServices<IModularModule>().OfType<Workers.WorkerModule>().Single();

        private static IInboxWriter WorkerInbox(IServiceProvider provider) => WorkerModule(provider).ServiceProvider.GetRequiredKeyedService<IInboxWriter>(PolochonQueueKeys.Worker);

        private static IPoisonQueue WorkerPoisonQueue(IServiceProvider provider) => WorkerModule(provider).ServiceProvider.GetRequiredKeyedService<IPoisonQueue>(PolochonQueueKeys.Worker);

        private static async Task<ServiceProvider> StartAsync(bool withWorker = true, bool worker = false)
        {
            var services = new ServiceCollection().AddLogging();
            _ = services.AddPolochon(p =>
            {
                _ = p.Declare<Workers.WorkerModule>(m =>
                {
                    var declaration = m.WithTestDurableInbox().WithQueueAdministration<AllowAll>();
                    return withWorker ? declaration.WithWorker(w => w.WithTestDurableInbox()) : declaration;
                });
                _ = worker ? p.Worker<Workers.WorkerModule>() : p.Host<Workers.WorkerModule>(h => h.WithoutInboxProcessing());
            });
            var provider = services.BuildServiceProvider();
            await provider.GetServices<IHostedService>().OfType<LifecycleService>().Single().StartAsync(CancellationToken.None);
            return provider;
        }

        /// <summary>Allows every queue administration request.</summary>
        private sealed class AllowAll : IQueueAdministrationPolicy
        {
            public ValueTask<IReadOnlyList<ValidationError>> ValidateAsync(IQueueAdministrationRequest request, CancellationToken cancellationToken)
                => ValueTask.FromResult<IReadOnlyList<ValidationError>>([]);
        }
    }
}
