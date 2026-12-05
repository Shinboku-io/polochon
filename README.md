# Shinboku Polochon

Open source .NET kernel for building modular monoliths: a CQRS mediator, isolated per-module DI containers, and pluggable cross-cutting concerns (logging today, more to come).

- Hosted publicly on GitHub at `https://github.com/Shinboku-io/polochon.git`.
- Published as `Polochon.*` NuGet packages, each with a build for **.NET 10** (`net10.0`) and **.NET 11** (`net11.0`). A package's framework dependencies (`Microsoft.Extensions.*`, EF Core) follow the consumer's framework: `[10.0.x, 11.0.0)` on .NET 10, `[11.0.x, 12.0.0)` on .NET 11, so later servicing releases apply without a Polochon release.
- Consumable by applications through local source references during development and package references for released versions.

**Status:** pre-1.0 / alpha. Public APIs (including registration extension methods) may still change between releases.

## Packages

| Package | What it's for |
|---|---|
| `Polochon` | The core kernel: the `IPolochonDispatcher` mediator, `ModuleBase` (isolated per-module DI container), module registration (`AddModule<TModule>()`), base logging, per-module telemetry (traces and metrics of every command and query), module feature flags (`WithFeatureManagement()`), and the EF Core `UnitOfWork<TContext>`/`GenericRepository<T, TIdentifier>` persistence layer. |
| `Polochon.Abstractions` | Shared contracts with no implementation: the CQRS interfaces (`IQuery`, `ICommand`, handlers, ...), the module interfaces (`IModularModule`, `IModularModuleBuilder<TModule>`), and the domain-modeling base types (`Entity<TIdentifier>`, `ValueObject`, `IDomainEvent`/`IIntegrationEvent`). Reference this from a module's application/domain layer if it shouldn't depend on the kernel implementation. |
| `Polochon.FeatureManagement.Azure` | Makes an Azure App Configuration store the source of the host's feature flags (endpoint, identity, labels, refresh, Key Vault) - host-level only, so none of that plumbing reaches modules. |
| `Polochon.Telemetry.OpenTelemetry` | Exports the host's and every module's traces, metrics and logs through OpenTelemetry (OTLP, e.g. to the .NET Aspire dashboard or a collector, and console). |
| `Polochon.Telemetry.AzureMonitor` | Adds Azure Monitor (Application Insights) as an exporter of that OpenTelemetry pipeline. |
| `Polochon.Serilog` | Swaps Polochon's default console logging for Serilog - at the host level, or independently per module. |
| `Polochon.Persistence.SqlServer` | Swaps a module's default EF Core provider for SQL Server - module-level only, since (unlike logging) there's no host-level persistence default to swap. |
| `Polochon.Messaging.SqlServer` | Swaps a module's in-memory outbox for a durable, transactional one in its own SQL Server database: integration events are saved with the module's changes and relayed at least once. |
| `Polochon.Validation.FluentValidation` | Runs a module's FluentValidation validators as Polochon message validators, reporting the first failure as a `ResultCode`. |

## Quickstart

### 1. Install

```sh
dotnet add package Polochon
```

### 2. Wire up the host

```csharp
var builder = WebApplication.CreateBuilder(args); // or Host.CreateApplicationBuilder(args)

builder.Services.AddPolochon();
```

`AddPolochon()` registers the host-level `IPolochonDispatcher` (it routes every query/command to whichever registered module can handle it) and Polochon's base logging pipeline (a console provider via `Microsoft.Extensions.Logging`), so logging works out of the box with no further setup.

### 3. Define a query (or command) and its handler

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

### 4. Create a module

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

The assembly passed to the base constructor is scanned (by reflection, once, at startup) for `IQueryHandler<,>`, `ICommandHandler<>`/`ICommandHandler<,>`, `INotificationHandler<>` and `IMessageValidator<,>` implementations, which are wired up automatically - no manual registration needed for handlers.

### 5. Register the module

```csharp
using Microsoft.Extensions.DependencyInjection;
using Polochon.Abstractions.Modules;
using Polochon.Modules;

public static class ServiceRegister
{
    public static IModularModuleBuilder<IModularModule> AddGreeting(this IServiceCollection services)
        => services.AddModule<GreetingModule>();
}
```

