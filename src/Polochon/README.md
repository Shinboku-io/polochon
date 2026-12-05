# Polochon

The core of the Polochon kernel for building modular monoliths in .NET: a CQRS mediator, modules with their own isolated DI container, and the cross-cutting concerns every module gets without setup (logging, telemetry, feature flags, persistence, messaging).

- **Mediator:** `IPolochonDispatcher` routes each query and command to the module that handles it. Callers never reference the owning module.
- **Modules:** `ModuleBase` gives each module a private `IServiceCollection`/`IServiceProvider`. Its handlers are found by scanning its assemblies.
- **Persistence:** the EF Core `UnitOfWork<TContext>` and `GenericRepository<T, TIdentifier>`, dispatching domain events and saving integration events on commit.
- **Messaging:** an outbox, an event bus and an inbox per module, all monitorable, with administration queries and commands for a dashboard.

## Install

```sh
dotnet add package Polochon
```

## Quick start

```csharp
// The host
builder.Services.AddPolochon();
builder.Services.AddModule<GreetingModule>();

// A query and its handler, in the module's assembly
public sealed record EchoQuery(string Message) : IQuery<string>;

public sealed class EchoQueryHandler : IQueryHandler<EchoQuery, string>
{
    public ValueTask<string> HandleAsync(EchoQuery query, CancellationToken cancellationToken)
        => ValueTask.FromResult(query.Message.ToUpperInvariant());
}

// The module: its name, and the assemblies holding its handlers
internal sealed class GreetingModule : ModuleBase
{
    public GreetingModule()
        : base("greeting", [typeof(EchoQuery).Assembly])
    {
    }

    protected override void ConfigureAdditionalServices(IServiceCollection services)
    {
        // The module's own services, invisible to the host and to other modules.
    }
}

// Anywhere in the host
var echoed = await dispatcher.SendQueryAsync(new EchoQuery("hello"), cancellationToken);
```

Commands follow the same shape with `ICommand` and `ICommandHandler<TCommand>`, and return a `CommandResult`: expected failures (a validator, a `BusinessRuleException`) become a failed result carrying a `ResultCode`, never an exception. Each message is handled in a DI scope of its own, so return fully resolved objects.

## Configuring a module

`AddModule<TModule>()` returns a builder that extension packages and callers chain onto:

```csharp
builder.Services.AddModule<OrdersModule>()
    .WithOptions(ordersOptions)                                   // settings, inside the module
    .WithFeatureManagement()                                      // the host's feature flags
    .WithAutoInboxProcessing()                                        // handle the events delivered to it
    .WithQueueAdministration<OrdersModule, OperatorsOnlyPolicy>() // let a dashboard manage its queues
    .ConfigureModule((services, module, host) => services.AddSingleton<IClock, SystemClock>());
```

## Messaging

Integration events raised by an aggregate go to the module's outbox when its unit of work commits. The event bus relays them to the inbox of every module that handles them, at least once, and never drops one silently: a message leaves a queue only once delivered or handled, or after being written to the module's error queue.

- **Monitoring:** `IOutboxMonitor`, `IInboxMonitor` and `IPoisonQueueMonitor`, resolved from the module, count, page through, abandon, delete, requeue and purge messages.
- **Administration:** `GetQueueStatisticsQuery`, `PeekQueueMessagesQuery`, `AbandonQueueMessageCommand`, `DeleteErrorMessageCommand`, `RequeueErrorMessageCommand` and `PurgeErrorQueueCommand` go through `IPolochonDispatcher` to the module they name. A module rejects them until `WithQueueAdministration<TModule, TPolicy>()` gives it the application's `IQueueAdministrationPolicy`.
- **Several processes:** `AddInboxFacade<TModule>()` registers a module hosted in another process, so this process's event bus writes the module's events to its persistent inbox without hosting it.

The default queues are in memory. Durable ones come from `Polochon.Messaging.SqlServer` (outbox, error queue) and `Polochon.Messaging.AzureQueue` (inbox, error queue).

## Related packages

| Package | Adds |
|---|---|
| `Polochon.Abstractions` | The contracts alone, for a module's domain and application layers |
| `Polochon.Serilog` | Serilog logging, for the host or one module |
| `Polochon.Persistence.SqlServer` | SQL Server as a module's EF Core provider |
| `Polochon.Messaging.SqlServer` | A durable, transactional outbox and error queue in SQL Server |
| `Polochon.Messaging.AzureQueue` | A durable inbox and error queue in Azure Storage Queues |
| `Polochon.Validation.FluentValidation` | FluentValidation validators as message validators |
| `Polochon.FeatureManagement.Azure` | Feature flags from Azure App Configuration |
| `Polochon.Telemetry.OpenTelemetry` / `.AzureMonitor` | Export of traces, metrics and logs |

The full guide, including the unit of work, repositories, feature flags and telemetry, is in the [repository's README](https://github.com/Shinboku-io/polochon#readme).
