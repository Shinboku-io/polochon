# Changelog

All notable changes to the Polochon kernel are documented in this file.
The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.10.0] - 2026-12-07

Minor release, with breaking changes: a process runs each module it knows as a **Host** (its commands,
queries and inbox, read by a message pump that is now on by default) or as a **Worker** (its worker inbox
only), or knows it as a facade. Worker messages let a module send itself work that only its Worker, with
the rights it needs, may do. A declaration takes any queues, in memory unless declared; SQL Server now
offers the inbox pair too, and a module may declare a durable worker inbox pair. Azure Storage queue names
and SQL Server schemas default to the module's name, and no two modules share a queue. Each module logs
one startup line saying how the process runs it. Read [Migrating from 0.9](#migrating-from-09): contexts
without a default schema need a migration, and Azure poison queues change name.

### Added

- **Workers** (`p.Worker<TModule>(w => ...)`, `IWorkerModuleBuilder`): a process runs a module as a Host
  or as a Worker, which processes the module's worker inbox only, never its inbox. A Worker builds the
  module fully, plus `ModuleBase.ConfigureWorkerServices` (a new protected virtual hook) and the module's
  worker message handlers and their validators, which no Host registers. By default it drains once:
  `host.RunWorkerAsync()` starts the host, drains the worker inbox of every Worker, relays once when the
  host runs the event bus, stops it, and returns an exit code (`0` every message handled, `1` a message
  failed or a queue could not be used, `2` it could not run or no module runs as a Worker draining once).
  `services.DrainWorkersAsync()` drains from a running host and returns each module's `InboxDrainResult`.
  `w.WithContinuousProcessing(options?)` processes the worker inbox until the process stops instead, and
  drains then leave it alone. The Worker builder also offers `WithOptions`, `WithFeatureManagement`,
  `WithQueueAdministration` and `ConfigureModule`. `ModuleBase.IsWorker` says whether a module runs as a
  Worker.
- **Worker inbox pair**, declared by `m.WithWorker(w => ...)` (`IWorkerDeclaration`,
  `IDurableWorkerDeclaration`): always durable, which the builder enforces. `w.WithAzureQueueInbox(options)`
  uses the queues `{module}-worker` and `{module}-worker-poison` unless named in the options;
  `w.WithSqlServerInbox<TContext>(options?)` the tables `WorkerMessages` and `WorkerPoisonMessages`, mapped
  by `modelBuilder.AddPolochonWorkerInbox(o => ...)` (record types `WorkerInboxRecord` and
  `WorkerPoisonRecord`); `w.WithDurableInbox(...)` a worker inbox of your own, its poison queue registered
  through `w.ConfigureInfrastructure(...)`. In the module's container, the pair is keyed services
  (`PolochonQueueKeys.Worker`) of `IInbox`, `IInboxWriter`, `IInboxReader`, `IInboxMonitor`, `IPoisonQueue`
  and `IPoisonQueueMonitor`.
- **Worker messages** (`Polochon.Abstractions.Messaging`): `IWorkerMessage`, a message a module sends itself
  through its outbox to its own worker inbox, and `IWorkerMessageHandler<TMessage>`, which handles it in a
  Worker and returns a `CommandResult`. `IWorkerMessage` is an `IQueuedMessage` and an
  `IMessage<CommandResult>`, not an `IIntegrationEvent` nor an `ICommand`: no dispatcher sends it, only the
  module's Worker runs it, and no other module ever receives it.
  - **Sending.** From an entity, `Entity<TIdentifier>.AddWorkerMessage` (`IWorkerMessageSource`), saved by
    the unit of work in the commit's transaction; at once, with `IWorkerMessageSender.SendAsync`
    (registered in every module); or from an integration event, with
    `IntegrationEventToWorkerMessageHandler<TEvent, TMessage>`. The module must declare a worker inbox and
    handle the message's type: otherwise `InvalidWorkerMessageException` is thrown, and a commit saves
    nothing.
  - **Handling.** A Worker runs each worker message through the module's message pipeline, as a command,
    in a DI scope of its own, as the system identity: the kernel's behaviors (telemetry, tagged
    `polochon.message.kind=worker_message`; `CommandResultBehavior`, which reports an exception as
    `UNEXPECTED_ERROR` and logs it; user identity), the module's `IPipelineBehavior<TRequest, TResponse>`s
    and `IMessageValidator<TRequest, TResponse>`s, then its handler. A worker message type has exactly one
    handler in its module: a module with several fails when it starts, in every mode.
  - **Settlement.** Success completes the message. A validator's `MessageValidationException` (whatever its
    code), a `PoisonMessageException`, a failed result that is a validation failure
    (`IntegrationEventHandlingException.IsValidationFailure`) or an unreadable message moves it to the
    worker poison queue. Any other failed result or exception leaves it in the worker inbox, retried later;
    several failures in a row stop the drain. A failed result is reported as a
    `WorkerMessageHandlingException` (its `Result`, and `IsPoison`, which `PoisonMessageException.IsPoison`
    honours) in the poison queue and in `InboxDrainResult.Error`.
- The event bus relays a worker message to the worker inbox of the module whose outbox holds it, kept in
  the message's destinations as `{module}#worker` (`EventBus.WorkerDestinationSuffix`,
  `EventBus.WorkerDestination`). Retries, the outbox error queue and requeueing work as for events. A
  facade relays them too.
- `ModuleQueue.WorkerInbox` and `ModuleQueue.WorkerPoisonQueue`: queue administration statistics report the
  worker pair when it is declared (`ModuleQueueStatistics.WorkerInbox`, `WorkerPoisonQueue`, `null`
  otherwise), and peek, abandon, delete, requeue and purge take the worker queues. A message requeued from
  the worker poison queue goes back to the worker inbox.
- `UnitOfWork<TContext>` has a constructor taking the module's `IWorkerMessageSender`, to save the worker
  messages its entities raise. `AddPolochonConventions` (and `IgnoreRaisedEvents`) ignore an entity's
  `WorkerMessages`.
- **SQL Server inbox pair** (`Polochon.Messaging.SqlServer`): `SqlServerInbox<TContext>` and its poison
  queue, `SqlServerPoisonQueue<TContext>`, two tables of the module's own `DbContext`. It behaves like the
  Azure Storage Queue inbox: rows are leased in batches (`UPDLOCK, READPAST`) in insertion order, their
  lease renewed while they are handled; completed rows are deleted; a failed message is hidden for
  `RetryDelay` (30 minutes) and retried, keeping its place, never dead-lettered; an invalid one is moved to
  the poison table in one statement; a row of a type this process does not know stays and is retried; an
  unreadable row goes to the poison table as found. Its monitor supports every capability; abandoning
  refuses a message being handled. Options: `SqlServerInboxOptions`, checked at registration.
  - `m.WithSqlServerInbox<TContext>()` declares the SQL Server inbox pair, and
    `m.WithSqlServerQueues<TContext>()` both SQL Server pairs (inbox and outbox). A local module takes both
    on its host builder.
  - `modelBuilder.AddPolochonInbox(o => ...)` maps the inbox table (`InboxMessages`) and its poison table
    (`PoisonMessages`), with the same naming options as the outbox (`SqlServerInboxTables`), and
    `modelBuilder.AddPolochonQueues()` both pairs with their default names. A missing mapping fails the
    module's startup, saying how to fix it.
  - `InboxRecordBase` and `PoisonRecordBase`: the columns of an inbox table and of a poison table, so one
    context can map several inbox pairs, each with its own record types (`InboxRecord`, `PoisonRecord`).
- `IQueuedMessage` (`Polochon.Abstractions.Messaging`): what a module's queues carry, stored by its type name
  and JSON payload. `IIntegrationEvent` and `IWorkerMessage` extend it.
