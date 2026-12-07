using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Messaging.Administration;
using Polochon.Abstractions.Modules;
using Polochon.Tests.Workers;
using Xunit;

namespace Polochon.Messaging.SqlServer.Tests
{
    /// <summary>
    /// End to end over SQL Server, for a module declaring a SQL Server worker inbox
    /// (<c>WithWorker(w => w.WithSqlServerInbox&lt;TContext&gt;())</c>, tables mapped by
    /// <see cref="ModelBuilderExtensions.AddPolochonWorkerInbox"/>): a Host sends a worker message through its
    /// SQL outbox, the event bus relays it to the worker inbox table, and a Worker in another process drains
    /// it. Skipped unless <see cref="SqlServerFixture.ConnectionStringVariable"/> is set.
    /// </summary>
    public sealed class SqlServerWorkerInboxTests : IClassFixture<SqlServerFixture>, IAsyncLifetime
    {
        private readonly SqlServerFixture fixture;

        /// <summary>Initializes a new instance of the <see cref="SqlServerWorkerInboxTests"/> class.</summary>
        /// <param name="fixture">The test database.</param>
        public SqlServerWorkerInboxTests(SqlServerFixture fixture)
        {
            this.fixture = fixture;
        }

        /// <inheritdoc/>
        public async ValueTask InitializeAsync()
        {
            fixture.RequireSqlServer();
            _ = await fixture.ExecuteAsync(
                $"DELETE FROM {SqlServerFixture.Table}; DELETE FROM {SqlServerFixture.ErrorTable}; DELETE FROM {SqlServerFixture.InboxTable}; DELETE FROM {SqlServerFixture.PoisonTable}; DELETE FROM {SqlServerFixture.WorkerInboxTable}; DELETE FROM {SqlServerFixture.WorkerPoisonTable};");
        }

        /// <inheritdoc/>
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        /// <summary>
        /// The worker message goes from the Host's outbox table to the worker inbox table, through the event bus,
        /// then a Worker without the event bus handles it with a service only it registers, and deletes the row.
        /// </summary>
        [Fact(DisplayName = "A worker message goes from a SQL outbox to a SQL worker inbox, drained by a Worker")]
        public async Task WorkerMessageGoesThroughSqlServerToAWorker()
        {
            await using var web = await StartAsync(p => Declare(p).Host<WorkerModule>(h => h.WithoutInboxProcessing()));
            await using var job = await StartAsync(p => Declare(p).WithoutEventBus().Worker<WorkerModule>());

            using (var scope = Module(web).ServiceProvider.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<IWorkerMessageSender>().SendAsync(new DoWork("scale up"), CancellationToken.None);
            }

            await web.GetRequiredService<EventBus>().RelayPendingMessagesAsync();
            var row = Assert.Single(await ReadWorkerRowsAsync());
            Assert.Contains(nameof(DoWork), row.MessageType, StringComparison.Ordinal);
            Assert.NotNull(Assert.Single(await fixture.ReadRowsAsync()).ProcessedAt);
            Assert.Empty(await fixture.ReadInboxRowsAsync());

            var results = await job.DrainWorkersAsync();

            Assert.Equal(new InboxDrainResult(1, 0), Assert.Single(results).Value);
            Assert.Equal(["scale up"], Module(job).GetRequiredService<WorkLog>().Done);
            Assert.Empty(await ReadWorkerRowsAsync());
            Assert.Null(Module(web).GetService<WorkLog>());
        }