```csharp
// Program.cs
builder.Services.AddGreeting();
```

A domain-specific wrapper like `AddGreeting()` above is optional but conventional - it's what shows up in `Program.cs`, and it keeps `AddModule<GreetingModule>()` (and the concrete `GreetingModule` type, which can stay `internal`) out of the host's direct view.

> `services.AddModule<GreetingModule>()` itself returns the strongly-typed `IModularModuleBuilder<GreetingModule>`. `AddGreeting()` above widens that to `IModularModuleBuilder<IModularModule>` (the covariant conversion is implicit, no cast needed) because `GreetingModule` is `internal` - a `public` method can't return a type parameterized by an internal type. If your module type is `public`, your wrapper can return `IModularModuleBuilder<TModule>` directly instead, and callers get the concrete module type back from `ConfigureModule` (see below).

### 6. Send a query from anywhere in the host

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

`IPolochonDispatcher` (registered by `AddPolochon()`) finds the module that can handle the query and routes to it - callers never need to know, or reference, which module owns a given query or command.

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

builder.Services.AddPolochon().WithSerilog();

// or customize/extend Polochon's base Serilog configuration:
builder.Services.AddPolochon().WithSerilog(config => config
    .MinimumLevel.Warning());
```

(Add another sink, e.g. `dotnet add package Serilog.Sinks.Seq`, to call `.WriteTo.Seq(...)` here too - `Polochon.Serilog` only brings in the console sink by default.)

This also becomes the process-wide `Serilog.Log.Logger`.

### Swap just one module to Serilog

```csharp
builder.Services.AddGreeting().WithSerilog();
```

Each module's Serilog logger is fully independent from the host's and from every other module's - configuring one module's logging never affects another module or the host, and it never touches the global `Serilog.Log.Logger`.

At either level, Serilog still hands every event to the other logging providers registered in the same container, such as OpenTelemetry's (see [Telemetry](#telemetry)). Polochon's base console provider is the exception: `WithSerilog()` removes it, since Serilog's own console sink replaces it.

## Configuring a module directly

`AddModule<TModule>()` (and any domain-specific wrapper built on it, like `AddGreeting()` above) returns an `IModularModuleBuilder<TModule>`. Beyond what `Polochon.Serilog` uses it for, any caller can queue their own configuration against the module's isolated container, with the actual module instance handed back:

```csharp
services.AddGreeting()
    .ConfigureModule((moduleServices, module, _) => moduleServices.AddSingleton<ISomething, Something>());
```

The third argument is the host's root `IServiceProvider`, already built when the callback runs. Most callbacks ignore it (`_`); it exists for extensions that bridge one host-owned service into the module's isolated container - as `WithFeatureManagement()` does with the host's feature definitions. Take as little from the host as possible: the module container is isolated on purpose.

`module` here is typed as whatever `IModularModuleBuilder<TModule>` was created for - `IModularModule` if you went through the widened `AddGreeting()` wrapper above, or the concrete module type if you call `services.AddModule<GreetingModule>()` directly (or your wrapper returns `IModularModuleBuilder<GreetingModule>` because `GreetingModule` is `public`).

Queued callbacks run after the module's own `ConfigureAdditionalServices` override and before the module's `IServiceProvider` is built, so a caller's configuration always has the final say over the module's own defaults.

## Feature flags

Feature flags use [Microsoft.FeatureManagement](https://learn.microsoft.com/azure/azure-app-configuration/feature-management-dotnet-reference). The host owns where flag definitions come from; a module only evaluates them:

```csharp
// Host: definitions from the "FeatureManagement" configuration section (appsettings, env vars...).
builder.Services.AddPolochon().WithFeatureManagement();

