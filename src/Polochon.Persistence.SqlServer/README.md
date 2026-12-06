# Polochon.Persistence.SqlServer

Makes SQL Server the EF Core provider of a Polochon module's `DbContext`. A module registers its context with a default provider (often in memory while it has no database yet); this package swaps that provider for SQL Server from the host's startup code, so the module itself never hard-codes a connection string.

It is module-level only: each module owns its `DbContext`, and two modules can use different databases.

## Install

```sh
dotnet add package Polochon.Persistence.SqlServer
```

## Quick start

The module registers its context through a factory, as `UnitOfWork<TContext>` expects:

```csharp
protected override void ConfigureAdditionalServices(IServiceCollection services)
{
    services.AddDbContextFactory<OrdersDbContext>(options => options.UseInMemoryDatabase("Orders"), ServiceLifetime.Scoped);
}
```

The host then points it at SQL Server:

```csharp
builder.Services.AddPolochon(p => p
    .Host<OrdersModule>(h => h.WithSqlServer<OrdersDbContext>(builder.Configuration.GetConnectionString("Orders")!)));
```

Here `OrdersModule` is a local module (hosted, not declared). A declared module gets its database on its declaration instead, so every process that knows the module applies it: `p.Declare<OrdersModule>(m => m.WithSqlServer<OrdersDbContext>(connectionString))`. See the repository's README, "Declaring and running modules", for the full rules.

`WithSqlServer` runs after the module's own `ConfigureAdditionalServices`, so it always wins. It replaces the module's context registrations, which assumes one `DbContext` type per module.

## The module's default schema

A context registered with `WithSqlServer` gets the module's name in snake_case as its default schema (`OrderHistory` → `order_history`): its own tables and Polochon's queue tables alike, so modules sharing a database keep apart. It is only a default: a `modelBuilder.HasDefaultSchema(...)` in `OnModelCreating`, a `ToTable(name, schema)` or a queue table naming option's `Schema` wins. Two modules sharing a context type each get their own model.

`dotnet ef` builds the context without the module, so give its design-time factory the module too:

```csharp
internal sealed class OrdersDbContextFactory : IDesignTimeDbContextFactory<OrdersDbContext>
{
    public OrdersDbContext CreateDbContext(string[] args)
        => new(new DbContextOptionsBuilder<OrdersDbContext>()
            .UseSqlServer("Server=.;Database=Orders;Integrated Security=true")
            .UsePolochonModule(OrdersModule.ModuleName)       // same default schema as at runtime
            .Options);
}
```

Without it, migrations would put the tables in `dbo` while the module uses its own schema. When the module starts, it fails if its context's migrations put a table in another schema than its model does, saying how to fix it. EF Core's migrations history table (`__EFMigrationsHistory`) does not follow the default schema: it stays in the database user's default schema unless `MigrationsHistoryTable` names one.

## Resolving the connection string per scope

The other overload resolves the connection string from the module's services each time a context is created, e.g. from configuration or a per-tenant resolver:

```csharp
builder.Services.AddPolochon(p => p
    .Host<OrdersModule>(h => h.WithSqlServer<OrdersDbContext>(
        services => services.GetRequiredService<ITenantConnectionStrings>().For("orders"),
        sqlServer => sqlServer.EnableRetryOnFailure())));
```

The factory it registers is scoped (EF Core's default is singleton), so the callback may depend on scoped services.

## SQL Server options

Both overloads take an optional `Action<SqlServerDbContextOptionsBuilder>` for SQL Server-specific settings: retry on failure, command timeout, migrations assembly, and so on.

## Related packages

- `Polochon.Messaging.SqlServer` maps a durable, transactional outbox and a durable inbox, each with its dead-letter queue, and a worker inbox pair into the same `DbContext`.

See the [repository's README](https://github.com/Shinboku-io/polochon#readme) for the unit of work and repositories built on that context.
