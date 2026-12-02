using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;
using Polochon.Abstractions.Modules;
using Polochon.Mediation;
using Polochon.Modules;
using Polochon.Persistence;
using Xunit;

namespace Polochon.Messaging.SqlServer.Tests
{
    /// <summary>
    /// Tests for <see cref="ServiceRegister.WithSqlServerOutbox"/>, option validation, and the
    /// transactional write path - none of which need a SQL Server.
    /// </summary>
    public sealed class ServiceRegisterTests
    {
        /// <summary>The module's outbox, writer and reader all become the same SQL Server outbox.</summary>
        [Fact]
        public async Task WithSqlServerOutbox_ReplacesTheModulesInMemoryOutbox()
        {
            var services = new ServiceCollection();
            _ = services.AddModule<OutboxTestModule>().WithSqlServerOutbox<OutboxTestModule, OutboxTestDbContext>();

            await using var provider = services.BuildServiceProvider();
            var module = (OutboxTestModule)provider.GetRequiredService<IModularModule>();
            await module.InitializeAsync();

            var outbox = Assert.IsType<SqlServerOutbox<OutboxTestDbContext>>(module.GetRequiredService<IOutbox>());
            Assert.Same(outbox, module.GetRequiredService<IOutboxWriter>());
            Assert.Same(outbox, module.GetRequiredService<IOutboxReader>());
            Assert.Same(outbox, module.Outbox);
        }

        /// <summary>Invalid options fail at registration, not when the outbox is first used.</summary>
        [Theory]
        [InlineData(nameof(SqlServerOutboxOptions.LeaseDuration))]
        [InlineData(nameof(SqlServerOutboxOptions.Retention))]
        [InlineData(nameof(SqlServerOutboxOptions.CleanupInterval))]
        [InlineData(nameof(SqlServerOutboxOptions.IdlePollInterval))]
        [InlineData(nameof(SqlServerOutboxOptions.CleanupBatchSize))]
        [InlineData(nameof(SqlServerOutboxOptions.ClaimBatchSize))]
        [InlineData(nameof(SqlServerOutboxOptions.AttemptWarningThreshold))]
        [InlineData(nameof(SqlServerOutboxOptions.RetryDelay))]
        [InlineData(nameof(SqlServerOutboxOptions.MaxRetryDelay))]
        public void WithSqlServerOutbox_RejectsInvalidOptions(string invalid)
        {
            var options = invalid switch
            {
                nameof(SqlServerOutboxOptions.LeaseDuration) => new SqlServerOutboxOptions { LeaseDuration = TimeSpan.FromMilliseconds(1500) },
                nameof(SqlServerOutboxOptions.Retention) => new SqlServerOutboxOptions { Retention = TimeSpan.FromSeconds(-1) },
                nameof(SqlServerOutboxOptions.CleanupInterval) => new SqlServerOutboxOptions { CleanupInterval = TimeSpan.Zero },
                nameof(SqlServerOutboxOptions.IdlePollInterval) => new SqlServerOutboxOptions { IdlePollInterval = TimeSpan.FromSeconds(-1) },
                nameof(SqlServerOutboxOptions.CleanupBatchSize) => new SqlServerOutboxOptions { CleanupBatchSize = 0 },
                nameof(SqlServerOutboxOptions.ClaimBatchSize) => new SqlServerOutboxOptions { ClaimBatchSize = 0 },
                nameof(SqlServerOutboxOptions.RetryDelay) => new SqlServerOutboxOptions { RetryDelay = TimeSpan.FromMilliseconds(500) },
                nameof(SqlServerOutboxOptions.MaxRetryDelay) => new SqlServerOutboxOptions { RetryDelay = TimeSpan.FromMinutes(1), MaxRetryDelay = TimeSpan.FromSeconds(30) },
                _ => new SqlServerOutboxOptions { AttemptWarningThreshold = 0 },
            };

            var builder = new ServiceCollection().AddModule<OutboxTestModule>();

            var exception = Assert.Throws<ArgumentOutOfRangeException>(() => builder.WithSqlServerOutbox<OutboxTestModule, OutboxTestDbContext>(options));
            Assert.Equal(invalid, exception.ParamName);
        }

        /// <summary>The documented defaults.</summary>
        [Fact]
        public void Options_HaveTheDocumentedDefaults()
        {
            var options = new SqlServerOutboxOptions();

            Assert.Equal(TimeSpan.FromMinutes(5), options.LeaseDuration);
            Assert.Equal(TimeSpan.FromDays(1), options.Retention);
            Assert.Equal(TimeSpan.FromMinutes(5), options.CleanupInterval);
            Assert.Equal(TimeSpan.FromSeconds(10), options.IdlePollInterval);
            Assert.Equal(500, options.CleanupBatchSize);
            Assert.Equal(50, options.ClaimBatchSize);
            Assert.Equal(5, options.AttemptWarningThreshold);
            Assert.Equal(TimeSpan.FromSeconds(5), options.RetryDelay);
            Assert.Equal(TimeSpan.FromMinutes(5), options.MaxRetryDelay);
        }

        /// <summary>The obsolete <c>MaxAttempts</c> still compiles, and now only sets the warning threshold.</summary>
        [Fact(DisplayName = "MaxAttempts forwards to the attempt warning threshold")]
        public void MaxAttemptsForwardsToWarningThreshold()
        {
#pragma warning disable CS0618 // Testing the obsolete member on purpose.
            var options = new SqlServerOutboxOptions { MaxAttempts = 9 };
            Assert.Equal(9, options.MaxAttempts);
#pragma warning restore CS0618
            Assert.Equal(9, options.AttemptWarningThreshold);
        }