// Module: IFeatureManager / IVariantFeatureManager in the module's own container.
builder.Services.AddGreeting().WithFeatureManagement();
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
- **A trace of every command and query it handles**, one activity per message named after the message type, tagged `polochon.module`, `polochon.message.type`, `polochon.message.kind` (`command`/`query`) and, for a `CommandResult`, `polochon.result_code`. A thrown exception or a failed `ResultCode` sets the activity's status to error and `error.type`. A message a handler sends through its injected dispatcher is traced as a child.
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
builder.Services.AddPolochon()
    .WithOpenTelemetry(telemetry => telemetry.ServiceName = builder.Environment.ApplicationName);

builder.Services.AddGreeting().WithOpenTelemetry();
```

- **Traces and metrics** of every module need only the host-level `WithOpenTelemetry()`: it subscribes to `Polochon.Modules.*`.
- **Logs** need the module-level `WithOpenTelemetry()` too, since each module has its own logger factory. It sends the module's logs, tagged `polochon.module`, through the host's single pipeline. It works alongside `WithSerilog()`.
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

### Message lifecycle: outbox, event bus, inbox

A message is never dropped silently: it leaves a queue only once delivered or handled, or when it goes to the module's error queue.

1. **Commit.** Before saving, the unit of work checks every integration event it raised with the outbox (`IOutboxWriter.Validate`: an in-memory outbox accepts anything, a persistent one checks that the event is unchanged after a round trip through its serialization). If one is invalid, the commit throws an `InvalidIntegrationEventException` and nothing is saved: neither the event nor the changes that raised it. The error is logged and added to the current trace with the event's type and the JSON paths that change, never the values. To debug, `exception.IntegrationEvent` holds the event itself, and a persistent outbox can be configured to include the full payload.
2. **Relay.** The event bus reads each outbox (`ReadPendingMessagesAsync`, which leases messages so concurrent readers skip them) and runs two checks for every other module:
   1. does it have a handler for the event's type? If not, it is not a destination;
   2. can its inbox store the event (`IInboxWriter.Validate`)? This matters when the inbox serializes differently, or runs another version of the event's type.
   The message is completed once every destination has it. Otherwise it is given back to the outbox (`RetryLaterAsync`) for the modules that did not get it only: after `EventBusOptions.InvalidForInboxRetryDelay` (5 min) when check 2 failed, after `EventBusOptions.DeliveryFailureRetryDelay` (30 s) when writing to the inbox failed.
3. **Handle.** The inbox processor receives each message (`IInboxReader.ReceiveMessagesAsync`) and settles it:
   - handled: completed;
   - **invalid**, meaning it cannot be deserialized, or its handling throws `PoisonMessageException` or `MessageValidationException`, or the command an `IntegrationEventToCommandHandler` mapped it to fails in a way its `IsPoison(CommandResult)` calls poison (a validation failure by default): written to the error queue, then removed. If the error queue fails, it stays in the inbox;
   - any other failure: kept (`RetryLaterAsync`), at the end of the queue and hidden for the inbox's retry delay (30 min by default). The drain goes on, but stops after `InboxProcessingOptions.MaxConsecutiveFailures` (3) failures in a row.

**Monitoring.** Every outbox, inbox and error queue can be monitored from its module (`module.GetRequiredService<IOutboxMonitor>()`, `IInboxMonitor`, `IPoisonQueueMonitor`):

- `CountAsync`;
- `PeekAsync`, paged by cursor, which also shows messages waiting for a retry, with their `VisibleAt`, `LastError` and remaining destinations;
- `GetStatisticsAsync`: the count, the oldest message, how many wait for a retry and the highest attempt;
- `AbandonAsync(id, reason)` on an outbox or inbox, which moves the message to the error queue, then removes it;
- `DeleteAsync(id)`, `RequeueAsync(id, inbox)` (delivers the event to the inbox again, then deletes it) and `PurgeAsync(failedBefore)` on the error queue.

`Capabilities` tells what a monitor supports: an Azure Storage Queue inbox, for instance, only gives an approximate count and its first visible messages.

**Administration from a dashboard.** The same operations are queries and commands a dashboard or admin page sends through the host's `IPolochonDispatcher`. Each one names its module, and is routed to it:

| Request | Result |
|---|---|
| `GetQueueStatisticsQuery(module)` | `ModuleQueueStatistics`: the figures of the outbox, inbox and error queue |
| `PeekQueueMessagesQuery(module, queue, cursor, pageSize)` | a `MessagePage` of one queue |
| `AbandonQueueMessageCommand(module, queue, id, reason)` | moves an outbox or inbox message to the error queue |
| `DeleteErrorMessageCommand(module, id)` | deletes an error queue message |
| `RequeueErrorMessageCommand(module, id)` | delivers an error queue message to the module's inbox again |
| `PurgeErrorQueueCommand(module, failedBefore)` | deletes the error queue messages failed before a time, or all of them |

Who may use them is the application's decision: a module rejects them all (`QueueAdministrationCodes.NotEnabled`) until it is given an `IQueueAdministrationPolicy`:

```csharp
internal sealed class OperatorsOnly(IUserIdentityProvider user) : IQueueAdministrationPolicy
{
    public ValueTask<IReadOnlyList<ValidationError>> ValidateAsync(IQueueAdministrationRequest request, CancellationToken cancellationToken)
        => ValueTask.FromResult<IReadOnlyList<ValidationError>>(user.IsInRole("operator")
            ? []
            : [new ValidationError { Code = QueueAdministrationCodes.Forbidden, Message = "Operators only." }]);
}