        /// <summary>
        /// An invalid worker message moves to the worker poison table, in the same statement; requeued from
        /// there, it goes back to the worker inbox table, not the inbox table.
        /// </summary>
        [Fact(DisplayName = "A poisoned worker message moves to the worker poison table and is requeued to the worker inbox table")]
        public async Task PoisonedWorkerMessageIsRequeuedToTheWorkerInboxTable()
        {
            await using var job = await StartAsync(p => Declare(p).WithoutEventBus().Worker<WorkerModule>());
            var worker = Module(job);
            await worker.ServiceProvider.GetRequiredKeyedService<IInboxWriter>(PolochonQueueKeys.Worker).PublishMessageAsync(new DoWork("poison"), CancellationToken.None);

            var result = Assert.Single(await job.DrainWorkersAsync()).Value;

            Assert.Equal(1, result.DeadLettered);
            Assert.Empty(await ReadWorkerRowsAsync());
            await using (var context = await fixture.CreateContextAsync())
            {
                var poison = Assert.Single(await context.Set<WorkerPoisonRecord>().AsNoTracking().ToListAsync());
                Assert.Contains(nameof(PoisonMessageException), poison.Error, StringComparison.Ordinal);
                Assert.Empty(await context.Set<PoisonRecord>().AsNoTracking().ToListAsync());
            }

            var dispatcher = job.GetRequiredService<IPolochonDispatcher>();
            var id = Assert.Single((await dispatcher.SendQueryAsync(new PeekQueueMessagesQuery(WorkerModule.ModuleName, ModuleQueue.WorkerPoisonQueue))).Messages).Id;
            var requeued = await dispatcher.SendCommandAsync(new RequeueErrorMessageCommand(WorkerModule.ModuleName, ModuleQueue.WorkerPoisonQueue, id));
            var statistics = await dispatcher.SendQueryAsync(new GetQueueStatisticsQuery(WorkerModule.ModuleName));

            Assert.True(requeued.IsSuccess);
            _ = Assert.Single(await ReadWorkerRowsAsync());
            Assert.Empty(await fixture.ReadInboxRowsAsync());
            Assert.Equal(1, statistics.WorkerInbox?.Count);
            Assert.Equal(0, statistics.WorkerPoisonQueue?.Count);
        }

        /// <summary>The worker inbox pair reports its tables as the module's worker queues, apart from its inbox pair.</summary>
        [Fact(DisplayName = "The SQL Server worker inbox pair reports its tables")]
        public async Task WorkerPairReportsItsTables()
        {
            await using var web = await StartAsync(p => Declare(p).Host<WorkerModule>(h => h.WithoutInboxProcessing()));

            var locations = Module(web).GetRequiredService<IEnumerable<QueueLocation>>().ToDictionary(x => x.Queue, x => x.Address);

            Assert.EndsWith($"/{OutboxTestDbContext.Schema}.{ModelBuilderExtensions.DefaultWorkerInboxTableName}", locations[ModuleQueue.WorkerInbox], StringComparison.Ordinal);
            Assert.EndsWith($"/{OutboxTestDbContext.Schema}.{ModelBuilderExtensions.DefaultWorkerPoisonTableName}", locations[ModuleQueue.WorkerPoisonQueue], StringComparison.Ordinal);
            Assert.EndsWith($"/{OutboxTestDbContext.Schema}.{ModelBuilderExtensions.DefaultInboxTableName}", locations[ModuleQueue.Inbox], StringComparison.Ordinal);
        }

        private static WorkerModule Module(IServiceProvider services)
            => services.GetServices<IModularModule>().OfType<WorkerModule>().Single();

        private static async Task<ServiceProvider> StartAsync(Action<PolochonBuilder> configure)
        {
            var services = new ServiceCollection();
            _ = services.AddLogging();
            _ = services.AddPolochon(configure);
            var provider = services.BuildServiceProvider();
            await provider.GetServices<IHostedService>().Single(x => x.GetType().Name == "LifecycleService").StartAsync(CancellationToken.None);
            return provider;
        }

        private async Task<List<WorkerInboxRecord>> ReadWorkerRowsAsync()
        {
            await using var context = await fixture.CreateContextAsync();
            return await context.Set<WorkerInboxRecord>().AsNoTracking().OrderBy(x => x.Sequence).ToListAsync();
        }

        /// <summary>The declaration every process applies: the three queue pairs in the shared database.</summary>
        private PolochonBuilder Declare(PolochonBuilder p)
        {
            var contexts = fixture.Services.GetRequiredService<IDbContextFactory<OutboxTestDbContext>>();
            return p.Declare<WorkerModule>(m => m
                .ConfigureInfrastructure((s, _, _) => s.AddSingleton(contexts))
                .WithSqlServerQueues<OutboxTestDbContext>()
                .WithWorker(w => w.WithSqlServerInbox<OutboxTestDbContext>())
                .WithQueueAdministration<AllowAll>());
        }

        /// <summary>Allows every queue administration request.</summary>
        private sealed class AllowAll : IQueueAdministrationPolicy
        {
            public ValueTask<IReadOnlyList<ValidationError>> ValidateAsync(IQueueAdministrationRequest request, CancellationToken cancellationToken)
                => ValueTask.FromResult<IReadOnlyList<ValidationError>>([]);
        }
    }
}
