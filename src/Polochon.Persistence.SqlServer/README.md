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
builder.Services.AddModule<OrdersModule>()
    .WithSqlServer<OrdersModule, OrdersDbContext>(builder.Configuration.GetConnectionString("Orders")!);
```

`WithSqlServer` runs after the module's own `ConfigureAdditionalServices`, so it always wins. It replaces the module's context registrations, which assumes one `DbContext` type per module.

## Resolving the connection string per scope

The other overload resolves the connection string from the module's services each time a context is created, e.g. from configuration or a per-tenant resolver:

```csharp
builder.Services.AddModule<OrdersModule>()
    .WithSqlServer<OrdersModule, OrdersDbContext>(
        services => services.GetRequiredService<ITenantConnectionStrings>().For("orders"),
        sqlServer => sqlServer.EnableRetryOnFailure());
```

The factory it registers is scoped (EF Core's default is singleton), so the callback may depend on scoped services.

## SQL Server options

Both overloads take an optional `Action<SqlServerDbContextOptionsBuilder>` for SQL Server-specific settings: retry on failure, command timeout, migrations assembly, and so on.

## Related packages

- `Polochon.Messaging.SqlServer` maps a durable, transactional outbox and error queue into the same `DbContext`.

See the [repository's README](https://github.com/Shinboku-io/polochon#readme) for the unit of work and repositories built on that context.
