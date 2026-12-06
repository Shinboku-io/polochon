# Polochon

The core of the Polochon kernel for building modular monoliths in .NET: a CQRS mediator, modules with their own isolated DI container, and the cross-cutting concerns every module gets without setup (logging, telemetry, feature flags, persistence, messaging).

- **Mediator:** `IPolochonDispatcher` routes each query and command to the module that handles it. Callers never reference the owning module.
- **Modules:** `ModuleBase` gives each module a private `IServiceCollection`/`IServiceProvider`. Its handlers are found by scanning its assemblies.
- **Persistence:** the EF Core `UnitOfWork<TContext>` and `GenericRepository<T, TIdentifier>`, dispatching domain events and saving integration events on commit.
- **Modules over several processes:** each module is declared once, with its infrastructure, and run where it runs, as a Host (requests and inbox) or a Worker (its worker inbox); every other process knows it as a facade.
- **Messaging:** an outbox, an event bus and an inbox per module, plus a worker inbox when declared, each queue with its dead-letter queue, all monitorable, with administration queries and commands for a dashboard. A Host's message pump processes its inbox; a Worker job drains its worker inbox once.

## Install

```sh
dotnet add package Polochon
```

## Quick start

```csharp
// The host
builder.Services.AddPolochon(p => p.Host<GreetingModule>());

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

## Declaring and running modules

`AddPolochon(p => ...)`, called once per host, describes every module the host knows:

```csharp
builder.Services.AddPolochon(p => p
    // Every host applies a module's declaration: its infrastructure.
    .Declare<OrdersModule>(m => m
        .WithAzureQueueInbox(ordersInbox)                         // Polochon.Messaging.AzureQueue
        .WithSqlServer<OrdersDbContext>(connectionString)          // Polochon.Persistence.SqlServer
        .WithSqlServerOutbox<OrdersDbContext>()                    // Polochon.Messaging.SqlServer
        .WithQueueAdministration<OperatorsOnlyPolicy>())           // let a dashboard manage its queues
    // Only the host running the module configures what applies where it runs (its inbox pump is on by default).
    .Host<OrdersModule>(h => h
        .WithOptions(ordersOptions)                                // settings, inside the module
        .WithFeatureManagement()                                   // the host's feature flags
        .ConfigureModule((services, module, host) => services.AddSingleton<IClock, SystemClock>())));
```

- Declared and run, as a Host (`p.Host<T>`) or a Worker (`p.Worker<T>`, which processes the module's worker inbox only), a module runs with its declaration; never both ways in one process. Declared only, it is a **facade**: this process's event bus delivers the events it handles to its inbox, and refuses its commands and queries. Hosted only, it is a **local** module, with in-memory queues by default, for a host that runs the event bus and knows no facade. A queue pair a declaration does not choose is in memory.
- **Every host must know every module.** Write the declarations once, in an extension method on `PolochonBuilder`, and call it from every host.
- `p.WithoutEventBus()` leaves relaying to another process: the modules run here then need durable outboxes.
- Misconfigurations fail at startup, naming the module: a queue replaced on the host of a declared module, an in-memory worker inbox, an in-memory inbox nothing reads where the event bus runs, several handlers for one worker message type, and more. Then the host logs one line per module: how it runs here, where its queues are, and who relays its outbox.

## Messaging

Integration events raised by an aggregate go to the module's outbox when its unit of work commits. The event bus relays them to the inbox of every module that handles them, at least once, and never drops one silently: a message leaves a queue only once delivered or handled, or after being written to that queue's dead-letter queue (the outbox's error queue, the inbox's poison queue).

- **Monitoring:** `IOutboxMonitor` (and its `ErrorQueue`), `IInboxMonitor` and `IPoisonQueueMonitor`, resolved from the module, count, page through, abandon, delete, requeue and purge messages.
- **Administration:** `GetQueueStatisticsQuery`, `PeekQueueMessagesQuery`, `AbandonQueueMessageCommand`, `DeleteErrorMessageCommand`, `RequeueErrorMessageCommand` and `PurgeErrorQueueCommand` go through `IPolochonDispatcher` to the module they name. A module rejects them until `WithQueueAdministration<TPolicy>()` gives it the application's `IQueueAdministrationPolicy`.
- **Inbox processing:** a Host's message pump, on by default, processes its module's inbox until the process stops. With `WithoutInboxProcessing()`, the inbox is processed elsewhere or on request: `host.RunInboxDrainAsync()` is the whole program of a job that drains the inboxes once and returns an exit code; `DrainInboxesAsync()` and `DrainInboxAsync<TModule>()` drain from a running host.
- **Worker messages:** a module sends itself `IWorkerMessage`s (from its entities, `IWorkerMessageSender` or `IntegrationEventToWorkerMessageHandler<,>`); the event bus relays them to its own worker inbox (`m.WithWorker(...)`), and a Worker runs each through the module's message pipeline (behaviors, validators), as a command, to its one `IWorkerMessageHandler<T>`, which returns a `CommandResult`: `host.RunWorkerAsync()` drains once and returns an exit code, `DrainWorkersAsync()` drains from a running host, `WithContinuousProcessing()` processes until the process stops.

The default queues are in memory, except the worker inbox pair, always durable. Durable ones come in the same pairs, each pair in one technology: `Polochon.Messaging.SqlServer` (the outbox pair, the inbox pair and the worker inbox pair) and `Polochon.Messaging.AzureQueue` (the inbox pair and the worker inbox pair).

## Related packages

| Package | Adds |
|---|---|
| `Polochon.Abstractions` | The contracts alone, for a module's domain and application layers |
| `Polochon.Serilog` | Serilog logging, for the host or one module |
| `Polochon.Persistence.SqlServer` | SQL Server as a module's EF Core provider |
| `Polochon.Messaging.SqlServer` | A durable, transactional outbox and a durable inbox, each with its dead-letter queue, in SQL Server |
| `Polochon.Messaging.AzureQueue` | A durable inbox and its poison queue in Azure Storage Queues |
| `Polochon.Validation.FluentValidation` | FluentValidation validators as message validators |
| `Polochon.FeatureManagement.Azure` | Feature flags from Azure App Configuration |
| `Polochon.Telemetry.OpenTelemetry` / `.AzureMonitor` | Export of traces, metrics and logs |

The full guide, including deployment patterns, the unit of work, repositories, feature flags and telemetry, is in the [repository's README](https://github.com/Shinboku-io/polochon#readme), and working samples are in its [`samples`](https://github.com/Shinboku-io/polochon/tree/master/samples) folder.