- `ModuleNames.ToKebabCase` and `ModuleNames.ToSnakeCase` (`Polochon.Abstractions`): the names infrastructure
  derives from a module's name (`OrderHistory` → `order-history`, `order_history`).
- `UsePolochonModule(moduleName)` on a `DbContextOptionsBuilder` (`Polochon.Persistence.SqlServer`): ties a
  context to its module, for its default schema. Call it in the context's design-time factory.
- `QueueLocation` (`Polochon.Abstractions`): where one of a module's durable queues lives. Queue
  implementations register one per queue in the module's services. The Azure Storage queues report their
  account and name, the SQL Server queues (outbox pair included) their server, database, schema and table,
  never a credential.
- **No queue is shared.** At startup, the host fails when two modules, or two pairs of one module (e.g. its
  inbox and its worker inbox), report the same queue (same technology and address), naming the queue and
  the modules. A shared inbox gave each module the other's messages, and a shared poison queue requeued one
  module's messages into the other's inbox. The same names in two databases or two accounts are not shared.
- **One startup line per module.** Once every module has started, the host logs one structured line per
  module (Information) saying how it runs the module (`Host (inbox pump on)`, `Host (inbox pump off,
  drained on request)`, `Worker (worker inbox drained on request)`, `Worker (worker inbox processed
  continuously)` or `facade`); where each of its queue pairs is, from the `QueueLocation`s its queues
  report, `memory` for the in-memory ones, or the queue's type name when it reports none; and who relays its
  outbox (`relayed here` where the event bus runs, `relayed by another process` otherwise), e.g.
  `Module orders: Host (inbox pump on); outbox SQL Server sql01/shop/orders.OutboxMessages (errors sql01/shop/orders.OutboxErrors), relayed by another process; inbox Azure Storage Queue acct.queue.core.windows.net/orders-inbox (poison acct.queue.core.windows.net/orders-poison)`.
  Fields: `Module`, `Mode`, `Outbox`, `Relay`, `Inbox`, `WorkerInbox`.
- **Startup checks.** A facade or a Worker whose inbox is the in-memory one fails in a process running the
  event bus (nothing would read what it delivers there); a Worker, like a Host, fails in a process without
  the event bus when its outbox is the in-memory one; a worker inbox or worker poison queue that is an
  in-memory one fails; a local module with worker message handlers fails (it has no worker inbox); and
  `AddPolochon` refuses a Worker whose module declares no worker inbox.
- **Samples.** A notifications module, whose Host maps the orders module's new `OrderPlaced` event to a
  worker message and whose Worker sends the order confirmation with a sender only Workers register. It
  keeps both its queue pairs in SQL Server, in its default schema, and its worker inbox pair in Azure Storage
  Queues. The Microservices sample hosts it in `Shop.Orders.Api`; the new Worker sample
  (`samples/Worker`) runs its Worker job. The ConsoleDrain sample is removed.

### Changed (breaking)

- **A Host processes its inbox by default** (`Polochon`). Every module run with `p.Host<TModule>()` gets a
  message pump on its inbox; `h.WithoutInboxProcessing()` turns it off, and
  `h.WithInboxProcessing(InboxProcessingOptions)` tunes it. `WithAutoInboxProcessing` (both overloads),
  `InboxProcessingMode` and `InboxProcessingOptions.Mode` are removed: the pump reads the inbox when it
  starts, when this process delivers to it, and, for a durable inbox, on `Clock`; an in-memory inbox is
  not polled, only read once idle for `IdleSweep`, now a `TimeSpan` defaulting to 1 minute (it was
  optional, off by default). `DrainInboxAsync<TModule>` refuses a Host whose pump is on (and a Worker),
  `DrainInboxesAsync` drains the Hosts whose pump is off, and `RunInboxDrainAsync` returns `2` when no
  module is hosted with its pump off. `ModuleBase.ProcessInboxAsync` refuses a Worker.
- **Memory unless declared.** `p.Declare<TModule>(m => ...)` takes any declaration, or none
  (`p.Declare<TModule>()`): a queue pair it does not choose is the in-memory one. `IModuleInboxChoice` and
  `IDurableModuleDeclaration` are replaced by `IModuleDeclaration`, which has their members
  (`ConfigureInfrastructure`, `WithDurableInbox`) and `WithWorker`; every extension method on them
  (`WithAzureQueueInbox`, `WithSqlServerInbox`, `WithSqlServerQueues`, `WithSqlServerOutbox`,
  `WithSqlServer`, `WithQueueAdministration`) now extends `IModuleDeclaration` and returns it. The startup
  check refusing a declared module with an in-memory inbox is removed (see the facade check in Added); a
  declared module whose inbox is durable still fails with the in-memory poison queue.
- One process runs a module in one way: `Host<T>` and `Worker<T>` of the same module throw.
- `IModularModule` gains `WorkerInbox` and `CanHandleWorkerMessage`: a custom implementation must add them.
- **Azure Storage queues are named after their module by default** (`Polochon.Messaging.AzureQueue`).
  `PersistentInboxOptions.InboxQueueName` is no longer required, and `PoisonQueueName` no longer defaults
  to `error-queue`: left `null`, they become `{module}-inbox` and `{module}-poison`, the module's name in
  kebab-case (`order-history-inbox`). Explicit names are kept. Names are checked against Azure's rules when
  the module starts. `WithAzureQueueInbox` no longer uses the options instance itself, but a copy for each
  module, so one instance holding only `QueueEndpoint` can serve every module.
  `AzureQueueInbox` and `AzureQueuePoisonQueue`, when created directly, need their queue's name set.
- **A module's default SQL schema is its name in snake_case** (`Polochon.Persistence.SqlServer`). A context
  registered with `WithSqlServer` gets `order_history` as its default schema for a module named
  `OrderHistory`, its tables and Polochon's queue tables alike, unless its `OnModelCreating` calls
  `HasDefaultSchema`. EF Core's migrations history table is not affected: it stays unqualified, in the
  database user's default schema, unless `MigrationsHistoryTable` names its schema. Two modules sharing a context type each get their own
  model. When a module starts, it fails if its context's migrations put a table in another schema than its
  model does, saying how to fix it. `Polochon.Persistence.SqlServer` now depends on `Polochon`, for that
  check.
- **The queue contracts take `IQueuedMessage`, not `IIntegrationEvent`** (`Polochon.Abstractions`,
  `Polochon`). `IOutboxWriter.PublishMessageAsync` and `Validate`, `IInboxWriter.PublishMessageAsync` and
  `Validate`, `IInboxReader.ReadAllMessagesAsync` (now `IAsyncEnumerable<IQueuedMessage>`),
  `IPoisonQueue.PublishFailedMessageAsync`, `OutboxMessage.Message` and `InboxMessage.Message` with their
  constructors, and `ITransactionalOutboxWriter.AddToContext`. So do `AzureQueueInbox`'s protected
  `Deserialize`, `CreateEnvelope` and `Serialize`. A custom queue implementation (e.g. one given to
  `WithDurableInbox`) must change its signatures. Integration events are `IQueuedMessage`s, so code
  passing events compiles unchanged; code reading `Message` or `ReadAllMessagesAsync` as an
  `IIntegrationEvent` needs a cast. The stored format is unchanged: the kind follows from the type name.