services.AddModule<OrdersModule>()
    .WithQueueAdministration<OrdersModule, OperatorsOnly>();
```

The policy is resolved in the request's scope, from the module's container, and runs after the request's own checks and before any validator or handler of the application. A command it rejects returns a failed `CommandResult` with its errors; a query it rejects throws `MessageValidationException`.

**In memory.** The default queues are not durable: a restart loses them. They keep the event itself, so every event is valid for them. Their delays are set through `MemoryMessagingOptions`, registered in each module's container. They publish their backlog on each module's meter:

- gauges `polochon.messaging.memory.pending`, `.waiting`, `.oldest_age` and `.max_attempt`;
- the counter `polochon.messaging.postponed`, tagged `polochon.queue`.

`MemoryPoisonQueue` keeps the last 1,000 messages.

### Relaying to a module hosted elsewhere: inbox facades

When a modular monolith runs over several processes sharing a durable outbox, every process running the event bus must be able to deliver to every module consuming its events, or it would complete messages without delivering them. Instead of hosting such a module in every process, register it as an **inbox facade** where it is not hosted:

```csharp
// In the process hosting the module:
services.AddModule<SalesModule>()
    .WithAzureQueueInbox(salesInbox)
    .WithAutoInboxProcessing();

// In every other process running the event bus:
services.AddInboxFacade<SalesModule>()
    .WithAzureQueueInbox(salesInbox);
```

A facade knows which integration events its module handles from the handlers declared in its assemblies, without building them, and the bus writes those events to its persistent inbox like to any other destination: the outbox message is completed once the inbox has the event, and a failed write is retried for that destination only. Nothing of the module runs in that process: none of its handlers, `ConfigureAdditionalServices` or `OnInitializedAsync`, so its services, configuration and database are not needed (its constructor's dependencies still are). Its commands and queries cannot be sent to it, `WithAutoInboxProcessing` is rejected, and a facade without a persistent inbox fails the host's startup, since an in-memory inbox would lose every event. A process registering two modules with the same name (e.g. a module and its facade) fails at startup too.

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
services.AddDbContextFactory<OrdersDbContext>(options => options.UseSqlServer(connectionString), ServiceLifetime.Scoped);

services.AddScoped<OrdersUnitOfWork>();
services.AddScoped<IOrdersUnitOfWork>(sp => sp.GetRequiredService<OrdersUnitOfWork>());

// Anything else that needs the context resolves this - the same instance the unit of work
// above owns and commits - instead of creating its own.
services.AddScoped(sp => sp.GetRequiredService<OrdersUnitOfWork>().Context);

// Read side: only the read-only interface is registered. The mutable one is reachable through
// IOrdersUnitOfWork alone, so nothing can write outside a unit of work.
services.AddScoped<IReadOnlyRepository<Order, OrderId>, OrderRepository>();
```

