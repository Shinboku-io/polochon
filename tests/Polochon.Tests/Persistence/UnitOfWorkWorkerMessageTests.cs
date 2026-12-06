using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.CQRS;
using Polochon.Abstractions.Messaging;
using Polochon.Mediation;
using Polochon.Messaging;
using Polochon.Persistence;
using Polochon.Tests.Domain;
using Polochon.Tests.Workers;
using Xunit;

namespace Polochon.Tests.Persistence
{
    /// <summary>
    /// Tests for the worker messages a <see cref="UnitOfWork{TContext}"/> collects from its entities
    /// (<see cref="IWorkerMessageSource"/>): checked by the module's <see cref="IWorkerMessageSender"/>
    /// before anything is saved, then saved through the outbox with the changes.
    /// </summary>
    public sealed class UnitOfWorkWorkerMessageTests
    {
        /// <summary>A worker message raised on an aggregate reaches the outbox once the changes are saved, after the events.</summary>
        [Fact(DisplayName = "A worker message raised by an entity is published to the outbox after the commit")]
        public async Task WorkerMessageIsPublishedAfterTheCommit()
        {
            var outbox = new RecordingOutbox();
            var factory = CreateFactory(nameof(WorkerMessageIsPublishedAfterTheCommit));
            await using var unitOfWork = new UnitOfWork<UnitOfWorkTestDbContext>(factory, outbox, Publisher(), Sender(outbox));
            var aggregate = new TestAggregate();
            aggregate.Send(new DoWork("work"));
            aggregate.Raise(new TestIntegrationEvent("event"));
            unitOfWork.Context.Aggregates.Add(aggregate);

            await unitOfWork.CommitAsync();

            Assert.Collection(
                outbox.Published,
                first => Assert.Equal("event", Assert.IsType<TestIntegrationEvent>(first).Payload),
                second => Assert.Equal("work", Assert.IsType<DoWork>(second).Payload));
            Assert.Empty(aggregate.WorkerMessages);
            await using var check = await factory.CreateDbContextAsync();
            Assert.True(await check.Aggregates.AnyAsync(x => x.Identifier == aggregate.Identifier));
        }

        /// <summary>
        /// A worker message the module cannot send fails the commit before anything is saved: neither the
        /// changes nor any message.
        /// </summary>
        [Fact(DisplayName = "A worker message the module cannot send fails the commit and saves nothing")]
        public async Task WorkerMessageTheModuleCannotSendSavesNothing()
        {
            var outbox = new RecordingOutbox();
            var factory = CreateFactory(nameof(WorkerMessageTheModuleCannotSendSavesNothing));
            var sender = new FixedSender(MessageValidation.Invalid("module 'x' declares no worker inbox."));
            await using var unitOfWork = new UnitOfWork<UnitOfWorkTestDbContext>(factory, outbox, Publisher(), sender);
            var aggregate = new TestAggregate();
            aggregate.Send(new DoWork("work"));
            aggregate.Raise(new TestIntegrationEvent("event"));
            unitOfWork.Context.Aggregates.Add(aggregate);

            var exception = await Assert.ThrowsAsync<InvalidWorkerMessageException>(() => unitOfWork.CommitAsync());

            Assert.Contains("declares no worker inbox", exception.Message, StringComparison.Ordinal);
            Assert.Empty(outbox.Published);
            await using var check = await factory.CreateDbContextAsync();
            Assert.False(await check.Aggregates.AnyAsync());
        }

        /// <summary>A unit of work created without the module's sender cannot send worker messages: the commit fails.</summary>
        [Fact(DisplayName = "A unit of work without a worker message sender refuses worker messages")]
        public async Task UnitOfWorkWithoutSenderRefusesWorkerMessages()
        {
            var outbox = new RecordingOutbox();
            var factory = CreateFactory(nameof(UnitOfWorkWithoutSenderRefusesWorkerMessages));
            await using var unitOfWork = new UnitOfWork<UnitOfWorkTestDbContext>(factory, outbox, Publisher());
            var aggregate = new TestAggregate();
            aggregate.Send(new DoWork("work"));
            unitOfWork.Context.Aggregates.Add(aggregate);

            var exception = await Assert.ThrowsAsync<InvalidWorkerMessageException>(() => unitOfWork.CommitAsync());

            Assert.Contains(nameof(IWorkerMessageSender), exception.Message, StringComparison.Ordinal);
            Assert.Empty(outbox.Published);
        }

        /// <summary>A transactional outbox gets the worker messages with the events, added to the context before it is saved.</summary>
        [Fact(DisplayName = "A transactional outbox saves worker messages in the commit's transaction")]
        public async Task TransactionalOutboxSavesWorkerMessagesWithTheChanges()
        {
            var outbox = new RecordingTransactionalOutbox();
            var factory = CreateFactory(nameof(TransactionalOutboxSavesWorkerMessagesWithTheChanges));
            var sender = new FixedSender(MessageValidation.Valid);
            await using var unitOfWork = new UnitOfWork<UnitOfWorkTestDbContext>(factory, outbox, Publisher(), sender);
            var aggregate = new TestAggregate();
            aggregate.Raise(new TestIntegrationEvent("event"));
            aggregate.Send(new DoWork("work"));
            unitOfWork.Context.Aggregates.Add(aggregate);

            await unitOfWork.CommitAsync();

            Assert.Equal(["add:event", "add:work:work", "committed"], outbox.Calls);
        }