- A queue reads back any `IQueuedMessage`: a stored type that is not one is unreadable, and dead-lettered
  as before ("not a queued message" instead of "not an integration event"). The event bus relays
  integration events and worker messages: an outbox message of another kind is moved to the outbox error
  queue ("No route for queued messages of kind ..."). An inbox handles integration events only, and a
  worker inbox worker messages only: a message of another kind is moved to its poison queue ("No handler
  for queued messages of kind ..."). The SQL Server queues' `PublishMessageAsync` still throws
  `InvalidIntegrationEventException` for an integration event they cannot store, and an `ArgumentException`
  for a message of another kind they cannot store.
- The startup log's "not processed automatically" line is replaced by the line per module (see Added): a
  log query on the old text must change.

### Changed

- `SqlServerPoisonQueue<TContext>` and `PoisonRecord` are no longer kept only to drain old rows: they are
  the SQL Server inbox's poison queue. `AddPolochonPoisonQueue` still maps the poison table alone, only for
  a module keeping an inbox of another technology to drain the rows a SQL Server poison queue wrote up to
  0.9.0; `AddPolochonInbox` maps it with the inbox table (do not call both).
- The SQL Server outbox builds its statements once per model rather than per context type, so two modules
  sharing a context type, each with its own default schema, each use their own tables.
- The SQL Server table mapping check skips a context that cannot be created at startup (e.g. a connection
  string resolved per request), instead of failing the module.
- `CommandResultBehavior` lets a worker message's `PoisonMessageException` and `MessageValidationException`
  through, so the Worker moves it to the poison queue. For commands and queries, a `MessageValidationException`
  behaves as before, and a `PoisonMessageException` reports `VALIDATION_FAILED` (see Fixed).
  `PolochonTelemetry` documents the new `worker_message` kind.
- `InboxMessage.RetryLaterAsync` documents that the order in which a retried message comes back depends on
  the inbox: the in-memory inbox moves it to the end of its queue, the SQL Server inbox keeps its place,
  Azure Storage Queues guarantee no order.

### Fixed

- A command handler throwing a `PoisonMessageException` was reported as `UNEXPECTED_ERROR`, so an integration
  event mapped to that command (`IntegrationEventToCommandHandler`) stayed in the inbox and was retried
  forever. `CommandResultBehavior` now reports it as `VALIDATION_FAILED`, with the exception's message as the
  one validation failure: by default, the event goes to the inbox's poison queue. A caller sending the
  command directly gets `VALIDATION_FAILED` too.
- A unit of work's `RollbackAsync` also discards the integration events collected by a commit that failed,
  so a later commit no longer publishes them.

### Migrating from 0.9

Follow these steps in order. Deploy the processes running the event bus first, as usual.

1. **Registration.** Code naming `IModuleInboxChoice` or `IDurableModuleDeclaration` (e.g. a helper taking
   a declaration) names `IModuleDeclaration` instead. A declaration no longer has to choose a durable
   inbox: check that every module other processes deliver to still declares one, since a facade with the
   in-memory inbox now fails at startup where the event bus runs. A custom `IModularModule` adds
   `WorkerInbox` and `CanHandleWorkerMessage`.
2. **The inbox pump is on by default.** Remove `WithAutoInboxProcessing(...)`: every `p.Host<T>()` now
   processes its module's inbox. An `InboxProcessingOptions { Mode = InProcess }` is the default behaviour
   for an in-memory inbox; for a durable one, keep its `Clock` in
   `h.WithInboxProcessing(new InboxProcessingOptions { Clock = ... })`. `IdleSweep` is now a `TimeSpan`.
3. **Hosts that must not process their inbox.** A host serving requests while another process handles the
   module's events, and a drain job calling `RunInboxDrainAsync`, add `h.WithoutInboxProcessing()`.
   Without it, the first becomes a reader of the inbox, with whatever rights it has, and the job exits with
   `2`. Where the job exists only to keep secured work away from the web hosts, consider a Worker instead
   (step 9): the inbox stays with the Hosts, and only the secured work moves.
4. **Azure Storage queue names.** `InboxQueueName` may now be left unset (`{module}-inbox`). A module that
   relied on the `error-queue` default for `PoisonQueueName` now uses `{module}-poison`. Polochon never
   creates queues: create it, then move what `error-queue` holds to the poison queue of the module each
   message belongs to. To keep `error-queue` instead, set `PoisonQueueName = "error-queue"`: possible for one
   module only, since two modules can no longer share a queue. Check that every queue name is unique and
   valid (3 to 63 lowercase letters, digits and single dashes), or the module fails at startup.
5. **SQL Server schemas.** A context registered with `WithSqlServer` and no `HasDefaultSchema` used `dbo`:
   it now uses the module's schema, and the module fails to start until its migrations agree. A context
   that calls `HasDefaultSchema` is unaffected. Choose one:
   - keep `dbo`: add `modelBuilder.HasDefaultSchema("dbo")` to `OnModelCreating`. No migration;
   - move to the module's schema: add `UsePolochonModule(moduleName)` to the context's design-time factory
     (`IDesignTimeDbContextFactory`), then add a migration, which creates the schema and moves every table
     to it, Polochon's queue tables included. Check it renames the tables rather than dropping and
     recreating them. EF Core's history table (`__EFMigrationsHistory`) does not move: it stays in the
     database user's default schema, so the migrations already applied are still found.
6. **SQL Server inbox (optional).** To keep a module's inbox in its database instead of Azure Storage
   Queues: map it (`AddPolochonInbox()`, or `AddPolochonQueues()` for both pairs), add a migration, and
   declare `WithSqlServerInbox<TContext>()` (or `WithSqlServerQueues<TContext>()`) instead of
   `WithAzureQueueInbox`. Drain the Azure inbox first, or requeue its messages. A module that kept
   `AddPolochonPoisonQueue()` to drain 0.9.0 rows replaces it with `AddPolochonInbox()`, whose poison table
   is the same: do not call both.
7. **Custom queues.** An outbox, inbox or poison queue of your own (e.g. given to `WithDurableInbox`) takes
   `IQueuedMessage` where it took `IIntegrationEvent`, and reads back any `IQueuedMessage` type; the event
   id it read as `message.Id` is now `(message as INotification)?.Id`, since a queued message need not have
   one. An `AzureQueueInbox` or `AzureQueuePoisonQueue` created directly needs its queue's name set.
8. **Logs and dashboards.** A log query on the 0.9 "not processed automatically" line uses the new startup
   line (`Module`, `Mode`, `Outbox`, `Relay`, `Inbox`, `WorkerInbox`). Check each process's lines after the
   upgrade: every inbox should be processed by some process, and every outbox relayed by one.
9. **Worker messages are opt-in.** Nothing changes until a module declares a worker inbox. To adopt them:
   declare one (`m.WithWorker(w => ...)`) and provision its queues or tables; add the module's
   `IWorkerMessage` types and their `IWorkerMessageHandler<T>` (and validators); register the services only
   a Worker may have in `ConfigureWorkerServices`; send the messages (`AddWorkerMessage` from entities, with
   the `UnitOfWork<TContext>` constructor taking `IWorkerMessageSender`; `IWorkerMessageSender`;
   `IntegrationEventToWorkerMessageHandler<TEvent, TMessage>`); and run the module with `p.Worker<T>()` in a
   job ending with `return await host.RunWorkerAsync();`. Deploy the processes relaying the module's outbox
   first, so they know its worker inbox.

## [0.9.1] - 2026-12-05

Patch release, fixing a design error in 0.9.0: a module's inbox and its poison queue are a pair, like
the outbox and its error queue, so a pair is always of one technology. In memory, both pairs; in SQL
Server, the outbox pair; in Azure Storage Queues, the inbox pair. 0.9.0 let a SQL Server poison queue
replace the Azure poison queue an inbox came with, which split the pair.

### Removed (breaking)

- `WithSqlServerPoisonQueue<TContext>()`, on module declarations and on host builders
  (`Polochon.Messaging.SqlServer`). A module's poison queue now comes with its inbox: an Azure Storage
  Queue (`PersistentInboxOptions.PoisonQueueName`) for `WithAzureQueueInbox`. A custom durable inbox
  (`WithDurableInbox`) registers its poison queue, of the same technology, with
  `ConfigureInfrastructure` before it.

### Changed

- `SqlServerPoisonQueue<TContext>`, `AddPolochonPoisonQueue` and `PoisonRecord` stay, only to drain the
  rows an earlier version wrote; nothing registers them any more.
- The samples keep each module's poison queue in Azure Storage Queues (`catalog-poison`,
  `orders-poison`), created with its inbox.
