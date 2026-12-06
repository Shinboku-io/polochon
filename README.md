# Shinboku Polochon

Open source .NET kernel for building modular monoliths: a CQRS mediator, isolated per-module DI containers, durable messaging between modules, and pluggable cross-cutting concerns (logging, telemetry, feature flags, validation).

- Hosted publicly on GitHub at `https://github.com/Shinboku-io/polochon.git`.
- Published as `Polochon.*` NuGet packages, each with a build for **.NET 10** (`net10.0`) and **.NET 11** (`net11.0`). A package's framework dependencies (`Microsoft.Extensions.*`, EF Core) follow the consumer's framework: `[10.0.x, 11.0.0)` on .NET 10, `[11.0.x, 12.0.0)` on .NET 11, so later servicing releases apply without a Polochon release.
- Consumable by applications through local source references during development and package references for released versions.

**Status:** pre-1.0 / alpha. Public APIs (including registration extension methods) may still change between releases.

## Packages

| Package | What it's for |
|---|---|
| `Polochon` | The core kernel: the `IPolochonDispatcher` mediator, `ModuleBase` (isolated per-module DI container), module registration (`AddPolochon(p => ...)`), the event bus and inbox processing, base logging, per-module telemetry (traces and metrics of every command and query), module feature flags (`WithFeatureManagement()`), and the EF Core `UnitOfWork<TContext>`/`GenericRepository<T, TIdentifier>` persistence layer. |
| `Polochon.Abstractions` | Shared contracts with no implementation: the CQRS interfaces (`IQuery`, `ICommand`, handlers, ...), the module interfaces (`IModularModule` and the module builders), the messaging and queue-monitoring interfaces, and the domain-modeling base types (`Entity<TIdentifier>`, `ValueObject`, `IDomainEvent`/`IIntegrationEvent`). Reference this from a module's application/domain layer if it shouldn't depend on the kernel implementation. |
| `Polochon.Messaging.AzureQueue` | A durable inbox (and poison queue) for a module, in Azure Storage Queues: what other processes deliver its events to; and a durable worker inbox pair. |
| `Polochon.Messaging.SqlServer` | A durable, transactional outbox (and its error queue), a durable inbox (and its poison queue) and a worker inbox pair for a module, in its own SQL Server database: integration events are saved with the module's changes and relayed at least once. |
| `Polochon.Persistence.SqlServer` | Swaps a module's default EF Core provider for SQL Server. |
| `Polochon.FeatureManagement.Azure` | Makes an Azure App Configuration store the source of the host's feature flags (endpoint, identity, labels, refresh, Key Vault) - host-level only, so none of that plumbing reaches modules. |
| `Polochon.Telemetry.OpenTelemetry` | Exports the host's and every module's traces, metrics and logs through OpenTelemetry (OTLP, e.g. to the .NET Aspire dashboard or a collector, and console). |
| `Polochon.Telemetry.AzureMonitor` | Adds Azure Monitor (Application Insights) as an exporter of that OpenTelemetry pipeline. |
| `Polochon.Serilog` | Swaps Polochon's default console logging for Serilog - at the host level, or independently per module. |
| `Polochon.Validation.FluentValidation` | Runs a module's FluentValidation validators as Polochon message validators, reporting the first failure as a `ResultCode`. |

Working samples, from a monolith to one process per module, are in [`samples/`](samples/README.md).

## Quickstart

### 1. Install

```sh
dotnet add package Polochon
```

### 2. Define a query (or command) and its handler

```csharp
using Polochon.Abstractions.CQRS;

public record EchoQuery : IQuery<EchoResult>
{
    public string Message { get; init; } = string.Empty;
}

public record EchoResult
{
    public string Message { get; init; } = string.Empty;
}

public sealed class EchoQueryHandler : IQueryHandler<EchoQuery, EchoResult>
{
    public async ValueTask<EchoResult> HandleAsync(EchoQuery query, CancellationToken cancellationToken)
    {
        await Task.Delay(10, cancellationToken); // do the actual work here
        return new EchoResult { Message = query.Message.ToUpperInvariant() };
    }
}
```

Commands follow the same shape with `ICommand`/`ICommand<TResponse>` and `ICommandHandler<>`/`ICommandHandler<,>`. Every command has a result: `ICommand` and `ICommandHandler<TCommand>` are aliases of `ICommand<CommandResult>` and `ICommandHandler<TCommand, CommandResult>`. A `ResultCode` of zero or more reports a success (`ResultCode.Ok`, or a business success code returned with `CommandResult.Success(code)`), a negative one a failure; a failure raised by a validator carries every validation error in `CommandResult.Errors`. Fire-and-forget events use `INotification`/`INotificationHandler<>` and are published through `INotificationPublisher` - unlike a query or command, a notification may have zero, one, or many handlers, and publishing to zero is a normal no-op, not a failure.

### 3. Create a module

Each module owns a fully isolated `IServiceCollection`/`IServiceProvider` - nothing outside the module (not even the host) can see or resolve its internal services directly.

```csharp
using Polochon.Modules;

internal sealed class GreetingModule : ModuleBase
{
    public GreetingModule()
        : base("greeting", [typeof(EchoQuery).Assembly])
    {
    }
}
```

The assembly passed to the base constructor is scanned (by reflection, once, at startup) for `IQueryHandler<,>`, `ICommandHandler<>`/`ICommandHandler<,>`, `INotificationHandler<>`, `IWorkerMessageHandler<>` and `IMessageValidator<,>` implementations, which are wired up automatically - no manual registration needed for handlers (worker message handlers and their validators only where the module runs as a Worker). A module registers its own services by overriding `ConfigureAdditionalServices`, and those only a Worker needs by overriding `ConfigureWorkerServices`.

### 4. Register the module

```csharp
var builder = WebApplication.CreateBuilder(args); // or Host.CreateApplicationBuilder(args)

builder.Services.AddPolochon(p => p.Host<GreetingModule>());
```

`AddPolochon` registers the host-level `IPolochonDispatcher` (it routes every query/command to whichever module can handle it), the event bus, and Polochon's base logging pipeline (a console provider via `Microsoft.Extensions.Logging`). It is called once per host, and describes every module the host knows: see [Declaring and running modules](#declaring-and-running-modules).

A module type is usually `internal`. Its assembly then exposes a public extension method naming it, which keeps the type out of the host's view:

```csharp
public static class GreetingRegistration
{
    public static PolochonBuilder HostGreeting(this PolochonBuilder polochon, Action<IHostedModuleBuilder>? configure = null)
        => polochon.Host<GreetingModule>(configure);
}

// Program.cs
builder.Services.AddPolochon(p => p.HostGreeting());
```

### 5. Send a query from anywhere in the host

```csharp
public sealed class GreetingEndpoint
{
    private readonly IPolochonDispatcher dispatcher;

    public GreetingEndpoint(IPolochonDispatcher dispatcher)
    {
        this.dispatcher = dispatcher;
    }

    public async Task<EchoResult> Get(string message, CancellationToken cancellationToken)
        => await dispatcher.SendQueryAsync(new EchoQuery { Message = message }, cancellationToken);
}
```

