using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Polochon.Abstractions.Domain;
using Polochon.Persistence;
using Polochon.Tests.Domain;
using Xunit;

namespace Polochon.Tests.Persistence
{
    /// <summary>
    /// Tests for <see cref="ModelConfigurationBuilderExtensions.AddPolochonConventions"/>: aggregates
    /// need no per-entity <c>IgnoreRaisedEvents()</c> for their event collections to stay unmapped.
    /// </summary>
    public sealed class PolochonConventionsTests
    {
        /// <summary>With the conventions, an aggregate's event collections are explicitly ignored, without any per-entity call.</summary>
        [Fact(DisplayName = "AddPolochonConventions ignores the event collections of every aggregate")]
        public void ConventionsIgnoreEventCollections()
        {
            using var context = new ConventionsDbContext(useConventions: true);

            var entity = DesignTimeEntity(context);

            Assert.NotNull(entity.FindIgnoredConfigurationSource(nameof(IDomainEventSource.DomainEvents)));
            Assert.NotNull(entity.FindIgnoredConfigurationSource(nameof(IIntegrationEventSource.IntegrationEvents)));
            Assert.Equal([nameof(TestAggregate.Identifier)], context.Model.FindEntityType(typeof(TestAggregate))!.GetMembers().Select(x => x.Name));
        }

        /// <summary>
        /// Without them, EF Core 10 happens to leave the collections out too (their element types
        /// are interfaces), but nothing says so: the conventions make it explicit.
        /// </summary>
        [Fact(DisplayName = "Without the conventions, nothing explicitly ignores the event collections")]
        public void WithoutConventionsNothingIgnoresThem()
        {
            using var context = new ConventionsDbContext(useConventions: false);

            Assert.Null(DesignTimeEntity(context).FindIgnoredConfigurationSource(nameof(IDomainEventSource.DomainEvents)));
        }

        private static IConventionEntityType DesignTimeEntity(DbContext context)
            => (IConventionEntityType)context.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(TestAggregate))!;

        /// <summary>Guards against a missing builder.</summary>
        [Fact(DisplayName = "AddPolochonConventions without a builder throws")]
        public void AddPolochonConventionsWithoutBuilderThrows()
            => Assert.Throws<ArgumentNullException>(() => ((ModelConfigurationBuilder)null!).AddPolochonConventions());

        /// <summary>A context mapping <see cref="TestAggregate"/> with only its key: no <c>IgnoreRaisedEvents()</c>.</summary>
        private sealed class ConventionsDbContext : DbContext
        {
            private readonly bool useConventions;

            public ConventionsDbContext(bool useConventions)
                : base(new DbContextOptionsBuilder<ConventionsDbContext>()
                    .UseInMemoryDatabase($"conventions-{Guid.NewGuid():N}")
                    .EnableServiceProviderCaching(false)
                    .Options)
            {
                this.useConventions = useConventions;
            }

            protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
            {
                if (useConventions)
                {
                    _ = configurationBuilder.AddPolochonConventions();
                }
            }

            protected override void OnModelCreating(ModelBuilder modelBuilder)
                => modelBuilder.Entity<TestAggregate>().HasKey(x => x.Identifier);
        }
    }
}
