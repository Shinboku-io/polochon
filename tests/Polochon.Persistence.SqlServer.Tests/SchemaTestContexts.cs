using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Polochon.Persistence.SqlServer.Tests
{
    /// <summary>The one entity of the schema tests' contexts.</summary>
    public sealed class Widget
    {
        /// <summary>Gets or sets the widget's key.</summary>
        public int Id { get; set; }
    }

    /// <summary>A context setting no default schema, and without migrations.</summary>
    public class WidgetDbContext(DbContextOptions options) : DbContext(options)
    {
        /// <summary>Gets the widgets.</summary>
        public DbSet<Widget> Widgets => Set<Widget>();
    }

    /// <summary>A context setting no default schema, whose migrations put <c>Widgets</c> in <c>dbo</c>: made before 0.10.</summary>
    public sealed class LegacyDbContext(DbContextOptions<LegacyDbContext> options) : WidgetDbContext(options);

    /// <summary>A context keeping <c>dbo</c> explicitly, whose migrations put <c>Widgets</c> there.</summary>
    public sealed class KeptDbContext(DbContextOptions<KeptDbContext> options) : WidgetDbContext(options)
    {
        /// <inheritdoc/>
        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => _ = modelBuilder.HasDefaultSchema("dbo");
    }

    /// <summary>A context setting no default schema, whose migrations were made with <c>UsePolochonModule("Catalog")</c>.</summary>
    public sealed class CurrentDbContext(DbContextOptions<CurrentDbContext> options) : WidgetDbContext(options);

    /// <summary>The migrations snapshot of <see cref="LegacyDbContext"/>: <c>Widgets</c> in no schema, so <c>dbo</c>.</summary>
    [DbContext(typeof(LegacyDbContext))]
    internal sealed class LegacyDbContextModelSnapshot : ModelSnapshot
    {
        /// <inheritdoc/>
        protected override void BuildModel(ModelBuilder modelBuilder) => SchemaSnapshots.Widgets(modelBuilder, defaultSchema: null);
    }

    /// <summary>The migrations snapshot of <see cref="KeptDbContext"/>: <c>Widgets</c> in <c>dbo</c>.</summary>
    [DbContext(typeof(KeptDbContext))]
    internal sealed class KeptDbContextModelSnapshot : ModelSnapshot
    {
        /// <inheritdoc/>
        protected override void BuildModel(ModelBuilder modelBuilder) => SchemaSnapshots.Widgets(modelBuilder, defaultSchema: "dbo");
    }

    /// <summary>The migrations snapshot of <see cref="CurrentDbContext"/>: <c>Widgets</c> in <c>catalog</c>.</summary>
    [DbContext(typeof(CurrentDbContext))]
    internal sealed class CurrentDbContextModelSnapshot : ModelSnapshot
    {
        /// <inheritdoc/>
        protected override void BuildModel(ModelBuilder modelBuilder) => SchemaSnapshots.Widgets(modelBuilder, defaultSchema: "catalog");
    }

    /// <summary>Builds a snapshot's model the way <c>dotnet ef migrations add</c> writes it.</summary>
    internal static class SchemaSnapshots
    {
        /// <summary>The <see cref="Widget"/> table, in the given default schema.</summary>
        /// <param name="modelBuilder">The snapshot's model builder.</param>
        /// <param name="defaultSchema">The snapshot's default schema, or <c>null</c> for none.</param>
        public static void Widgets(ModelBuilder modelBuilder, string? defaultSchema)
        {
            if (defaultSchema is not null)
            {
                _ = modelBuilder.HasDefaultSchema(defaultSchema);
            }

            _ = modelBuilder.Entity("Polochon.Persistence.SqlServer.Tests.Widget", b =>
            {
                _ = b.Property<int>("Id");
                _ = b.HasKey("Id");
                _ = b.ToTable("Widgets");
            });
        }
    }
}