        /// <summary>
        /// The worker messages of a commit whose changes could not be saved are discarded by a rollback: the
        /// next commit does not send them.
        /// </summary>
        [Fact(DisplayName = "A rollback after a failed commit discards its worker messages")]
        public async Task RollbackDiscardsTheWorkerMessages()
        {
            var outbox = new RecordingOutbox();
            var services = new ServiceCollection();
            var interceptor = new SwitchableFailure { Failing = true };
            _ = services.AddDbContextFactory<UnitOfWorkTestDbContext>(options => options
                .UseInMemoryDatabase(nameof(RollbackDiscardsTheWorkerMessages))
                .AddInterceptors(interceptor));
            var factory = services.BuildServiceProvider().GetRequiredService<IDbContextFactory<UnitOfWorkTestDbContext>>();
            await using var unitOfWork = new UnitOfWork<UnitOfWorkTestDbContext>(factory, outbox, Publisher(), Sender(outbox));
            var aggregate = new TestAggregate();
            aggregate.Send(new DoWork("lost with the failed commit"));
            unitOfWork.Context.Aggregates.Add(aggregate);
            _ = await Assert.ThrowsAsync<InvalidOperationException>(() => unitOfWork.CommitAsync());

            interceptor.Failing = false;
            await unitOfWork.RollbackAsync();
            unitOfWork.Context.Aggregates.Add(new TestAggregate());
            await unitOfWork.CommitAsync();

            Assert.Empty(outbox.Published);
        }

        /// <summary>
        /// The module's sender accepts a worker message only when the module declares a worker inbox and
        /// handles its type, and the outbox can store it.
        /// </summary>
        [Fact(DisplayName = "The worker message sender checks the worker inbox, the handler and the outbox")]
        public void SenderChecksTheWorkerInboxTheHandlerAndTheOutbox()
        {
            var outbox = new RecordingOutbox();
            var withoutInbox = new WorkerMessageSender(outbox, new WorkerMessageRoute("module", hasWorkerInbox: false, new HashSet<Type> { typeof(DoWork) }));
            var withInbox = Sender(outbox);

            Assert.Contains("declares no worker inbox", withoutInbox.Validate(new DoWork("x")).Reason, StringComparison.Ordinal);
            Assert.Contains("has no worker message handler", withInbox.Validate(new OtherWork()).Reason, StringComparison.Ordinal);
            Assert.True(withInbox.Validate(new DoWork("x")).IsValid);
        }

        /// <summary>The sender is required by the constructor taking one.</summary>
        [Fact(DisplayName = "The unit of work constructor taking a sender rejects a null one")]
        public void ConstructorRejectsANullSender()
            => Assert.Throws<ArgumentNullException>(() => new UnitOfWork<UnitOfWorkTestDbContext>(
                CreateFactory(nameof(ConstructorRejectsANullSender)),
                new RecordingOutbox(),
                Publisher(),
                (IWorkerMessageSender)null!));

        private static WorkerMessageSender Sender(IOutboxWriter outbox)
            => new(outbox, new WorkerMessageRoute("module", hasWorkerInbox: true, new HashSet<Type> { typeof(DoWork) }));

        private static INotificationPublisher Publisher()
        {
            var services = new ServiceCollection();
            _ = services.AddDispatcher(Type.EmptyTypes);
            return services.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<INotificationPublisher>();
        }

        private static IDbContextFactory<UnitOfWorkTestDbContext> CreateFactory(string databaseName)
        {
            var services = new ServiceCollection();
            _ = services.AddDbContextFactory<UnitOfWorkTestDbContext>(options => options.UseInMemoryDatabase(databaseName));
            return services.BuildServiceProvider().GetRequiredService<IDbContextFactory<UnitOfWorkTestDbContext>>();
        }

        /// <summary>A worker message no handler handles.</summary>
        private sealed record OtherWork : IWorkerMessage;

        /// <summary>Makes <c>SaveChanges</c> fail while <see cref="Failing"/> is set.</summary>
        private sealed class SwitchableFailure : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
        {
            public bool Failing { get; set; }

            public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
                Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
                Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
                CancellationToken cancellationToken = default)
                => Failing ? throw new InvalidOperationException("SaveChanges failed (test).") : base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        /// <summary>A sender validating every worker message the same way; the unit of work never sends through it.</summary>
        private sealed class FixedSender(MessageValidation validation) : IWorkerMessageSender
        {
            public MessageValidation Validate(IWorkerMessage message) => validation;

            public ValueTask SendAsync(IWorkerMessage message, CancellationToken cancellationToken) => throw new NotSupportedException();
        }
    }
}