- The startup check rejecting an in-memory poison queue on a declared module now says to register one
  of the same technology as the inbox.

### Migrating from 0.9.0

If a module used `WithSqlServerPoisonQueue`:

1. Remove the call. The module's poison queue becomes the Azure one named by
   `PersistentInboxOptions.PoisonQueueName` (default `error-queue`): create that queue, since
   Polochon never creates queues.
2. Drain the SQL Server table (`PoisonMessages`): keep `AddPolochonPoisonQueue()` mapped, create a
   `SqlServerPoisonQueue<TContext>` directly, and requeue each row into the module's inbox
   (`RequeueAsync(id, inbox)`) or delete it. See the `Polochon.Messaging.SqlServer` README, "Poison
   queue rows from 0.9.0 and earlier".
3. Once the table is empty, remove `AddPolochonPoisonQueue()` and add a migration that drops it.

Upgrading from 0.8 straight to 0.9.1: follow [Migrating from 0.8](#migrating-from-08), except that
`WithSqlServerErrorQueue` has no replacement. Map its table with
`AddPolochonPoisonQueue(o => o.TableName = "ErrorMessages")`, which needs no schema change, and drain it
as above.

## [0.9.0] - 2026-12-05

Minor release, with breaking changes: modules are declared and hosted in `AddPolochon(p => ...)`, so a
modular monolith can run over several processes, every host knowing every module; each queue gets its own
dead-letter queue; inboxes are processed automatically or on request; and the event bus never drops a
message it still owes a module (#39, #40). It also fixes inbox processing in hosts running several modules,
and `WithSqlServer` in hosts swapping several modules to SQL Server. Read
[Migrating from 0.8](#migrating-from-08): the SQL Server queues need a migration. Includes the unreleased
0.8.1. Released by tagging `v0.9.0`.

### Added

- `EventBusOptions.UnreachableDestinationRetryDelay` (default 5 minutes): how long a message waits when a
  module it is still to be delivered to is not reachable from the relaying process.
- A package README for `Polochon`, `Polochon.Abstractions`, `Polochon.Persistence.SqlServer`,
  `Polochon.Messaging.AzureQueue`, `Polochon.Validation.FluentValidation` and `Polochon.Serilog`, which
  NuGet reported as missing ("Readme missing"). Every package now includes one. Planned as 0.8.1, never
  released on its own.
- `EventBusOptions.MaxDeliveryAttempts` (default unlimited): past that many attempts, a message some modules
  still did not get moves to the outbox's error queue with those modules, instead of being retried
  again. An operator can requeue it from there, for them only.
- **Inboxes processed on request.** `IServiceProvider.DrainInboxesAsync()` drains every module this host
  runs whose inbox is not processed automatically, then relays once. `IHost.RunInboxDrainAsync()` is the
  whole program of a job: it starts the host, drains, relays, stops the host, and returns the exit code
  (`0` every message handled, `1` a message failed or a queue could not be used, `2` it could not run).
  At startup, the host logs each module whose inbox is not processed automatically.
- **Samples** (`samples/`): one shop deployed as a monolith, as microservices with an event bus host of
  facades (SQL Server and Azure Storage Queues), and with an inbox drain job.

### Changed (breaking)

- `WithInboxProcessing` becomes `WithAutoInboxProcessing` (both overloads), on `Host<T>` only, and can be
  called once per module. `DrainInboxAsync<T>()` refuses a module whose inbox is processed automatically,
  or that the host does not register, and relays only when the host runs the event bus.
- **Modules are registered in `AddPolochon(p => ...)`, by declaring and hosting them.**
  `services.AddModule<T>()`, `services.AddInboxFacade<T>()` and `IModularModuleBuilder<T>` are removed.
  - `p.Declare<T>(m => ...)` describes a module and its durable infrastructure, ending with its durable
    inbox (`m.WithAzureQueueInbox(options)` or `m.WithDurableInbox(...)`). Every process that knows the
    module applies it. `p.Host<T>(h => ...)` runs the module in this process, with what applies only
    there (`WithAutoInboxProcessing`, `WithOptions`, `WithFeatureManagement`, `ConfigureModule`).
  - Declared and hosted, a module runs with its declaration; declared only, it is a **facade** (the old
    inbox facade): events go to its inbox, its commands and queries are refused. Hosted only, it is a
    **local** module, configured on its host builder alone. Every host must know every module: write
    the declarations once, in an extension method on `PolochonBuilder` that each host calls.
  - `p.WithoutEventBus()` (`PolochonOptions.EnableEventBus`) leaves the event bus out of the process.
  - `AddPolochon` is called once per host. `Declare<T>` or `Host<T>` twice for the same module throws.
  - The builders lose their module type parameter: `WithSqlServerOutbox<TContext>()`,
    `WithSqlServerPoisonQueue<TContext>()`, `WithSqlServer<TContext>(...)` and
    `WithQueueAdministration<TPolicy>()` take only their own. Their callbacks receive the module as
    `IModularModule`. `ModuleBase.IsInboxFacade` becomes `IsFacade`.
  - Extension packages build on `IModuleBuilder<TSelf>.Configure`, or on
    `IDurableModuleDeclaration.ConfigureInfrastructure` and `IHostedModuleBuilder.ConfigureModule`.
- **How modules are declared and hosted is checked.** `AddPolochon` rejects a local module in a host
  without the event bus or with facades: other processes would not know it. At startup, a module fails
  when:
  - it is declared and its host's callbacks replace a queue its declaration set (configure
    infrastructure in `Declare<T>`, which every process applies);
  - it is declared and its inbox or its poison queue is the in-memory one. A custom durable inbox
    (`WithDurableInbox`) now needs a durable poison queue too, e.g. `WithSqlServerPoisonQueue`. This
    replaces the facade-only check of 0.8.0;
  - its host runs without the event bus and its outbox is the in-memory one, which the process relaying
    it could not read.
- **Each queue has its own dead-letter queue** (#40). The module's single error queue is split in two
  pairs of the same durability: the **outbox and its error queue** (messages it could not relay), and
  the **inbox and its poison queue** (messages the module could not handle).
  - `IErrorQueue`/`IErrorQueueMonitor` become `IPoisonQueue`/`IPoisonQueueMonitor`, and
    `MemoryErrorQueue`, `SqlServerErrorQueue`, `AzureQueueErrorQueue` and `ErrorRecord` become
    `MemoryPoisonQueue`, `SqlServerPoisonQueue`, `AzureQueuePoisonQueue` and `PoisonRecord`.
  - New `IDeadLetterQueueMonitor` (delete, purge), the base of `IPoisonQueueMonitor` and of the new
    `IOutboxErrorQueueMonitor`, reached through `IOutboxMonitor.ErrorQueue`. An outbox comes with its
    error queue: `MemoryOutbox` keeps one in memory, `SqlServerOutbox` a table of the same `DbContext`.
  - `IOutboxMonitor.AbandonAsync` returns an `AbandonOutcome` (`Abandoned`, `NotFound`, `Leased`) and
    moves the message to the outbox's error queue with its remaining destinations. A message the event
    bus is relaying (leased) is left alone.
  - `IOutboxReader` gains `DeadLetterAsync`, which custom outboxes must implement.
  - Administration: `ModuleQueue` is now `Outbox`, `OutboxErrors`, `Inbox`, `PoisonQueue`;
    `ModuleQueueStatistics` reports the four queues; `DeleteErrorMessageCommand`,
    `RequeueErrorMessageCommand` and `PurgeErrorQueueCommand` take the dead-letter `Queue` they act on;
    a new failure code `QueueAdministrationCodes.MessageLeased` (-15).
  - `SqlServerOutbox` no longer takes an error queue: its constructor drops that parameter.
  - Azure: `PersistentInboxOptions.ErrorQueueName` becomes `PoisonQueueName`. Its default stays
    `error-queue`, so existing queues are kept.
- **SQL Server tables follow the database's naming conventions.** `AddPolochonOutbox` and
  `AddPolochonPoisonQueue` take an options callback (`SqlServerOutboxTables`, `SqlServerPoisonQueueTable`)
  for the schema, table, column, index and primary key names; their `(schema, tableName)` parameters
  are gone. Columns are no longer pinned to their property names: a model naming convention (e.g.
  `EFCore.NamingConventions`) now applies to them, and the queues' raw SQL reads every name from the
  model. `AddPolochonOutbox` also maps the outbox error queue table (`OutboxErrors`, `OutboxErrorRecord`).
  `AddPolochonErrorQueue` becomes `AddPolochonPoisonQueue`, whose default table is now `PoisonMessages`,
  and `WithSqlServerErrorQueue` becomes `WithSqlServerPoisonQueue`. **Add a migration.**

### Fixed

- **The event bus no longer completes a message it still owes to a module** (#39). A retried outbox
  message whose remaining destination is not registered in the relaying process, or does not handle the
  event there, was completed without being delivered, and nothing was logged. With a durable outbox
  relayed by several processes, that silently lost the event for that module. The destination is now
  kept: the message is retried for it after `UnreachableDestinationRetryDelay`, and an error is logged.
  Every process running the event bus must register every module, at least as a facade, and be
  deployed first. **Behavior change:** a destination that was removed for good is retried until an
  administrator abandons the message.
- **A requeued outbox message no longer goes to the wrong queue and gets lost** (#40). Requeueing a
  message abandoned from an outbox wrote it to the inbox of the module that published it, which has no
  handler for it, so it was consumed and deleted. It now goes back to its outbox, for the modules it was
  still owed to, so the event bus delivers it again. With SQL Server, the message moves between the
  outbox and its error queue in one transaction, and two concurrent requeues put it back once; a
  poison message requeued concurrently is also written to the inbox once.
- Abandoning an outbox message no longer ignores the lease: a message the event bus is relaying, some
  destinations of which may already have it, is left alone (`AbandonOutcome.Leased`).
- **Every module processed automatically now gets its inbox processor.** With several modules given
  inbox processing in one host, only the first one's inbox was processed: the others' processors were
  silently dropped (`AddHostedService` keeps one registration per type), and their inboxes filled up.
- **`WithSqlServer` replaces a module's default provider entirely.** Since EF Core 9 the default
  configuration (e.g. `UseInMemoryDatabase` in `ConfigureAdditionalServices`) was still applied on top of
  SQL Server, and two modules swapped to SQL Server in one process failed with "A call was made to
  'ConfigureWarnings' that changed an option that must be constant".

### Migrating from 0.8

**1. Registration.** Describe every module in one `AddPolochon` call. Every host declares every module (write
the declarations once, in an extension method on `PolochonBuilder`), then hosts the ones it runs:

```csharp
// 0.8
services.AddPolochon();
services.AddModule<SalesModule>()
    .WithAzureQueueInbox(salesInbox)
    .WithSqlServer<SalesModule, SalesDbContext>(connectionString)
    .WithSqlServerOutbox<SalesModule, SalesDbContext>()
    .WithSqlServerErrorQueue<SalesModule, SalesDbContext>()
    .WithInboxProcessing();
services.AddInboxFacade<BillingModule>().WithAzureQueueInbox(billingInbox);

// 0.9
services.AddPolochon(p => p
    .Declare<SalesModule>(m => m
        .WithAzureQueueInbox(salesInbox)
        .WithSqlServer<SalesDbContext>(connectionString)
        .WithSqlServerOutbox<SalesDbContext>()
        .WithSqlServerPoisonQueue<SalesDbContext>())
    .Declare<BillingModule>(m => m.WithAzureQueueInbox(billingInbox))   // a facade here
    .Host<SalesModule>(h => h.WithAutoInboxProcessing()));
```

A module hosted with in-memory queues and no other process (a monolith) needs no declaration:
`p.Host<SalesModule>(...)`. Then:

| 0.8 | 0.9 |
|---|---|
| `AddModule<T>()`, `AddInboxFacade<T>()`, `IModularModuleBuilder<T>` | `p.Host<T>(h => ...)`, `p.Declare<T>(m => ...)`, the module builders |
| `WithInboxProcessing(...)` | `WithAutoInboxProcessing(...)`, on `Host<T>` only |
| `WithSqlServer<TModule, TContext>`, `WithSqlServerOutbox<TModule, TContext>`, `WithQueueAdministration<TModule, TPolicy>` | the same with their own type argument only |
| `WithSqlServerErrorQueue<TModule, TContext>`, `AddPolochonErrorQueue(schema, table)` | `WithSqlServerPoisonQueue<TContext>`, `AddPolochonPoisonQueue(o => ...)` |
| `AddPolochonOutbox(schema, table)` | `AddPolochonOutbox(o => { o.Schema = ...; o.TableName = ...; })` |
| `IErrorQueue`, `IErrorQueueMonitor` | `IPoisonQueue`, `IPoisonQueueMonitor`; for the outbox, `IOutboxMonitor.ErrorQueue` |
| `ModuleQueue.ErrorQueue`; `DeleteErrorMessageCommand(module, id)` and the other dead-letter commands | `ModuleQueue.OutboxErrors` or `ModuleQueue.PoisonQueue`, passed to those commands |
| `ConfigureModule((services, module, host) => ...)` with a typed module | the same on `Host<T>`, with `module` as `IModularModule` |
| `ModuleBase.IsInboxFacade` | `ModuleBase.IsFacade` |
| Azure `PersistentInboxOptions.ErrorQueueName` | `PoisonQueueName` (same default, `error-queue`): rename the configuration key |

A declared module with a custom durable inbox (`WithDurableInbox`) also needs a durable poison queue. Deploy the
hosts running the event bus first, so they know every module before anyone writes to it.

**2. SQL Server schema.** Add a migration for every `DbContext` mapping Polochon's tables:

- `AddPolochonOutbox()` now also maps the outbox's error queue, a new `OutboxErrors` table. The outbox table
  itself is unchanged.
- The poison queue (0.8's error queue) has the same columns, under a new default name, `PoisonMessages`. Either
  keep the existing table, `AddPolochonPoisonQueue(o => o.TableName = "ErrorMessages")`, which needs no schema
  change; or adopt the new name. **Check the generated migration**: since the mapped type changed (`ErrorRecord`
  became `PoisonRecord`), EF Core may drop `ErrorMessages` and create `PoisonMessages` instead of renaming it,
  losing its rows. Move them in the migration, after creating `PoisonMessages` and before dropping
  `ErrorMessages` (`[schema]` being the context's schema):

  ```csharp
  migrationBuilder.Sql("""
      INSERT INTO [schema].[PoisonMessages] ([Id], [MessageType], [Content], [Error], [Source], [SourceMessageId], [Attempt], [FailedAt])
      SELECT [Id], [MessageType], [Content], [Error], [Source], [SourceMessageId], [Attempt], [FailedAt]
      FROM [schema].[ErrorMessages];
      """);
  ```

- 0.8's single error queue also held messages abandoned from the outbox. They move to the poison queue with the
  others, but requeueing one there sends it to its own module's inbox, as 0.8 did (#40). Find them, and
  republish the events that still need delivering rather than requeueing them:

  ```sql
  SELECT * FROM [schema].[PoisonMessages] WHERE [Error] LIKE '%Abandoned from the outbox monitor:%';
  ```

**3. Azure Storage Queues.** Rename `ErrorQueueName` to `PoisonQueueName` in configuration. The queues
themselves are unchanged: Polochon never creates them, so keep provisioning them with your infrastructure.

## [0.8.0] - 2026-12-04

Minor release: modules hosted in another process can receive events through an inbox facade, and
every module's queues can be administered from a dashboard, under a policy the application provides. The
SQL Server queues get the indexes these paths need: add a migration. Released by tagging `v0.8.0`.

### Added

- **Inbox facades** (#37): `services.AddInboxFacade<TModule>()` registers a module this process does not
  host, only relays integration events to, through its persistent inbox (e.g.
  `.WithAzureQueueInbox(options)`). It handles the events its module's handlers handle, read from its
  assemblies without building them; none of its services, `ConfigureAdditionalServices` or
  `OnInitializedAsync` run. The event bus treats it like any other destination. Its commands and queries
  fail clearly (through the host's dispatcher too), `WithInboxProcessing` is rejected, and a facade without
  a persistent inbox fails the host's startup. `ModuleBase.IsInboxFacade` tells which is which.
- **Queue administration**, sent through the host's `IPolochonDispatcher` and routed to the module they
  name (`IQueueAdministrationRequest.Module`): `GetQueueStatisticsQuery`, `PeekQueueMessagesQuery`,
  `AbandonQueueMessageCommand`, `DeleteErrorMessageCommand`, `RequeueErrorMessageCommand` and
  `PurgeErrorQueueCommand` (`Polochon.Abstractions.Messaging.Administration`). Every module handles them
  but rejects them all (`QueueAdministrationCodes.NotEnabled`) until it is given an
  `IQueueAdministrationPolicy`, implemented by the application:
  `.WithQueueAdministration<TModule, TPolicy>()`. The policy runs in the request's scope, after the
  request's own checks and before any validator or handler of the application.
- Monitors: `IQueueMonitor.GetStatisticsAsync` (count, oldest message, waiting messages, highest attempt),
  `IErrorQueueMonitor.RequeueAsync` (delivers an error queue message to an inbox again, then deletes it)
  and `IErrorQueueMonitor.PurgeAsync` (deletes the messages failed before a time, or all of them). They
  have default implementations, so existing monitors still compile; `RequeueAsync`'s throws
  `NotSupportedException`. The in-memory, SQL Server and Azure Storage Queue error queues implement
  requeue; the in-memory queues and the SQL Server outbox give every statistic.

### Changed

- **Breaking (startup):** a host whose modules share a name now fails at startup: the event bus tells
  destinations apart by name.
- `ModuleBase` configures its container in `InitializeAsync` instead of its constructor, so
  `ConfigureServices` is no longer called from a constructor. Nothing changes for modules overriding
  `ConfigureAdditionalServices` or `OnInitializedAsync`.
- Polochon.Messaging.SqlServer (add a migration):
  - `AddPolochonOutbox` maps a third filtered index, `IX_{table}_MessageId` (unique, over pending rows), so
    abandoning an outbox message seeks it by id instead of scanning the table; and `IX_{table}_Pending`
    also includes `Attempts` and `CreatedAt`, covering the statistics query.
  - `AddPolochonErrorQueue` maps `IX_{table}_FailedAt`, so purging by failure time does not scan the table.

## [0.7.2] - 2026-12-03

Patch release, no API change: every package now ships a build for .NET 11 next to .NET 10. Released by
tagging `v0.7.2`.

### Added

- `net11.0` builds of every package, alongside `net10.0`: NuGet picks the one matching the consumer.

### Changed

- The packages released with each .NET major (`Microsoft.Extensions.*`, `Microsoft.EntityFrameworkCore*`,
  `Serilog.Extensions.Hosting`) are depended on through a range up to the next major, per framework:
  `[10.0.15, 11.0.0)` on `net10.0` and `[11.0.0, 12.0.0)` on `net11.0`, instead of an exact minimum. Any
  later servicing release (security fixes) satisfies it without a Polochon release; referencing the next
  major's packages raises NU1608. Other dependencies keep one version for every framework.
- On `net11.0`, dependencies the framework already provides (e.g.
  `Microsoft.Extensions.DependencyInjection.Abstractions`) are not listed in the packages (SDK package
  pruning).
- Building Polochon needs the .NET 11 SDK (`global.json`), and running its tests the .NET 10 runtime too.
- Release tooling: dependency releases compare dependencies per target framework (leaving out pruned ones),
  and every release checks that each package ships a build for every target framework before pushing.

## [0.7.1] - 2026-12-03

Fix release, with breaking changes (pre-1.0): a simpler message lifecycle, so that a valid message is
never erased nor dead-lettered. Every message is validated before it is stored, settled explicitly
(completed, retried later, or dead-lettered only when invalid), and every queue can be monitored.
A message is never dropped silently. Released by tagging `v0.7.1`.

### Added

- `IOutboxWriter.Validate` and `IInboxWriter.Validate` (`MessageValidation`): whether a queue can
  store an event and read it back unchanged. Always valid in memory.
- `UnitOfWork<TContext>` validates every integration event before saving: an invalid one throws an
  `InvalidIntegrationEventException` (carrying the event and the changed JSON paths) and nothing is
  saved. The failure is logged and added to the current activity, without the event's values unless
  the outbox includes its payload. New optional `ILogger` constructor parameter.
- `IOutboxReader.RetryLaterAsync(message, delay, remainingDestinations)`: gives a message back, at
  the end of the queue, readable again after `delay`, for the listed modules only.
  `OutboxMessage.Destinations` carries them (`null` until the message was first dispatched).
- Event bus: check 1, does a module have a handler for the event; check 2, can its inbox store it.
  A message is completed once every destination has it; otherwise retried for the others only,
  after `EventBusOptions.InvalidForInboxRetryDelay` (5 minutes, check 2) or
  `EventBusOptions.DeliveryFailureRetryDelay` (30 seconds, the inbox write failed).
- `IInboxReader.ReceiveMessagesAsync` and `InboxMessage`, settled with `CompleteAsync`,
  `DeadLetterAsync(reason)` (written to the error queue, then removed; kept if that fails) or
  `RetryLaterAsync(reason)` (kept, hidden for the inbox's retry delay).
- `PoisonMessageException` and `PoisonMessageException.IsPoison`, and
  `IntegrationEventToCommandHandler.IsPoison(CommandResult)` (validation failures by default): which
  failures make a message invalid. Any other failure is retried, never dead-lettered.
- `InboxDrainResult.DeadLettered` and `Error`; `InboxProcessingOptions.RetryDelay` (5 seconds) and
  `MaxConsecutiveFailures` (3): a drain goes on past a failing message and stops after 3 failures in
  a row.
- `IOutboxMonitor`, `IInboxMonitor`, `IErrorQueueMonitor` (`IQueueMonitor`): count, peek by page
  (waiting messages included), abandon to the error queue, delete from the error queue, with the
  `QueueMonitorCapabilities` each supports. Resolved from each module's container.
- `IErrorQueue.PublishUnreadableMessageAsync(UnreadableMessage, exception)`, for a message that
  cannot be read back.
- In-memory outbox and inbox: leases and retry delays from a single readable-from date,
  `MemoryMessagingOptions` (`InboxRetryDelay` 30 minutes, `LeaseDuration` 5 minutes), monitors, and
  backlog telemetry (gauges `polochon.messaging.memory.pending`, `.waiting`, `.oldest_age`,
  `.max_attempt`; counter `polochon.messaging.postponed`). `MemoryErrorQueue` keeps its last 1,000
  messages and can be monitored.

- `Polochon.Messaging.SqlServer`:
  - `SqlServerOutbox.Validate` (JSON round trip, now always on), `RetryLaterAsync` (delay rounded
    up to whole seconds, remaining destinations in the new `Destinations` column) and the outbox
    monitor (`IOutboxMonitor`, every capability; abandoning writes the message to the error queue,
    then marks it processed);
  - `SqlServerOutboxOptions.IncludePayloadInValidationErrors` (off by default) and
    `UnknownTypeRetryDelay` (5 minutes): a row whose type this process cannot load stays pending;
    only invalid JSON or a type that is not an integration event is dead-lettered;
  - `SqlServerErrorQueue<TContext>`, `modelBuilder.AddPolochonErrorQueue()` and
    `WithSqlServerErrorQueue<TModule, TContext>()`: a durable error queue in the module's database,
    with its monitor (`IErrorQueueMonitor`);
  - `JsonRoundTrip` moves to `Polochon.Abstractions.Messaging` (public), shared by persistent queues;
  - `WithSqlServerOutbox` and `WithSqlServerErrorQueue` check at module startup that the context
    can be created and maps their table: a missing mapping fails the host's startup, not the first
    message.
- `Polochon.Messaging.AzureQueue`:
  - `AzureQueueInbox.Validate` (JSON round trip with the inbox's kebab-case settings, optional
    payload in failures through `PersistentInboxOptions.IncludePayloadInValidationErrors`);
  - messages received one at a time, kept invisible while handled by renewing their visibility
    (`PersistentInboxOptions.VisibilityTimeout`, 1 minute), and settled explicitly: deleted once
    handled, written to the module's error queue then deleted when invalid (kept if that write
    fails), hidden for `PersistentInboxOptions.RetryDelay` (30 minutes) when handling failed. A
    message of an unknown type is left in the queue; only an unreadable one is dead-lettered;
  - `AzureQueueErrorQueue`: the Azure error queue, now a class of its own, registered as the
    module's `IErrorQueue` by `WithAzureQueueInbox` (a later `WithSqlServerErrorQueue` replaces it);
  - degraded monitors (`QueueMonitorCapabilities.None`) for both: approximate count, first visible
    messages only, abandon or delete only while visible;
  - `IQueueClientProxy.UpdateMessageVisibilityAsync` and `GetPropertiesAsync`;
    `ErrorMessageEnvelope.SourceQueue`, `SourceMessageId` and `DequeueCount`;
  - `PersistentInboxOptions.DequeueCountWarningThreshold` (5): a warning above it, never a rejection.
- `IModuleStartupCheck`: checks registered in a module's container run once it is built
  (`ModuleBase.InitializeAsync`); a failing one fails the initialization, naming the module.
- `modelConfigurationBuilder.AddPolochonConventions()` (in `ConfigureConventions`): ignores the
  `DomainEvents`/`IntegrationEvents` collections of every aggregate, so no entity needs
  `IgnoreRaisedEvents()`.

### Changed

- **Breaking (`Polochon.Messaging.SqlServer`):** add a migration for the new `Destinations` column
  of the outbox table (and for the error queue table if you use it). `SqlServerOutboxOptions.MaxAttempts`
  and `VerifyRoundTrip` are removed: a valid message is never dead-lettered, and validation always
  runs (through the unit of work, or in `PublishMessageAsync`, which now throws
  `InvalidIntegrationEventException`).
- **Breaking (`Polochon.Messaging.AzureQueue`):** `AzureQueueInbox` no longer implements
  `IErrorQueue` (see `AzureQueueErrorQueue`), and takes the module's `IErrorQueue` in its
  constructor. `IQueueClientProxy` has two new members, for custom implementations. A message is no
  longer rejected after `MaxDequeueCount` receptions: that option is obsolete and only sets
  `DequeueCountWarningThreshold`.
- **Deprecated:** `EntityTypeBuilder.IgnoreRaisedEvents()`, replaced by
  `configurationBuilder.AddPolochonConventions()` in the `DbContext`'s `ConfigureConventions`, which
  ignores the raised-event collections of every aggregate at once. It will be removed in a later
  version.
- **Breaking:** `IOutboxReader.AbandonAsync` is replaced by `RetryLaterAsync`; `IOutboxWriter`,
  `IInboxWriter` and `IInboxReader` have new members (`Validate`, `ReceiveMessagesAsync`), and
  `IErrorQueue` has `PublishUnreadableMessageAsync`. Custom implementations must add them.
- **Breaking (behavior):** a handler failure is no longer dead-lettered: the message stays in the
  inbox and is retried after the retry delay. Only invalid messages go to the error queue. A
  converter whose business rejections must be dead-lettered overrides `IsPoison(CommandResult)`.
- `IInboxReader.ReadAllMessagesAsync` removes a message once the next one is requested, and keeps it
  if the caller's loop stops first.
- An abandoned message in `MemoryOutbox` is retried instead of dropped.

## [0.7.0] - 2026-12-02

Minor release with breaking changes (pre-1.0): the outbox reader contract now settles every
message it reads, so a durable outbox can retry them. Released by tagging `v0.7.0`.

### Added

- `Polochon.Messaging.SqlServer`: a durable, transactional outbox stored in the module's own SQL
  Server database. `modelBuilder.AddPolochonOutbox()` maps its table (with filtered indexes over
  pending and processed rows) into the module's `DbContext`, and
  `WithSqlServerOutbox<TModule, TContext>(SqlServerOutboxOptions?)` makes it the module's outbox.
  `UnitOfWork<TContext>` then saves integration events in the same transaction as the changes that
  raised them, and the event bus relays them at least once:
  - readers lease pending rows (`UPDLOCK, READPAST`), so several processes never relay the same
    row at once. A lease is only held during delivery and expires after `LeaseDuration`
    (default 5 minutes) if its process crashes;
  - a failed delivery is retried, and after `MaxAttempts` (default 5) the message goes to the
    module's `IErrorQueue`. A row leased more than `MaxAttempts` times without ever completing is
    rejected as poison;
  - processed rows older than `Retention` (default 1 day) are deleted during reads, at most every
    `CleanupInterval` (default 5 minutes), in batches of `CleanupBatchSize` (default 500). Pending
    rows are never deleted;
  - the table is only read when this process committed a message since the last read, or every
    `IdlePollInterval` (default 10 seconds);
  - before saving, each event is checked to be read back unchanged (`VerifyRoundTrip`, on by
    default): its type name must resolve back to its type, and its JSON must be the same after
    being read back and serialized again. Otherwise the commit throws, naming the JSON paths that
    change (never their values), and nothing is saved - instead of the event being dead-lettered,
    or delivered with missing values, after its transaction committed.
- `ITransactionalOutboxWriter` (in `Polochon.Persistence`): an `IOutboxWriter` that adds
  integration events to the unit of work's `DbContext` before `SaveChanges`. `UnitOfWork<TContext>`
  uses it when the module's outbox implements it, instead of publishing after the commit.
- `OutboxMessage`: an integration event read from an outbox, with a `MessageId` that stays the same
  across delivery attempts (for detecting duplicates) and its `Attempt` number.

### Changed

- **Breaking:** `IOutboxReader.DrainPendingMessagesAsync()` is replaced by
  `ReadPendingMessagesAsync()`, which returns `OutboxMessage`s instead of `IIntegrationEvent`s and
  no longer removes them on read. Each message must then be settled with `CompleteAsync()` once
  delivered, or `AbandonAsync(message, exception)` if delivery failed. Custom `IOutbox`
  implementations must implement the two new methods.
- `EventBus` now settles every message it relays: completed once delivered to every module handling
  it, abandoned with the delivery failure otherwise. With a durable outbox, an abandoned message is
  delivered again later to every destination, including those that already received it.
  `MemoryOutbox` keeps its behavior: an abandoned message is dropped, not retried.

## [0.6.0] - 2026-10-16

Minor release: new features only, no breaking change.

### Added

- `Polochon.Messaging.AzureQueue`: poison message rejection. `PersistentInboxOptions.MaxDequeueCount`
  (default 5) caps how many times a message can be received from the inbox queue. Past that, the
  message is moved to the error queue unprocessed and deleted, instead of being retried forever.
  This happens when earlier attempts never completed, e.g. a message that crashes the process or
  whose handling outlasts the visibility timeout. A handler that throws still sends the message to
  the error queue on the first attempt, as before.
- `WithInboxProcessing(InboxProcessingOptions)` and `InboxProcessingMode`: an inbox processor can
  now run in `InProcess` mode instead of polling. It reads the module's inbox once at startup, then
  only when this process's `EventBus` delivers a message into it, so a persistent inbox (e.g. Azure
  Storage Queue) costs no reads while the module is idle. Meant for modules hosted in the same
  process as every module publishing to them (a modular monolith); keep `Polling` (the default, and
  the behavior of `WithInboxProcessing(TimeSpan?)`) when other processes deliver into the inbox.
  `InboxProcessingOptions.IdleSweep` optionally reads the inbox after that long without a delivery,
  for messages that become readable again without one (e.g. after an interrupted processing attempt).
  `ModuleBase.Inbox` now raises the module's delivery signal after each write.
- On-demand inbox drain, for a module deployed on its own and started only when its inbox has
  messages (e.g. an Azure Container Apps job scaled by KEDA on the inbox queue) instead of polled by
  `WithInboxProcessing`. `ModuleBase.ProcessInboxAsync()` reads the inbox until it is empty,
  handling each message exactly like `InboxProcessor`, and returns an `InboxDrainResult` (processed
  and failed counts). `EventBus.RelayPendingMessagesAsync()` relays pending outbox messages right
  away instead of on the next bus tick. `IServiceProvider.DrainInboxAsync<TModule>()` chains both, so
  the process can stop without losing the integration events its handlers published.

## [0.5.0] - 2026-10-07

### Added

- `CommandResult.Errors`: every validation failure found when a validator rejected the command,
  filled by `CommandResultBehavior` from `MessageValidationException.Errors`, and
  `CommandResult.Failure(ResultCode, IReadOnlyList<ValidationError>)`.
- `IntegrationEventToCommandHandler.OnCommandHandledAsync` and `IntegrationEventHandlingException`
  (see Changed).
- `Polochon.FeatureManagement`: `WithFeatureManagement()` on a module builder adds
  Microsoft.FeatureManagement (`IFeatureManager`, `IVariantFeatureManager`) to the module's isolated
  container. Feature definitions are forwarded from the host's `IFeatureDefinitionProvider`, so the
  definition source (appsettings, Azure App Configuration, ...) and its plumbing stay host-side.
  Requires the host to register feature management: `services.AddPolochon().WithFeatureManagement()`,
  which reads definitions from configuration and reuses any feature management registered earlier
  (e.g. by the Azure App Configuration package) instead of registering it twice.
- `Polochon` now depends on `Microsoft.FeatureManagement`.
- New package `Polochon.FeatureManagement.Azure`: `AddAzureAppConfigurationFeatureFlags()`
  on the host builder loads feature flags from an Azure App Configuration store (endpoint + Managed
  Identity or connection string, per-environment label, optional Key Vault-backed settings) and
  refreshes them in the background. Host-level only: modules keep using `WithFeatureManagement()`.

- Telemetry, on by default in every module and exporter-agnostic (`System.Diagnostics` APIs):
  `IModuleTelemetry` (an `ActivitySource` and a `Meter` named `Polochon.Modules.{module}`), an
  activity per command and query handled plus the `polochon.message.duration` histogram, and
  `ExternalResourceProxy<TResource>` tracing calls to uninstrumented external resources as client
  activities timed in `polochon.dependency.duration`. Names are constants on `PolochonTelemetry`.
- `Polochon` now depends on `Microsoft.Extensions.Diagnostics` (`IMeterFactory`).
- New package `Polochon.Telemetry.OpenTelemetry`: `services.AddPolochon().WithOpenTelemetry()` sets up
  the host's OpenTelemetry pipeline (every module's traces and metrics, host logs, sampling, OTLP
  when `OTEL_EXPORTER_OTLP_ENDPOINT` is set, console), and the module-level `WithOpenTelemetry()`
  exports a module's logs through it, tagged `polochon.module`.
- New package `Polochon.Telemetry.AzureMonitor`: `.WithAzureMonitor()`, chained after
  `WithOpenTelemetry()`, exports that pipeline to Application Insights, only for the signals the
  host collects and at the host's sampling rate.

### Changed

- **Breaking:** there are no commands without a result any more. `ICommand` is now an alias of
  `ICommand<CommandResult>` (instead of `ICommand<Unit>`), and `ICommandHandler<TCommand>` an alias
  of `ICommandHandler<TCommand, CommandResult>` - so a handler implementing only the one-argument
  interface is now found by the assembly scan (it was silently skipped before). The
  `IPolochonDispatcher.SendCommandAsync(ICommand)` overload returning a bare `ValueTask` was removed:
  `SendCommandAsync` always returns the command's response. Migration: return `CommandResult`
  instead of `Unit` from `ICommand` handlers and validators. Exceptions thrown while handling an
  `ICommand` are now reported as a failed `CommandResult` by `CommandResultBehavior` instead of
  propagating.
- **Breaking:** `ResultCode.IsOk` is now `Code >= 0`: zero or positive codes report a success
  (business success codes such as `ITEM_CREATED`), negative codes a failure. Migration: make every
  module failure code negative. `CommandResult.Success(ResultCode)` reports a business success
  code; `CommandResult.Success(ResultCode)` and `CommandResult.Failure(ResultCode)` throw an
  `ArgumentException` when handed a code of the wrong sign.
- `IntegrationEventToCommandHandler<TEvent, TCommand>` now awaits the mapped command's result and
  hands it to the new `protected virtual OnCommandHandledAsync`. By default, a failed result throws
  the new `IntegrationEventHandlingException`, so the event is still reported as failed (and sent to
  the error queue by the inbox processor) now that command exceptions are reported as results.

- **Breaking:** `IModularModuleBuilder<TModule>.ConfigureModule` now takes an
  `Action<IServiceCollection, TModule, IServiceProvider>`; the third argument is the host's root
  service provider. The `Action<IServiceCollection, TModule>` overload was removed.
  Migration: add a discarded third parameter, e.g. `ConfigureModule((services, module) => ...)`
  becomes `ConfigureModule((services, module, _) => ...)`. Name it instead of using `_` when the
  lambda body itself uses a `_ = ...` discard: a lone `_` lambda parameter is a real parameter.
- **Breaking:** a module only sees its own feature flags: the host's flags named
  `{module name}.{flag}` (prefix matched ignoring case), under their short name. The `inventory`
  module's `IsEnabledAsync("BulkImport")` reads the host's `inventory.BulkImport`; other modules'
  flags and unprefixed flags are invisible to it. Migration: prefix every module flag defined on the
  host (appsettings, Azure App Configuration) with the module name.
- `Polochon.Serilog`: `WithSerilog()`, host and module, now also hands every event to the other
  logging providers of its container (e.g. OpenTelemetry's), and removes Polochon's base console
  provider there, which Serilog's own console sink replaces.