The lifetime matters: EF's own default is `Singleton`, which means an options-configuration callback (the `Action<IServiceProvider, DbContextOptionsBuilder>` overload) would only ever see the *root* provider - it could never safely resolve a scoped service (a per-request/per-tenant connection-string resolver, for example). `ServiceLifetime.Scoped` matches every other registration in this graph above.

The two event collections of an `Entity<TIdentifier>`-derived aggregate (`DomainEvents`, `IntegrationEvents`) must never be mapped. Add Polochon's conventions once in your `DbContext`, and every aggregate gets them ignored, wherever it is declared:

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

```csharp
using Polochon.Persistence.SqlServer;

services.AddGreeting().WithSqlServer(connectionString);

// or resolve the connection string from the module's own (scoped) provider - e.g. configuration,
// or a per-tenant resolver:
services.AddGreeting().WithSqlServer(sp => sp.GetRequiredService<IConfiguration>().GetConnectionString("Orders")!);
```

Unlike `WithSerilog()`, there's no host-level overload: only modules own `DbContext`s, so `WithSqlServer<TModule, TContext>()` is module-level only, layered on `IModularModuleBuilder<TModule>.ConfigureModule(...)` the same way. It always registers with `ServiceLifetime.Scoped` (not configurable), and it's safe to call even after the module already registered a default provider (e.g. `UseInMemoryDatabase` for local dev) - it explicitly removes that prior registration first, since EF Core's `AddDbContextFactory` registers via `TryAdd` internally and would otherwise silently do nothing on a second call.

If your module's `DbContext` type is `internal` (the recommended default - see `app/AGENTS.md`-style infrastructure encapsulation rules in your own app), the host can never call `WithSqlServer<TModule, TContext>()` directly, since it can't name an internal type as a generic argument. Write your own zero-generic-parameter wrapper inside the module's assembly instead, mirroring `AddGreeting()`:

```csharp
// Inside the module's own assembly, where OrdersDbContext (internal) is nameable:
public static IModularModuleBuilder<IModularModule> WithSqlServer(
    this IModularModuleBuilder<IModularModule> builder,
    string connectionString)
    => builder.WithSqlServer<IModularModule, OrdersDbContext>(connectionString);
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
    modelBuilder.HasDefaultSchema("orders");
    modelBuilder.AddPolochonOutbox();
    modelBuilder.AddPolochonPoisonQueue(); // optional: a durable error queue
}

// At registration:
services.AddModule<OrdersModule>()
    .WithSqlServer<OrdersModule, OrdersDbContext>(connectionString)
    .WithSqlServerOutbox<OrdersModule, OrdersDbContext>()
    .WithSqlServerPoisonQueue<OrdersModule, OrdersDbContext>();
```

`UnitOfWork<TContext>` then checks each integration event (it must come back unchanged after a JSON round trip) and saves it **in the same transaction** as the changes that raised it. The event bus relays it **at least once**:

- a reader leases a message only while delivering it (`LeaseDuration`, default 5 minutes), so readers in several processes never relay the same message at once, and a crashed reader's messages are taken over once its lease expires;
- a message is completed once every destination has it, otherwise retried later for the remaining destinations only (stored in the `Destinations` column);
- a message is never dropped: only a row that cannot be read back, or one abandoned from the monitor, goes to the error queue;
- processed messages are deleted after `Retention` (default 1 day), during reads.

The SQL Server error queue keeps invalid and abandoned messages in a table of the module's database until they are deleted, requeued or purged from its monitor. Both check, when the module initializes, that their table is mapped in the context: a missing `AddPolochonOutbox()`/`AddPolochonPoisonQueue()` fails the host's startup with how to fix it, not the first message. See the package README for every option.

## Repository layout

- `src/`: production projects (`Polochon`, `Polochon.Abstractions`, `Polochon.Serilog`, `Polochon.Persistence.SqlServer`, `Polochon.Messaging.AzureQueue`, `Polochon.Messaging.SqlServer`, `Polochon.Validation.FluentValidation`).
- `tests/`: test projects.
- `samples/`: package usage samples (placeholder for now).
- `docs/`: public technical documentation (placeholder for now).

## License

MIT - see [LICENSE](LICENSE) for details.