`IPolochonDispatcher` finds the module that can handle the query and routes to it - callers never need to know, or reference, which module owns a given query or command.

## Declaring and running modules

Modules talk to each other through integration events (see [Persistence](#persistence-unit-of-work-domain-and-integration-events)): a module writes them to its **outbox**, the **event bus** relays them to the **inbox** of every module handling them, and each module processes its inbox. In one process, all of this can live in memory. Split over several processes, each process must know where every module's queues are, and which modules it runs. `AddPolochon(p => ...)` says both, with three verbs:

| Verb | What it says | Where it applies |
|---|---|---|
| `p.Declare<TModule>(m => ...)` | The module's **infrastructure**: its queues and database. | In every process that knows the module. |
| `p.Host<TModule>(h => ...)` | This process runs the module as a **Host**: its commands, queries and inbox. | Here only. |
| `p.Worker<TModule>(w => ...)` | This process runs the module as a **Worker**: its worker inbox only. | Here only. |

A process runs a module in one way at most: Host and Worker of the same module in one process are refused, so the work that needs a Worker's rights runs apart from the processes serving requests. Different modules may run in different ways in one process.

### Declare: a module's queues and database

A module has up to three **queue pairs**, each a queue and its dead-letter queue, always of one technology:

| Pair | Holds | Memory | SQL Server (`Polochon.Messaging.SqlServer`) | Azure Storage Queues (`Polochon.Messaging.AzureQueue`) | Your own |
|---|---|---|---|---|---|
| **Outbox** and its error queue | What the module publishes: integration events and worker messages | the default | `m.WithSqlServerOutbox<TContext>()` | - | - |
| **Inbox** and its poison queue | Integration events other modules publish | the default | `m.WithSqlServerInbox<TContext>()` | `m.WithAzureQueueInbox(options)` | `m.WithDurableInbox(...)` |
| **Worker inbox** and its poison queue | The module's own worker messages | never | `m.WithWorker(w => w.WithSqlServerInbox<TContext>())` | `m.WithWorker(w => w.WithAzureQueueInbox(options))` | `m.WithWorker(w => w.WithDurableInbox(...))` |

- **Memory unless declared.** A pair the declaration does not choose is the in-memory one: a module declared with nothing (`p.Declare<TModule>()`) runs on in-memory queues, like a module that is not declared.
- **The worker inbox pair exists only when declared, and is always durable**: `WithWorker` offers durable inboxes only. A worker message waits there for a Worker process, which may not be running yet.
- `m.WithSqlServerQueues<TContext>()` declares both SQL Server pairs, outbox and inbox. `m.WithSqlServer<TContext>(connectionString)` (`Polochon.Persistence.SqlServer`) gives the module its database.

Write the declarations once, in an extension method on `PolochonBuilder`, and call it from every host:

```csharp
// Shared by every host, e.g. in a project of its own:
public static PolochonBuilder AddShopModules(this PolochonBuilder p, ShopSettings settings)
{
    // One instance for every module: queue names left unset follow the module's name.
    var queues = new PersistentInboxOptions { QueueEndpoint = settings.QueueEndpoint };

    return p
        .Declare<CatalogModule>(m => m
            .WithAzureQueueInbox(queues)                            // catalog-inbox, catalog-poison
            .WithSqlServer<CatalogDbContext>(settings.CatalogDatabase)
            .WithSqlServerOutbox<CatalogDbContext>())
        .Declare<NotificationsModule>(m => m
            .WithSqlServer<NotificationsDbContext>(settings.NotificationsDatabase)
            .WithSqlServerQueues<NotificationsDbContext>()          // outbox and inbox pairs, schema notifications
            .WithWorker(w => w.WithAzureQueueInbox(queues)));       // notifications-worker, notifications-worker-poison
}
```

**Every host MUST know every module**, as a module it runs or as a facade. An event bus delivers a new message to the modules it knows that handle the event: a module it does not know is not a destination, and never gets that event. (A message already retried for a module keeps it: an event bus that does not know that module retries the message for it, logging an error, until one that knows it relays it.)

### Host: requests and the inbox

`p.Host<TModule>(h => ...)` runs the module's commands and queries in this process, and processes its inbox with a **message pump**, on by default. What applies only where it runs goes on the builder: `WithoutInboxProcessing`, `WithInboxProcessing(options)`, `WithOptions`, `WithFeatureManagement`, `ConfigureModule`. See [Inbox processing](#inbox-processing).

A Host never processes the module's worker inbox, and never registers its worker message handlers or worker-only services.

### Worker: the worker inbox

`p.Worker<TModule>(w => ...)` runs the module as a Worker: it processes the module's worker inbox only, never its inbox. The module must be declared with a worker inbox. Its container gets what no Host has: the module's worker message handlers and their validators, and the services of its `ConfigureWorkerServices`, e.g. a client holding a secret.

By default a Worker drains once, as a job does: `return await host.RunWorkerAsync();` is the whole program. It starts the host, drains the worker inbox of every Worker, relays once when the host runs the event bus, stops the host, and returns an exit code: `0` every message handled, `1` a message failed or a queue could not be used, `2` it could not run (e.g. a startup check failed, or no module runs as a Worker). `services.DrainWorkersAsync()` drains from a host already running. `w.WithContinuousProcessing()` processes the worker inbox until the process stops instead, e.g. in a long-running container. See [Workers and worker messages](#workers-and-worker-messages).

### Three kinds of module

| Declared | Run here | The module is | In this process |
|---|---|---|---|
| Yes | Host or Worker | **run** | It runs with its declaration's infrastructure. |
| Yes | No | a **facade** | It doesn't run. The event bus delivers the events it handles to its inbox, and its worker messages to its worker inbox; its commands and queries are refused, naming the module. |
| No | Host | **local** | It runs, known to this process only, with in-memory queues by default (or others, configured on its host builder), and no worker inbox. |

A facade is how a process knows a module it doesn't run. It knows which integration events the module handles from the handlers declared in the module's assemblies, without building them: none of its handlers, `ConfigureAdditionalServices` or `OnInitializedAsync` run, so its services and configuration are not needed here (its constructor's dependencies still are). Only its declaration runs: its inbox and worker inbox, so the event bus delivers to them like to any other module, completing an outbox message once every destination has it and retrying a failed write for that destination only; and its outbox, so an event bus host can relay what the module, running elsewhere, wrote to a durable outbox. A facade's queues can still be administered (see [Message lifecycle](#message-lifecycle-outbox-event-bus-inbox)).

### Deployment patterns

1. **Monolith.** One process hosts every module and runs the event bus. The modules can be local (`p.Host<T>()` alone): in-memory queues, nothing to declare. Declare them only to make their queues durable. A module with worker message handlers cannot be local: declare it with a worker inbox, and run a Worker for it in another process. See [`samples/Monolith`](samples/Monolith/README.md).
2. **Web host and workers.** One or several web hosts run the modules as Hosts and run the event bus, which relays every module's durable outbox, its facades' included. Each worker job runs one module as a Worker, `WithoutEventBus()`. Several processes read the same outbox or inbox safely: a message is leased while it is handled. Consequences: a web host relaying for the jobs needs the rights to write to every module's queues, and must keep at least one instance running; when none runs, nothing is relayed, and what the jobs publish waits in their outboxes.
3. **Web host, event bus host and workers.** The web hosts and the jobs run their modules `WithoutEventBus()`. One event bus host runs no module at all: every module is a facade there, and its event bus relays every module's durable outbox. Since outbox messages are leased, moving the relay from the web hosts to such a host is a configuration change. Deploy it first when a module is added: until it knows the module, the events it relays do not go to it. See [`samples/Microservices`](samples/Microservices/README.md) and [`samples/Worker`](samples/Worker/README.md).

Whichever process relays, a worker must not trust a message for being in its worker inbox: a process that can write to the outbox can write anything there. Validate each secured action in the Worker (its validators run in its pipeline), and carry who asked for it in the message.

### Checks

When `AddPolochon` runs:

- `AddPolochon` is called once per host; a module is declared once, and run once, as a Host or a Worker, never both.
- A Worker's module is declared with a worker inbox (`WithWorker`).
- A local module needs a self-contained host: one that runs the event bus and knows no facade. Other processes would not know it.

When the host starts, a module fails, naming itself, when:

- it is declared and its Host's or Worker's callbacks replace a queue its declaration set: configure infrastructure in `Declare`, which every process applies;
- it is declared with a durable inbox and the in-memory poison queue. A custom durable inbox (`WithDurableInbox`) needs a durable poison queue of the same technology, registered with `ConfigureInfrastructure` before it;
- its worker inbox or worker poison queue is an in-memory one: the worker inbox pair is always durable;
- it is a facade or a Worker in a process running the event bus, and its inbox is the in-memory one: nothing would read the events delivered there;
- it runs (Host or Worker) in a process `WithoutEventBus()` and its outbox is the in-memory one, which the process relaying it could not read;
- it is local and has worker message handlers: declare it with a worker inbox and run a Worker for it;
- it has several handlers for one worker message type: like a command, a worker message has one;
- a queue maps to nothing (e.g. a SQL Server queue whose tables its context does not map), or its context's migrations put a table in another schema than its model does (see [Queue names and schemas](#queue-names-and-schemas));
- two modules have the same name, or two queues the same address: two modules, or two pairs of one module, never share a queue.

### The startup line

Once every module has started, the host logs one line per module (Information, structured: `Module`, `Mode`, `Outbox`, `Relay`, `Inbox`, `WorkerInbox`) saying how this process runs it, where each of its queue pairs is, and who relays its outbox:

```text
Module notifications: Worker (worker inbox drained on request); outbox SQL Server sql01/shop/notifications.OutboxMessages (errors sql01/shop/notifications.OutboxErrors), relayed by another process; inbox SQL Server sql01/shop/notifications.InboxMessages (poison sql01/shop/notifications.PoisonMessages); worker inbox Azure Storage Queue acct.queue.core.windows.net/notifications-worker (poison acct.queue.core.windows.net/notifications-worker-poison)
```

The mode is `Host (inbox pump on)`, `Host (inbox pump off, drained on request)`, `Worker (worker inbox drained on request)`, `Worker (worker inbox processed continuously)` or `facade`. Queues are named by the location their implementation reports (never a credential), `memory` for the in-memory ones, or by their type when a custom queue reports none. The outbox is `relayed here` where the process runs the event bus, `relayed by another process` otherwise. Check it after a deployment: an inbox nothing processes, or an outbox nothing relays, fills up silently.

### Queue names and schemas

Infrastructure names default to the module's name (`ModuleNames.ToKebabCase` and `ToSnakeCase`: `OrderHistory` becomes `order-history` and `order_history`):

- **Azure Storage queues** left unnamed in `PersistentInboxOptions` are `{module}-inbox` and `{module}-poison` for the inbox pair, `{module}-worker` and `{module}-worker-poison` for the worker inbox pair. So one options instance holding only `QueueEndpoint` serves every module: each gets a copy with its own names. Names are checked against Azure's rules when the module starts; set them explicitly when the module's name does not fit.
- **SQL Server**: a context registered with `WithSqlServer` gets the module's name in snake_case as its default schema, for its own tables and Polochon's (`OutboxMessages`, `OutboxErrors`, `InboxMessages`, `PoisonMessages`, `WorkerMessages`, `WorkerPoisonMessages`), unless its `OnModelCreating` calls `HasDefaultSchema`. `dotnet ef` builds the context without the module: call `UsePolochonModule(moduleName)` in its design-time factory (`IDesignTimeDbContextFactory`), so migrations use the same schema. A module fails at startup when its migrations disagree with its model.

Polochon never creates queues or tables: provision them with your infrastructure and migrations. Two modules, or two pairs of one module, sharing a queue fail at startup.

### Inbox processing

A Host processes its module's inbox with a **message pump**, on by default: it reads the inbox when the process starts, each time this process delivers to it, and, for a durable inbox, every second (`h.WithInboxProcessing(new InboxProcessingOptions { Clock = ... })` tunes it). An in-memory inbox is not polled: only this process delivers to it.

Turn the pump off with `h.WithoutInboxProcessing()` where another process handles the module's events, or to process the inbox on request, e.g. in a job started when the inbox has messages (an Azure Container Apps job scaled by KEDA on the queue):

- `host.RunInboxDrainAsync()` is the whole program of such a job: it starts the host, drains the inbox of every Host whose pump is off, relays what their handlers published, stops the host, and returns the exit code (`0` every message handled, `1` a message failed or a queue could not be used, `2` it could not run, or no Host has its pump off);
- `services.DrainInboxesAsync()` does the same on a host already started, and returns each module's result;
- `services.DrainInboxAsync<TModule>()` drains one module's inbox.

A drain relays only when the host runs the event bus, and refuses a facade, a Worker, or a Host whose pump is on. For work that needs rights the processes serving requests must not have, prefer a Worker over an inbox drain job: the inbox stays with the Hosts, and only the secured work moves.

### Workers and worker messages

Some work needs rights the processes serving requests must not have: sending mail with a service's key, restarting a server. A module records that work as a **worker message** (`IWorkerMessage`), which only a **Worker** of the same module handles. Where the work runs stays internal to the module: other modules still only see its commands, queries and integration events.

| Message | Who receives it | When |
|---|---|---|
| `IDomainEvent` | the module itself | in the commit, in this process |
| `IIntegrationEvent` | the other modules handling it | later, through the outbox and their inboxes |
| `IWorkerMessage` | the module itself, in a Worker | later, through the outbox and **its own** worker inbox |

Worker messages are immutable records whose types stay in the module's own assembly, never in its contracts. To do worker work in reaction to another module's event, it takes **two hops**: the event goes to the module's inbox, where a Host maps it to a worker message; the outbox then relays the worker message to the module's worker inbox.

```csharp
// In the module's assembly: the worker message, its mapping from an event, its validator and its handler.
internal sealed record SendOrderConfirmation(Guid OrderId, string ItemName, int Quantity) : IWorkerMessage;

internal sealed class OrderPlacedHandler(IWorkerMessageSender sender)
    : IntegrationEventToWorkerMessageHandler<OrderPlaced, SendOrderConfirmation>(sender)
{
    protected override SendOrderConfirmation Map(OrderPlaced e) => new(e.OrderId, e.ItemName, e.Quantity);
}

internal sealed class SendOrderConfirmationHandler(IOrderConfirmationSender mail) : IWorkerMessageHandler<SendOrderConfirmation>
{
    public async ValueTask<CommandResult> HandleAsync(SendOrderConfirmation message, CancellationToken cancellationToken = default)
    {
        await mail.SendAsync(message.OrderId, message.ItemName, message.Quantity, cancellationToken);
        return CommandResult.Success();
    }
}

// In the module: what only a Worker registers.
protected override void ConfigureWorkerServices(IServiceCollection services)
    => services.AddSingleton<IOrderConfirmationSender, MailOrderConfirmationSender>();
```

- **Sending.** A command's entities raise worker messages (`AddWorkerMessage`, through `IWorkerMessageSource`): a unit of work built with the module's `IWorkerMessageSender` saves them through the outbox, in the commit's transaction. Elsewhere, `IWorkerMessageSender.SendAsync` writes one to the outbox at once, and `IntegrationEventToWorkerMessageHandler<TEvent, TMessage>` maps an integration event to one. The module must declare a worker inbox and handle the message's type, or sending throws `InvalidWorkerMessageException` (and a commit saves nothing).
- **Relaying.** The event bus relays a worker message to the worker inbox of the module that sent it, never to another module. A facade relays them too.
- **Handling.** A Worker handles each one like a command, in a DI scope of its own, as the system identity, through the module's message pipeline: the kernel's behaviors (telemetry, `CommandResult` reporting, user identity), the module's pipeline behaviors and validators (`IMessageValidator<TMessage, CommandResult>`), then its **one** `IWorkerMessageHandler<TMessage>`, which returns a `CommandResult`. A worker message is an `IMessage<CommandResult>`, not an `ICommand`: no dispatcher sends it. The handlers and their validators are found by the assembly scan, but registered only in Worker mode, with `ConfigureWorkerServices`: a Host builds none of them, so its container validates without the Worker's secrets.
- **Settlement.** Success completes the message. A validator's rejection, a `PoisonMessageException`, or a failed result that is a validation failure moves it to the worker poison queue: handling it again could never succeed. Any other failure (a failed result, or an exception, reported as `UNEXPECTED_ERROR`) leaves it in the worker inbox, retried later; several failures in a row stop the drain. Delivery is at least once: handle worker messages idempotently.
- **Queues.** In the module's container, the worker inbox pair is keyed services (`PolochonQueueKeys.Worker`) of the usual contracts: `IInbox`, `IInboxMonitor`, `IPoisonQueue`, `IPoisonQueueMonitor`. The SQL Server worker inbox's tables are mapped by `modelBuilder.AddPolochonWorkerInbox()`.

Use a worker message when the secured work belongs to the module itself (its data, its model). When it serves several modules, or has data of its own, make it a module of its own, reached through integration events; splitting one module in two only to cross a process boundary is what worker messages avoid.

## Message scope: return fully resolved objects

Every query or command sent to a module is handled in a DI scope of its own, created for that message and disposed as soon as it has been handled: its handler gets fresh scoped services (unit of work, `DbContext`, repositories...) instead of sharing them with any other message. A message a handler sends through its own injected `IPolochonDispatcher` stays in that same scope.

The consequence, implicit with aggregates but easy to miss: **whatever a module returns must be fully resolved before it leaves the handler**, because the context that produced it is gone by the time the caller reads it.

- **Materialize collections** - return an `IReadOnlyList<T>` built with `ToListAsync`, never an `IQueryable<T>`, a lazily evaluated `IEnumerable<T>` or an `IAsyncEnumerable<T>` still bound to the context.
- **Load everything the caller will read** - include the related data in the query (a specification, or `GenericRepository`'s `ApplyIncludes`). A navigation property left unloaded stays empty, and a lazy-loading proxy would throw `ObjectDisposedException`.
- **Never hand out scoped services** - no `DbContext`, unit of work or repository, not even wrapped in another object.
- **Treat returned aggregates as read-only snapshots** - they are detached from any unit of work, so changing one persists nothing. Changes go through a command. When the caller only displays data, prefer returning a dedicated read model or DTO over the aggregate itself.

## Logging

Every module gets Polochon's base logging (a console provider) automatically, with no setup required.

### Swap the whole app to Serilog

```sh
dotnet add package Polochon.Serilog
```

```csharp
using Polochon.Serilog;

builder.Services.AddPolochon(p => p.HostGreeting()).WithSerilog();

// or customize/extend Polochon's base Serilog configuration:
builder.Services.AddPolochon(p => p.HostGreeting()).WithSerilog(config => config
    .MinimumLevel.Warning());
```

(Add another sink, e.g. `dotnet add package Serilog.Sinks.Seq`, to call `.WriteTo.Seq(...)` here too - `Polochon.Serilog` only brings in the console sink by default.)

This also becomes the process-wide `Serilog.Log.Logger`.

### Swap just one module to Serilog

```csharp
builder.Services.AddPolochon(p => p.HostGreeting(h => h.WithSerilog()));
```

`WithSerilog()` is valid on a declaration too, where it also applies to the module's facades. Each module's Serilog logger is fully independent from the host's and from every other module's - configuring one module's logging never affects another module or the host, and it never touches the global `Serilog.Log.Logger`.

At either level, Serilog still hands every event to the other logging providers registered in the same container, such as OpenTelemetry's (see [Telemetry](#telemetry)). Polochon's base console provider is the exception: `WithSerilog()` removes it, since Serilog's own console sink replaces it.

## Configuring a module directly

Beyond the extension methods packages provide, any caller can queue its own configuration of a module's isolated container:

```csharp
builder.Services.AddPolochon(p => p.HostGreeting(h => h
    .ConfigureModule((moduleServices, module, hostServices) => moduleServices.AddSingleton<ISomething, Something>())));
```

- `ConfigureModule` (on `p.Host` and `p.Worker`) runs only where the module runs, in that mode, with full access to the module's services.
- `ConfigureInfrastructure` (on `p.Declare`) runs in every process that knows the module, facades included, so it must not depend on the module's own services.
- `Configure` exists on every builder; extension packages valid everywhere (`WithSerilog`, `WithOpenTelemetry`) build on it.
- `ConfigureHostServices` registers into the host's own collection instead, e.g. a hosted service tied to the module.

`module` is the module instance, as an `IModularModule`. The third argument is the host's root `IServiceProvider`, already built when the callback runs. Most callbacks ignore it (`_`); it exists for extensions that bridge one host-owned service into the module's isolated container - as `WithFeatureManagement()` does with the host's feature definitions. Take as little from the host as possible: the module container is isolated on purpose.

Callbacks run after the module's own `ConfigureAdditionalServices` (and, in a Worker, its `ConfigureWorkerServices`) and before its `IServiceProvider` is built: the declaration's first, then the Host's or Worker's, so a caller's configuration always has the final say over the module's own defaults. `WithOptions(settings)` hands the module a settings object of the host's, injectable as itself or as `IOptions<T>`.

## Feature flags

Feature flags use [Microsoft.FeatureManagement](https://learn.microsoft.com/azure/azure-app-configuration/feature-management-dotnet-reference). The host owns where flag definitions come from; a module only evaluates them:

```csharp
// Module: IFeatureManager / IVariantFeatureManager in the module's own container.
// Host: definitions from the "FeatureManagement" configuration section (appsettings, env vars...).
builder.Services
    .AddPolochon(p => p.HostGreeting(h => h.WithFeatureManagement()))
    .WithFeatureManagement();
```

```csharp
internal sealed class GreetQueryHandler : IQueryHandler<GreetQuery, string>
{
    private readonly IFeatureManager featureManager;

    public GreetQueryHandler(IFeatureManager featureManager)
    {
        this.featureManager = featureManager;
    }

    public async ValueTask<string> HandleAsync(GreetQuery request, CancellationToken cancellationToken)
        => await featureManager.IsEnabledAsync("FriendlyGreeting")
            ? $"Hey {request.Name}!"
            : $"Hello, {request.Name}.";
}
```

Each module has its own flag namespace. On the host, a module's flags are named `{module name}.{flag}`; the module reads them by their short name. The `greeting` module above evaluates `FriendlyGreeting`, defined on the host as:

```json
{
  "FeatureManagement": {
    "greeting.FriendlyGreeting": true
  }
}
```

A module can't see other modules' flags, or flags with no module prefix, so two modules can use the same short name without colliding. The prefix is matched ignoring case.

`WithFeatureManagement()` gives the module an `IFeatureDefinitionProvider` restricted to its own flags, so the module never sees the host's `IConfiguration`, endpoints or credentials. Definitions are read on each evaluation, so a configuration reload on the host reaches every module. Feature filters, targeting and variants are still evaluated inside the module: `WithFeatureManagement(fm => fm.AddFeatureFilter<MyFilter>())` adds a filter to that module only. If the host has not registered feature management, module initialization fails at startup, naming the module.

To load the host's flags from Azure App Configuration instead, see [`Polochon.FeatureManagement.Azure`](src/Polochon.FeatureManagement.Azure/README.md) - modules do not change.

## Telemetry

Polochon emits telemetry through the standard .NET APIs - `ActivitySource` for traces, `Meter` for metrics, `ILogger` for logs - so any exporter collects it without an adapter. Nothing is exported until the host configures an exporter; when nothing listens, the instrumentation costs next to nothing.

Every module gets, with no registration:

- **`IModuleTelemetry`** in its container: an `ActivitySource` and a `Meter`, both named `Polochon.Modules.{module name}`.
- **A trace of every command, query and worker message it handles**, one activity per message named after the message type, tagged `polochon.module`, `polochon.message.type`, `polochon.message.kind` (`command`/`query`/`worker_message`) and, for a `CommandResult`, `polochon.result_code`. A thrown exception or a failed `ResultCode` sets the activity's status to error and `error.type`. A message a handler sends through its injected dispatcher is traced as a child.
- **The `polochon.message.duration` histogram** (seconds, same tags): its count is the number of messages handled.

The tracing behavior runs outermost in the pipeline, so it covers validators and the handler, and a command failure that `CommandResultBehavior` turns into a `ResultCode` is still traced as an error.

A module adds its own telemetry through `IModuleTelemetry`:

```csharp
internal sealed class ImportItemsCommandHandler : ICommandHandler<ImportItemsCommand, CommandResult>
{
    private readonly ActivitySource activitySource;
    private readonly Counter<int> importedItems;

    public ImportItemsCommandHandler(IModuleTelemetry telemetry)
    {
        activitySource = telemetry.ActivitySource;
        importedItems = telemetry.Meter.CreateCounter<int>("inventory.items.imported");
    }

    public async ValueTask<CommandResult> HandleAsync(ImportItemsCommand command, CancellationToken cancellationToken)
    {
        using var activity = activitySource.StartActivity("ParseFile"); // null when nothing listens
        // ...
        importedItems.Add(command.Items.Count);
        return CommandResult.Success();
    }
}
```

To trace calls to an external resource that has no instrumentation of its own, derive from `ExternalResourceProxy<TResource>`. Each call becomes a `Client` activity of the module, timed in the `polochon.dependency.duration` histogram, with failures recorded on the activity and rethrown as is. HttpClient, EF Core, SqlClient and most Azure SDK clients are already instrumented, so don't wrap those.

```csharp
internal sealed class SmtpProxy : ExternalResourceProxy<SmtpClient>
{
    public SmtpProxy(SmtpClient client, IModuleTelemetry telemetry)
        : base(client, telemetry, "smtp", "outbound-mail")
    {
    }

    public Task SendAsync(MailMessage message) => TelemetryCallAsync("Send", client => client.SendMailAsync(message));
}
```

Exporters are configured once, on the host, and collect every module by name (`PolochonTelemetry.AllModulesSourceName`, i.e. `Polochon.Modules.*`). Tag and metric names are constants on `PolochonTelemetry`.

### Exporting with OpenTelemetry

```sh
dotnet add package Polochon.Telemetry.OpenTelemetry
```

```csharp
builder.Services
    .AddPolochon(p => p.HostGreeting(h => h.WithOpenTelemetry()))
    .WithOpenTelemetry(telemetry => telemetry.ServiceName = builder.Environment.ApplicationName);
```

- **Traces and metrics** of every module need only the host-level `WithOpenTelemetry()`: it subscribes to `Polochon.Modules.*`.
- **Logs** need the module-level `WithOpenTelemetry()` too, since each module has its own logger factory. It sends the module's logs, tagged `polochon.module`, through the host's single pipeline. It works alongside `WithSerilog()`, and is valid on a declaration too.
- **Exporters:** OTLP is on as soon as `OTEL_EXPORTER_OTLP_ENDPOINT` is set, as .NET Aspire does. For Azure Monitor, add `Polochon.Telemetry.AzureMonitor` and chain `.WithAzureMonitor()`.

See the [`Polochon.Telemetry.OpenTelemetry` README](src/Polochon.Telemetry.OpenTelemetry/README.md) for options and samples.

## Persistence: unit of work, domain and integration events

An aggregate root derives from `Entity<TIdentifier>` to get identity plus the ability to raise events:

```csharp
using Polochon.Abstractions.Domain;

public sealed class Order : Entity<OrderId>
{
    private Order(OrderId id) : base(id) { }

    public static Order Place(OrderId id, decimal total)
    {
        var order = new Order(id);
        order.AddEvent(new OrderPlacedDomainEvent(id, total));
        return order;
    }
}
```

`AddEvent` (protected - call it from within the aggregate) accepts either kind of event:

- **`IDomainEvent`** models an internal invariant or reaction. It's dispatched *in-process, synchronously, before the transaction commits* - a handler can still influence what gets persisted, and a handler that throws aborts the commit.
- **`IIntegrationEvent`** is a versioned fact for *other modules*. It's only published once the commit succeeds - or, with a transactional outbox, saved in the same transaction - so a rolled-back transaction never leaks an event.

A single event type must not implement both interfaces - `AddEvent` throws if it does. The two model different concerns on purpose: a domain event's shape is free to change with the aggregate's internals, while an integration event is a contract other modules take a dependency on. If a domain event needs a cross-module consequence, raise a second, distinct integration event instead.

**Integration events are immutable records, and their handlers are idempotent.** This is an architecture constraint, not a convention:

- *immutable*: declare them as `record`s with `init`-only properties. In-memory queues hand the same instance to every module, and persistent ones must read back exactly what was written;
- *idempotent*: delivery is at least once. A message can be retried for some modules after others received it, or redelivered after a crash, so handling it twice must leave the same state as handling it once.

A module reacting to another module's event usually turns it into one of its own commands, with `IntegrationEventToCommandHandler<TEvent, TCommand>`: the command's validation and result decide whether the message is retried or goes to the poison queue. For work only its Worker may do, it turns the event into a worker message instead, with `IntegrationEventToWorkerMessageHandler<TEvent, TMessage>`; an aggregate raises worker messages with `AddWorkerMessage` (see [Workers and worker messages](#workers-and-worker-messages)).

### Message lifecycle: outbox, event bus, inbox

Each queue comes with its own dead-letter queue, of the same technology: the **outbox** with its **outbox error queue**, the **inbox** with its **poison queue**, and the **worker inbox** with its own poison queue. A message is never dropped silently: it leaves a queue only once delivered or handled, or when it goes to that queue's dead-letter queue.

The queues carry `IQueuedMessage`s (`Polochon.Abstractions.Messaging`), stored by type name and JSON payload, of two kinds: integration events, relayed to the inboxes of the modules handling them, and worker messages, relayed to their own module's worker inbox (see [Workers and worker messages](#workers-and-worker-messages)). An inbox handles integration events only, a worker inbox worker messages only: a message of another kind is moved to the outbox error queue by the bus, and to the poison queue by the inbox's reader. The steps below follow an integration event; a worker message goes through the same ones, with its module's worker inbox as its only destination and its Worker as its reader.

1. **Commit.** Before saving, the unit of work checks every integration event it raised with the outbox (`IOutboxWriter.Validate`: an in-memory outbox accepts anything, a persistent one checks that the event is unchanged after a round trip through its serialization). If one is invalid, the commit throws an `InvalidIntegrationEventException` and nothing is saved: neither the event nor the changes that raised it. The error is logged and added to the current trace with the event's type and the JSON paths that change, never the values. To debug, `exception.IntegrationEvent` holds the event itself, and a persistent outbox can be configured to include the full payload.
2. **Relay.** The event bus reads each outbox (`ReadPendingMessagesAsync`, which leases messages so concurrent readers skip them) and runs two checks for every other module:
   1. does it have a handler for the event's type? If not, it is not a destination;
   2. can its inbox store the event (`IInboxWriter.Validate`)? This matters when the inbox serializes differently, or runs another version of the event's type.

   The message is completed once every destination has it. Otherwise it is given back to the outbox (`RetryLaterAsync`) for the modules that did not get it only: after `EventBusOptions.InvalidForInboxRetryDelay` (5 min) when check 2 failed, after `EventBusOptions.DeliveryFailureRetryDelay` (30 s) when writing to the inbox failed, and after `EventBusOptions.UnreachableDestinationRetryDelay` (5 min), with an error logged, when a module it is still owed to is unknown to this host. Past `EventBusOptions.MaxDeliveryAttempts` (unlimited by default), it moves to the outbox error queue with the modules it is still owed to.
3. **Handle.** The inbox processor receives each message (`IInboxReader.ReceiveMessagesAsync`) and settles it:
   - handled: completed;
   - **invalid**, meaning it cannot be deserialized, or its handling throws `PoisonMessageException` or `MessageValidationException`, or the command an `IntegrationEventToCommandHandler` mapped it to fails in a way its `IsPoison(CommandResult)` calls poison (a validation failure by default): written to the poison queue, then removed. If the poison queue fails, it stays in the inbox;
   - any other failure: kept (`RetryLaterAsync`), hidden for the inbox's retry delay (30 min by default), then received again. The in-memory inbox moves it to the end of its queue, the SQL Server inbox keeps its place in insertion order, and Azure Storage Queues guarantee no order: never rely on the order of messages. The pump or drain goes on, but stops after `InboxProcessingOptions.MaxConsecutiveFailures` (3) failures in a row.

**Monitoring.** Every queue can be monitored from its module: `module.GetRequiredService<IOutboxMonitor>()` (and its `ErrorQueue`), `IInboxMonitor`, `IPoisonQueueMonitor`, and the worker inbox pair's, keyed `PolochonQueueKeys.Worker`:

- `CountAsync`;
- `PeekAsync`, paged by cursor, which also shows messages waiting for a retry, with their `VisibleAt`, `LastError` and remaining destinations;
- `GetStatisticsAsync`: the count, the oldest message, how many wait for a retry and the highest attempt;
- `AbandonAsync(id, reason)` on an outbox or inbox, which moves the message to its dead-letter queue, then removes it. An outbox message keeps the modules it is still owed to; one the event bus is delivering (leased) is left alone (`AbandonOutcome.Leased`);
- `DeleteAsync(id)` and `PurgeAsync(failedBefore)` on a dead-letter queue, and `RequeueAsync`: from the outbox error queue, back to the outbox for the modules it was owed to; from a poison queue, back to the inbox (or worker inbox) it came from.

`Capabilities` tells what a monitor supports: an Azure Storage Queue inbox, for instance, only gives an approximate count and its first visible messages.

**Administration from a dashboard.** The same operations are queries and commands a dashboard or admin page sends through the host's `IPolochonDispatcher`. Each one names its module, and is routed to it. `ModuleQueue` is `Outbox`, `OutboxErrors`, `Inbox`, `PoisonQueue`, `WorkerInbox` or `WorkerPoisonQueue`:

| Request | Result |
|---|---|
| `GetQueueStatisticsQuery(module)` | `ModuleQueueStatistics`: the figures of the module's four queues, and of its worker inbox pair when declared (`null` otherwise) |
| `PeekQueueMessagesQuery(module, queue, cursor, pageSize)` | a `MessagePage` of one queue |
| `AbandonQueueMessageCommand(module, queue, id, reason)` | moves an outbox or inbox message to its dead-letter queue |
| `DeleteErrorMessageCommand(module, queue, id)` | deletes a message of a dead-letter queue |
| `RequeueErrorMessageCommand(module, queue, id)` | sends a message of a dead-letter queue back where it came from |
| `PurgeErrorQueueCommand(module, queue, failedBefore)` | deletes a dead-letter queue's messages failed before a time, or all of them |

Who may use them is the application's decision: a module rejects them all (`QueueAdministrationCodes.NotEnabled`) until it is given an `IQueueAdministrationPolicy`:

```csharp
internal sealed class OperatorsOnly(IUserIdentityProvider user) : IQueueAdministrationPolicy
{
    public ValueTask<IReadOnlyList<ValidationError>> ValidateAsync(IQueueAdministrationRequest request, CancellationToken cancellationToken)
        => ValueTask.FromResult<IReadOnlyList<ValidationError>>(user.IsInRole("operator")
            ? []
            : [new ValidationError { Code = QueueAdministrationCodes.Forbidden, Message = "Operators only." }]);
}

p.Declare<OrdersModule>(m => m
    .WithAzureQueueInbox(ordersInbox)
    .WithQueueAdministration<OperatorsOnly>());   // on a declaration: facades too
```

The policy is resolved in the request's scope, from the module's container, and runs after the request's own checks and before any validator or handler of the application. A command it rejects returns a failed `CommandResult` with its errors; a query it rejects throws `MessageValidationException`.

**In memory.** The default queues are not durable: a restart loses them. They keep the event itself, so every event is valid for them. Their delays are set through `MemoryMessagingOptions`, registered in each module's container. They publish their backlog on each module's meter:

- gauges `polochon.messaging.memory.pending`, `.waiting`, `.oldest_age` and `.max_attempt`;
- the counter `polochon.messaging.postponed`, tagged `polochon.queue`.

`MemoryPoisonQueue` keeps the last 1,000 messages.

### Wiring up the unit of work

`UnitOfWork<TContext>` is generic over your `DbContext` and owns one instance of it for its entire lifetime, created via `IDbContextFactory<TContext>` rather than resolved from the ambient DI scope - so it stays short-lived even inside a DI scope that might outlive it (a Blazor Server circuit, for example). Repositories in the same unit of work must use the *same* context instance, `UnitOfWork<TContext>.Context`.

Writes go through the unit of work: derive a module-specific one that exposes the module's mutable repositories, and have command handlers depend on its interface - never on a mutable repository directly. Reads go through read-only repositories (see [Reading through a repository](#reading-through-a-repository)).

```csharp
// Application layer: the write port command handlers depend on.
public interface IOrdersUnitOfWork : IUnitOfWork
{
    IOrderRepository Orders { get; }
}
```

```csharp
// Infrastructure layer.
internal sealed class OrdersUnitOfWork : UnitOfWork<OrdersDbContext>, IOrdersUnitOfWork
{
    public OrdersUnitOfWork(
        IDbContextFactory<OrdersDbContext> contextFactory,
        IOutboxWriter outbox,
        INotificationPublisher notificationPublisher)
        : base(contextFactory, outbox, notificationPublisher)
    {
    }

    // Built over the current Context on each access (a repository is cheap to create), so it
    // follows RollbackAsync replacing the context instead of holding on to the disposed one.
    public IOrderRepository Orders => new OrderRepository(Context);
}
```

```csharp
// In the module's ConfigureAdditionalServices:
services.AddDbContextFactory<OrdersDbContext>(options => options.UseInMemoryDatabase("orders"), ServiceLifetime.Scoped);

services.AddScoped<OrdersUnitOfWork>();
services.AddScoped<IOrdersUnitOfWork>(sp => sp.GetRequiredService<OrdersUnitOfWork>());

// Anything else that needs the context resolves this - the same instance the unit of work
// above owns and commits - instead of creating its own.
services.AddScoped(sp => sp.GetRequiredService<OrdersUnitOfWork>().Context);

// Read side: only the read-only interface is registered. The mutable one is reachable through
// IOrdersUnitOfWork alone, so nothing can write outside a unit of work.
services.AddScoped<IReadOnlyRepository<Order, OrderId>, OrderRepository>();
```

The lifetime matters: EF's own default is `Singleton`, which means an options-configuration callback (the `Action<IServiceProvider, DbContextOptionsBuilder>` overload) would only ever see the *root* provider - it could never safely resolve a scoped service (a per-request/per-tenant connection-string resolver, for example). `ServiceLifetime.Scoped` matches every other registration in this graph above. A declaration or host builder swaps the provider for SQL Server (see [below](#swapping-a-modules-provider-for-sql-server)).

The message collections of an `Entity<TIdentifier>`-derived aggregate (`DomainEvents`, `IntegrationEvents`, `WorkerMessages`) must never be mapped. Add Polochon's conventions once in your `DbContext`, and every aggregate gets them ignored, wherever it is declared:

```csharp
using Polochon.Persistence; // AddPolochonConventions

protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    => configurationBuilder.AddPolochonConventions();
```

EF Core 10 happens to leave these collections out on its own (their element types are interfaces); the conventions make it explicit, whatever the EF Core version or the aggregate. The per-aggregate `builder.IgnoreRaisedEvents()` is obsolete: replace its calls with the conventions.

Then, in a command handler:

```csharp
public sealed class PlaceOrderCommandHandler : ICommandHandler<PlaceOrderCommand, CommandResult>
{
    private readonly IOrdersUnitOfWork unitOfWork;

    public PlaceOrderCommandHandler(IOrdersUnitOfWork unitOfWork)
    {
        this.unitOfWork = unitOfWork;
    }

    public async ValueTask<CommandResult> HandleAsync(PlaceOrderCommand command, CancellationToken cancellationToken)
    {
        var order = Order.Place(command.OrderId, command.Total);

        await unitOfWork.Orders.AddAsync(order, cancellationToken);
        await unitOfWork.CommitAsync(cancellationToken); // dispatches domain events, saves, publishes integration events

        return CommandResult.Success();
    }
}
```

With the command itself a record, in its own file (as is the handler):

```csharp
public sealed record PlaceOrderCommand : ICommand<CommandResult>
{
    public required OrderId OrderId { get; init; }

    public required decimal Total { get; init; }
}
```

`CommitAsync` collects and dispatches domain events in a loop - if a handler reacting to one event raises another (directly, or by mutating a second tracked aggregate), that event is collected and dispatched too, instead of being silently dropped.

`RollbackAsync` discards every tracked change without ever calling `SaveChanges` - by disposing the current `Context` outright and replacing it with a freshly created one from the same `IDbContextFactory<TContext>`. Clearing the change tracker instead would stop tracking modified entities without undoing the in-memory property changes application code already made to them, and EF Core has no general, reliable way to revert an arbitrary tracked graph (relationship changes especially) one entity at a time - discarding the context is the only way to guarantee a true reset. The consequence: anything obtained through the old context, including entities a repository returned earlier in the same unit of work, is no longer valid - re-resolve `Context` (and any repository built on it) after rolling back, don't keep using what you had before the call. A repository exposed by the unit of work as above, built over `Context` on each access, follows automatically.

An aggregate that needs to react to its own deletion implements `IRaiseEventOnDelete`; `CommitAsync` calls `OnDelete()` on every entity tracked as `Deleted` before collecting events, so the event it raises there is dispatched normally.

### Reading through a repository

`GenericRepository<T, TIdentifier>` implements `IReadOnlyRepository<,>` and `IMutableRepository<,>` over the unit of work's context. Derive from it once per aggregate root, passing a selector for the mapped identifier property:

```csharp
// Application layer: the module's mutable repository port, exposed by IOrdersUnitOfWork.
public interface IOrderRepository : IMutableRepository<Order, OrderId>
{
}
```

```csharp
// Infrastructure layer.
internal sealed class OrderRepository : GenericRepository<Order, OrderId>, IOrderRepository
{
    public OrderRepository(OrdersDbContext context)
        : base(context, order => order.Identifier)
    {
    }
}
```

Query handlers depend on the read-only interface only - never on the unit of work - and return fully resolved objects (see [Message scope](#message-scope-return-fully-resolved-objects)). Every repository method takes a `CancellationToken`, with no default value - pass the one your handler received, so that a caller giving up (an aborted HTTP request, a closed Blazor circuit, a timeout) also cancels the database round trip instead of letting it run to completion for nobody:

```csharp
public sealed class GetOrderQueryHandler : IQueryHandler<GetOrderQuery, Order?>
{
    private readonly IReadOnlyRepository<Order, OrderId> orders;

    public GetOrderQueryHandler(IReadOnlyRepository<Order, OrderId> orders)
    {
        this.orders = orders;
    }

    public async ValueTask<Order?> HandleAsync(GetOrderQuery query, CancellationToken cancellationToken)
        => await orders.GetByIdAsync(query.OrderId, cancellationToken);
}
```

The token reaches every query EF Core sends for `GetByIdAsync`, `GetAsync`, `QueryAsync` and both `ListAsync` overloads (the paged one cancels its count query and its page query alike). `GetAsync` and the non-paged `ListAsync` also look through entities added in the current unit of work but not saved yet; that part runs in memory and isn't cancellable - there's nothing to cancel. A cancelled read throws `OperationCanceledException`, which propagates to the caller: commands returning a `CommandResult` rethrow it too, instead of reporting it as `-1`/`UNEXPECTED_ERROR`.

### Swapping a module's provider for SQL Server

```sh
dotnet add package Polochon.Persistence.SqlServer
```

A database is infrastructure: give it on the module's declaration, or on its host builder for a local module.

```csharp
using Polochon.Persistence.SqlServer;

p.Declare<OrdersModule>(m => m
    .WithAzureQueueInbox(ordersInbox)
    .WithSqlServer<OrdersDbContext>(connectionString));

// or resolve the connection string from the module's own (scoped) provider - e.g. a per-tenant
// resolver; on a declaration, it must not depend on the module's own services (facades lack them):
p.Host<OrdersModule>(h => h.WithSqlServer<OrdersDbContext>(sp => sp.GetRequiredService<ITenantConnection>().Value));
```

It always registers with `ServiceLifetime.Scoped` (not configurable), and it replaces the module's default provider entirely (e.g. `UseInMemoryDatabase` in `ConfigureAdditionalServices`, for local development): nothing of the default is applied any more. The context's default schema becomes the module's name in snake_case, unless its `OnModelCreating` calls `HasDefaultSchema`: see [Queue names and schemas](#queue-names-and-schemas).

If your module's types are `internal` (the recommended default), the host can never name `OrdersDbContext` as a generic argument. Write the declaration inside the module's own assembly instead, as a public extension method on `PolochonBuilder`:

```csharp
// Inside the module's assembly, where OrdersModule and OrdersDbContext (internal) are nameable:
public static PolochonBuilder DeclareOrders(this PolochonBuilder polochon, string connectionString, PersistentInboxOptions inbox)
    => polochon.Declare<OrdersModule>(m => m
        .WithAzureQueueInbox(inbox)
        .WithSqlServer<OrdersDbContext>(connectionString)
        .WithSqlServerOutbox<OrdersDbContext>());
```

### Durable outbox (SQL Server)

Integration events go to the module's `IOutbox`. The default one (`MemoryOutbox`) is **in memory and not transactional**: events are handed over once the commit succeeds and live only in the process's memory, so a crash or restart, or a crash between the commit and the hand-over, loses them.

Where that's not acceptable, swap in the durable, transactional outbox from `Polochon.Messaging.SqlServer`:

```sh
dotnet add package Polochon.Messaging.SqlServer
```

```csharp
// In the module's DbContext, then add a migration:
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.AddPolochonOutbox();       // the outbox and its error queue, in the module's schema (orders)
}

// In the module's declaration:
p.Declare<OrdersModule>(m => m
    .WithAzureQueueInbox(ordersInbox)
    .WithSqlServer<OrdersDbContext>(connectionString)
    .WithSqlServerOutbox<OrdersDbContext>());
```

`UnitOfWork<TContext>` then checks each integration event (it must come back unchanged after a JSON round trip) and saves it **in the same transaction** as the changes that raised it. The event bus relays it **at least once**:

- a reader leases a message only while delivering it (`LeaseDuration`, default 5 minutes), so readers in several processes never relay the same message at once, and a crashed reader's messages are taken over once its lease expires;
- a message is completed once every destination has it, otherwise retried later for the remaining destinations only (stored in the `Destinations` column);
- a message is never dropped: only a row that cannot be read back, one past `MaxDeliveryAttempts`, or one abandoned from the monitor, goes to the outbox error queue, a table of the same `DbContext` (moves are transactional);
- a process reads a table it has not written to since its last read every `IdlePollInterval` (10 s by default): that bounds how long an event written by another process waits for an event bus host;
- processed messages are deleted after `Retention` (default 1 day), during reads.

The same package has a durable inbox, with its poison queue, in the module's database: `WithSqlServerInbox<TContext>()` on the declaration (or `WithSqlServerQueues<TContext>()` for both pairs, mapped by `modelBuilder.AddPolochonQueues()`), instead of an Azure Storage Queue inbox; and a worker inbox pair, `m.WithWorker(w => w.WithSqlServerInbox<TContext>())`, mapped by `modelBuilder.AddPolochonWorkerInbox()`.

Table, column, index and key names follow your database's conventions: `AddPolochonOutbox(o => ...)` takes them, and an EF naming convention (e.g. snake_case) applies to the columns when none is given. The outbox checks, when the module initializes, that its tables are mapped in the context: a missing `AddPolochonOutbox()` fails the host's startup with how to fix it, not the first message. See the [package README](src/Polochon.Messaging.SqlServer/README.md) for every option.

## Repository layout

- `src/`: production projects (`Polochon`, `Polochon.Abstractions`, and the extension packages above).
- `tests/`: test projects.
- `samples/`: one shop as a monolith, as microservices with an event bus host, and with a Worker job (see [`samples/README.md`](samples/README.md)).
- `docs/`: public technical documentation (placeholder for now).

## License

MIT - see [LICENSE](LICENSE) for details.