        /// <summary>
        /// A unit of work saves its integration events as outbox rows in the same SaveChanges as
        /// its changes, and never publishes them after the commit.
        /// </summary>
        [Fact]
        public async Task UnitOfWork_SavesIntegrationEvents_AsOutboxRows_WithItsChanges()
        {
            using var provider = CreateInMemoryProvider(nameof(UnitOfWork_SavesIntegrationEvents_AsOutboxRows_WithItsChanges));
            var outbox = CreateOutbox(provider);
            var contextFactory = provider.GetRequiredService<IDbContextFactory<OutboxTestDbContext>>();

            await using (var unitOfWork = new UnitOfWork<OutboxTestDbContext>(contextFactory, outbox, provider.GetRequiredService<INotificationPublisher>()))
            {
                var aggregate = new OutboxTestAggregate();
                aggregate.Raise(new OutboxTestEvent("first"));
                aggregate.Raise(new OutboxTestEvent("second"));
                unitOfWork.Context.Aggregates.Add(aggregate);

                await unitOfWork.CommitAsync();
            }

            await using var context = await contextFactory.CreateDbContextAsync();
            Assert.Single(await context.Aggregates.ToListAsync());
            var rows = await context.Outbox.OrderBy(x => x.Sequence).ToListAsync();
            Assert.Equal(2, rows.Count);
            Assert.All(rows, row =>
            {
                Assert.Equal($"{typeof(OutboxTestEvent).FullName}, {typeof(OutboxTestEvent).Assembly.GetName().Name}", row.MessageType);
                Assert.NotEqual(Guid.Empty, row.MessageId);
                Assert.Null(row.ProcessedAt);
                Assert.Equal(0, row.Attempts);
            });
            Assert.Contains("\"first\"", rows[0].Payload, StringComparison.Ordinal);
            Assert.Contains("\"second\"", rows[1].Payload, StringComparison.Ordinal);
        }

        /// <summary>A context that does not map the outbox table is rejected with a clear message.</summary>
        [Fact]
        public async Task AddToContext_WhenTheTableIsNotMapped_Throws()
        {
            var services = new ServiceCollection();
            _ = services.AddDbContextFactory<OutboxTestDbContext>(o => o.UseInMemoryDatabase(nameof(AddToContext_WhenTheTableIsNotMapped_Throws)));
            _ = services.AddDbContextFactory<UnmappedDbContext>(o => o.UseInMemoryDatabase(nameof(AddToContext_WhenTheTableIsNotMapped_Throws)));
            await using var provider = services.BuildServiceProvider();
            var outbox = new SqlServerOutbox<UnmappedDbContext>(
                provider.GetRequiredService<IServiceScopeFactory>(),
                new SqlServerOutboxOptions(),
                new RecordingErrorQueue(),
                NullLogger<SqlServerOutbox<UnmappedDbContext>>.Instance);
            await using var context = await provider.GetRequiredService<IDbContextFactory<UnmappedDbContext>>().CreateDbContextAsync();

            var exception = Assert.Throws<InvalidOperationException>(() => outbox.AddToContext(context, [new OutboxTestEvent("x")]));
            Assert.Contains("AddPolochonOutbox", exception.Message, StringComparison.Ordinal);
        }

        /// <summary>Rows added to another context's table would never be relayed: rejected.</summary>
        [Fact]
        public async Task AddToContext_WithAnotherContextType_Throws()
        {
            var services = new ServiceCollection();
            _ = services.AddDbContextFactory<UnmappedDbContext>(o => o.UseInMemoryDatabase(nameof(AddToContext_WithAnotherContextType_Throws)));
            await using var provider = services.BuildServiceProvider();
            var outbox = CreateOutbox(provider);
            await using var context = await provider.GetRequiredService<IDbContextFactory<UnmappedDbContext>>().CreateDbContextAsync();

            _ = Assert.Throws<InvalidOperationException>(() => outbox.AddToContext(context, [new OutboxTestEvent("x")]));
        }

        /// <summary>Only messages this outbox read can be settled by it.</summary>
        [Fact]
        public async Task CompleteAsync_WithAMessageFromAnotherOutbox_Throws()
        {
            using var provider = CreateInMemoryProvider(nameof(CompleteAsync_WithAMessageFromAnotherOutbox_Throws));
            var outbox = CreateOutbox(provider);

            _ = await Assert.ThrowsAsync<ArgumentException>(
                () => outbox.CompleteAsync(new OutboxMessage(Guid.NewGuid(), new OutboxTestEvent("x"), 1), CancellationToken.None).AsTask());
        }

        private static ServiceProvider CreateInMemoryProvider(string databaseName)
        {
            var services = new ServiceCollection();
            _ = services.AddDbContextFactory<OutboxTestDbContext>(o => o.UseInMemoryDatabase(databaseName));
            _ = services.AddDispatcher(Type.EmptyTypes);
            return services.BuildServiceProvider();
        }

        private static SqlServerOutbox<OutboxTestDbContext> CreateOutbox(IServiceProvider provider)
            => new(
                provider.GetRequiredService<IServiceScopeFactory>(),
                new SqlServerOutboxOptions(),
                new RecordingErrorQueue(),
                NullLogger<SqlServerOutbox<OutboxTestDbContext>>.Instance);
    }
}
