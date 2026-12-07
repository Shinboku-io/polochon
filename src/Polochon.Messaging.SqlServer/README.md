# Polochon.Messaging.SqlServer

Durable queues for Polochon modules, stored in the module's own SQL Server database, as two pairs of tables of the module's `DbContext`:

- a transactional **outbox** and its error queue (`WithSqlServerOutbox`);
- an **inbox** and its poison queue (`WithSqlServerInbox`, see [Inbox pair](#inbox-pair)), and a **worker inbox** and its poison queue (`WithWorker(w => w.WithSqlServerInbox<TContext>())`).

A queue and its dead-letter queue always come together, in one technology. A module can take both SQL Server pairs (`WithSqlServerQueues`), or the outbox pair only, with an inbox pair of another technology (e.g. `WithAzureQueueInbox` from `Polochon.Messaging.AzureQueue`).

By default, a module's integration events (and worker messages) go to an in-memory outbox once its transaction has committed. A crash or restart loses them, and so does a crash between the commit and the hand-over. With this package:

- integration events are saved **in the same transaction** as the changes that raised them: both are saved, or neither is;
- the event bus relays them **at least once**: a delivery that fails or is interrupted is retried, so a receiving module can get the same message twice. Integration events are immutable records, and their handlers must be idempotent;
- a message is **never dropped**: only one that cannot be read back, that an operator abandons, or that reaches the event bus's `MaxDeliveryAttempts` (when set) goes to the outbox's error queue, from which it can be requeued.

## Setup

1. Map the outbox tables in the module's `DbContext`, then add a migration:

   ```csharp
   protected override void OnModelCreating(ModelBuilder modelBuilder)
   {
       modelBuilder.AddPolochonOutbox(); // tables [orders].[OutboxMessages] and [orders].[OutboxErrors]
   }
   ```

   The tables follow the context's default schema: registered with `WithSqlServer` (`Polochon.Persistence.SqlServer`), it is the module's name in snake_case (`orders` here, `order_history` for `OrderHistory`) unless `OnModelCreating` calls `HasDefaultSchema`. Modules sharing a database must not share these tables: give each its own schema or table names; the host refuses to start when two modules use the same table. The options callback names the schema, tables, columns, indexes and primary keys, e.g. `AddPolochonOutbox(o => o.TableName = "Outbox")` (`SqlServerOutboxTables`).

2. Register the outbox on the module's declaration, with the context's persistence:

   ```csharp
   services.AddPolochon(p => p
       .Declare<OrdersModule>(m => m
           .WithAzureQueueInbox(ordersInboxOptions)
           .WithSqlServer<OrdersDbContext>(connectionString)
           .WithSqlServerOutbox<OrdersDbContext>())
       .Host<OrdersModule>());
   ```

   A local module (hosted, not declared) takes the same calls on its host builder, `p.Host<OrdersModule>(h => h.WithSqlServer<OrdersDbContext>(connectionString).WithSqlServerOutbox<OrdersDbContext>())`. See the repository's README, "Declaring and running modules", for the full rules.

The module's `UnitOfWork<OrdersDbContext>` then checks each integration event and adds it to the context before `SaveChanges`. Nothing else changes in the module's code.

When the module initializes, the outbox checks that `OrdersDbContext` can be created and maps its tables. A missing `AddPolochonOutbox()`, or a missing `WithSqlServer`, fails the host's startup with a message saying how to fix it, instead of failing on the first message. The check builds the EF model only: it does not connect to the database, so it does not check that the migration was applied.

## How it works

| Step | What happens |
|---|---|
| Commit | Each integration event is checked (`Validate`, below), then becomes a row (`MessageId`, type, JSON payload) saved with the module's changes. An invalid event fails the commit: nothing is saved. |
| Read | The event bus leases pending rows readable now, in batches (`UPDLOCK, READPAST`): their readable-from date (`LockedUntil`) moves to the end of the lease, so readers in other processes skip them. |
| Delivered | The row is marked processed. |
| Retried | The row is given back, readable again after the bus's delay, for the modules that did not get it only (stored as JSON in the `Destinations` column). It is never dead-lettered for failing, unless the event bus's `MaxDeliveryAttempts` is set: it then moves to the outbox's error queue, with those modules. |
| Process crash | The lease expires after `LeaseDuration` and another reader takes the row over. |
| Unknown type | A row whose type this process cannot load (e.g. written by a newer version during a rolling deployment) stays pending, read again after `UnknownTypeRetryDelay`. |
| Unreadable | A row whose JSON cannot be read, or whose type is not a queued message, is moved to the outbox's error queue with its original content, in one transaction: written there and marked processed, or left pending. |
| Cleanup | During reads, at most every `CleanupInterval`, processed rows older than `Retention` are deleted in batches. Pending rows are never deleted. |

All dates come from the database clock, so leases hold across processes.

## Options

| Option | Default | Meaning |
|---|---|---|
| `LeaseDuration` | 5 minutes | How long a reader holds a message it is delivering. Released as soon as it is settled, so it only delays a retry after a crash. |
| `Retention` | 1 day | How long a processed message is kept before it is deleted. |
| `CleanupInterval` | 5 minutes | Shortest time between two deletions of expired messages. |
| `CleanupBatchSize` | 500 | Most rows deleted at once, to avoid locking the whole table. |
| `ClaimBatchSize` | 50 | Most rows leased by one query. |
| `UnknownTypeRetryDelay` | 5 minutes | How long a row whose type this process cannot load waits before it is read again. |
| `IdlePollInterval` | 10 seconds | How often the table is read when this process has committed nothing since the last read. Messages this process commits are relayed on the next bus pass regardless. |
| `IncludePayloadInValidationErrors` | `false` | Puts the event's full JSON in a failed validation, logged by the unit of work. For debugging: it may hold personal data. |
| `SerializerOptions` | `JsonSerializerDefaults.General` | How events are serialized. |

The retry delays themselves (5 minutes when a module's inbox cannot store the event, 30 seconds when writing to it failed) are the event bus's: see `EventBusOptions`.

## Messages must survive a JSON round trip

Messages are stored as JSON and read back when relayed. So `Validate` serializes each one, reads it back and serializes it again: if the two JSONs differ, or reading back fails, the message is invalid. For an integration event, the unit of work then throws an `InvalidIntegrationEventException` before saving anything, and `PublishMessageAsync` throws it before storing; for an invalid message of another kind (a worker message), `PublishMessageAsync` throws an `ArgumentException`.

The error names the event type and the JSON paths that change (e.g. `$.Items[0].Price`), never their values, so personal data does not end up in logs. To debug, `exception.IntegrationEvent` holds the event itself, and `IncludePayloadInValidationErrors` adds the full JSON. Usual causes:

- a property without a public setter (or `init`) and no matching constructor parameter;
- a property declared as an abstract type or an interface;
- a property declared as a base type but holding a derived one (only the base type's properties are written).

Positional records and records with `init` properties round-trip without any change.

## Monitoring

The outbox and its error queue support every monitor capability. Resolve them from the module (`module.GetRequiredService<IOutboxMonitor>()` and its `ErrorQueue`):

- `CountAsync`: pending outbox messages, or error queue rows;
- `GetStatisticsAsync`: for the outbox, the pending count, the oldest pending message, how many are leased or waiting for a retry and the highest attempt, in one query covered by the claim index;
- `PeekAsync(cursor, pageSize)`: messages in order, including those waiting for a retry, with their `VisibleAt`, `Attempt`, `LastError` and remaining `Destinations`;
- `IOutboxMonitor.AbandonAsync(id, reason)`: moves the message to the outbox's error queue, with the modules it is still owed to, and marks it processed, in one transaction;
- `IOutboxErrorQueueMonitor.RequeueAsync(id)`: puts the row back into the outbox, for the modules it was still owed to, and deletes it, in one transaction. A row whose type this process does not know, or whose content does not read back, stays;
- `DeleteAsync(id)`: deletes an error queue row for good;
- `PurgeAsync(failedBefore)`: deletes the rows failed before a time, or all of them, in batches of 1,000.

## Indexes

| Index | Table | Used by |
|---|---|---|
| `IX_{table}_Pending` on `Sequence`, filtered on pending rows, including `LockedUntil`, `Attempts`, `CreatedAt` | outbox | claiming rows, counting and the statistics |
| `IX_{table}_Processed` on `ProcessedAt`, filtered on processed rows | outbox | cleanup |
| `IX_{table}_MessageId`, unique, filtered on pending rows | outbox | abandoning a message by id |
| `IX_{table}_Id`, unique | outbox error queue | deleting and requeueing a row by id |
| `IX_{table}_FailedAt` | outbox error queue | purging by failure time |

Every other read goes through the primary key (`Sequence`). The options' `IndexName` callback renames them. Upgrading from an earlier version adds or changes some of them, and adds the `OutboxErrors` table: add a migration.

## Inbox pair

`WithSqlServerInbox<TContext>()` gives a module a durable inbox in its own database, with its poison queue in the same database. Processes relaying events to the module (the event bus, facades included) write to its inbox table, so its declaration registers the context's persistence too:

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.AddPolochonQueues(); // [orders].[OutboxMessages], [OutboxErrors], [InboxMessages], [PoisonMessages]
}

services.AddPolochon(p => p
    .Declare<OrdersModule>(m => m
        .WithSqlServerQueues<OrdersDbContext>()   // or .WithSqlServerInbox<OrdersDbContext>() and an outbox of your choice
        .WithSqlServer<OrdersDbContext>(connectionString))
    .Host<OrdersModule>());
```

`AddPolochonInbox(o => ...)` maps the inbox pair alone (`SqlServerInboxTables`: schema, `TableName`, `PoisonTableName`, columns, indexes, keys). A local module takes `WithSqlServerInbox`/`WithSqlServerQueues` on its host builder. A missing mapping fails the module's startup with how to fix it.

A worker inbox pair (see the repository's README, "Workers and worker messages") is a second inbox pair in the same database, with tables of its own: `m.WithWorker(w => w.WithSqlServerInbox<OrdersDbContext>())`, mapped by `modelBuilder.AddPolochonWorkerInbox()` (`[WorkerMessages]`, `[WorkerPoisonMessages]`, renamed with the same `SqlServerInboxTables` options). It behaves like the inbox below.

It behaves like the Azure Storage Queue inbox:

| Step | What happens |
|---|---|
| Delivered | The event bus checks the event (`Validate`: a JSON round trip), then inserts a row (`MessageId`, type, JSON payload). |
| Received | Readable rows are leased in batches (`ClaimBatchSize`, `UPDLOCK, READPAST`), in insertion order, and handed out one at a time. Readers in other processes skip them. The batch's lease (`LeaseDuration`) is renewed every half of it while its messages are handled. |
| Completed | The row is deleted. |
| Retried | The lease is released, with the error; the row is hidden for `RetryDelay` (30 minutes by default) and keeps its place in insertion order, unlike the in-memory inbox, which moves it to the end. A valid message is never dead-lettered for failing. |
| Dead-lettered | Invalid (`PoisonMessageException`, validation): the row is moved to the poison table in one statement, as stored, with the reason. |
| Left unsettled | A message not settled when the next is requested, or when the enumeration stops, is readable again at once; rows leased but never handed out get their attempt back. |
| Process crash | The lease expires and another reader receives the row. |
| Unknown type | A row whose type this process cannot load (e.g. during a rolling deployment) stays, with a warning, received again after `UnknownTypeRetryDelay`. |
| Unreadable | A row whose JSON cannot be read, or whose type is not a queued message, is moved to the poison table as found. A message of the wrong kind (an integration event in a worker inbox, a worker message in an inbox) goes to the poison table too. |

Its monitor (`IInboxMonitor`) and the poison queue's (`IPoisonQueueMonitor`) support every capability: exact counts, paging through every row (with `VisibleAt` and `LastError` for the inbox), statistics in one query, abandon (moved to the poison table in one statement; a message being handled is refused, `false`), delete, purge, and requeue from the poison table back into the module's inbox.

| Option | Default | Meaning |
|---|---|---|
| `LeaseDuration` | 1 minute | How long readers skip a received message. Renewed while it is handled, so it only bounds the wait after a crash. |
| `RetryDelay` | 30 minutes | How long a message whose handling failed waits before it is received again. |
| `UnknownTypeRetryDelay` | 5 minutes | How long a row whose type this process cannot load waits. |
| `ClaimBatchSize` | 10 | Most rows leased by one query. |
| `AttemptWarningThreshold` | 5 | Attempt number above which receiving a message logs a warning. It is never removed for it. |
| `IncludePayloadInValidationErrors` | `false` | Puts the event's full JSON in a failed validation. For debugging: it may hold personal data. |
| `SerializerOptions` | `JsonSerializerDefaults.General` | How events are serialized, in the inbox and the poison table. |

Indexes: `IX_{table}_Pending` on `Sequence`, including `LockedUntil`, `Attempts`, `CreatedAt`, for claiming and the statistics (no filter: every row is still to be handled); `IX_{table}_MessageId`, unique, for abandoning. The poison table keeps `IX_{table}_Id` and `IX_{table}_FailedAt`.

## Queue locations

Each SQL Server queue reports where it is: server, database, schema and table (`db.example.net/Sales/orders.InboxMessages`), read from the module's connection string without opening it, never with its credentials. The host refuses to start when two modules use the same table. A module whose context cannot be created at startup (e.g. a connection string resolved per request) reports an address of its own instead.

## Poison queue rows from 0.9.0 and earlier

Up to 0.9.0, `WithSqlServerPoisonQueue` put a module's poison queue in a SQL Server table (`PoisonMessages`, `ErrorMessages` before 0.9), next to an inbox of another technology. 0.9.1 removes it: an inbox and its poison queue are a pair, so the poison queue now comes with the inbox (an Azure Storage Queue for `WithAzureQueueInbox`, the same `PoisonMessages` table for `WithSqlServerInbox`). A module moving to the SQL Server inbox keeps its rows in that table. A module keeping an inbox of another technology drains them:

1. Keep `AddPolochonPoisonQueue()` in the `DbContext` for now, so the table stays mapped.
2. Read the rows with a `SqlServerPoisonQueue<TContext>` created directly, and requeue each into the module's inbox, or delete it:

   ```csharp
   var oldPoison = new SqlServerPoisonQueue<OrdersDbContext>(
       module.GetRequiredService<IServiceScopeFactory>(),
       loggerFactory.CreateLogger<SqlServerPoisonQueue<OrdersDbContext>>());
   var inbox = module.GetRequiredService<IInbox>();
   var page = await oldPoison.PeekAsync(cursor: null, pageSize: 100, cancellationToken);
   foreach (var message in page.Messages)
   {
       _ = await oldPoison.RequeueAsync(message.Id, inbox, cancellationToken);   // or DeleteAsync
   }
   ```

3. Once the table is empty, remove `AddPolochonPoisonQueue()` and add a migration that drops it.

## Limits

- Delivery is at least once. A message retried for some modules is not delivered again to the others, but a crash between a delivery and its settlement redelivers it to every destination. Handlers must be idempotent; `OutboxMessage.MessageId` identifies a message across attempts.
- A message retried later keeps its position: rows are read in sequence order among those readable.
- A message whose delivery keeps failing is retried until an operator abandons it from the monitor, or until the event bus's `MaxDeliveryAttempts` when set. Watch the outbox count and the retry logs.
- An event type that was really removed is retried forever as an unknown type: abandon its rows from the monitor.
- Only events committed through a `UnitOfWork` are transactional. `PublishMessageAsync` stores the event durably, but in a transaction of its own.
- The outbox's error queue has no automatic retention: delete, requeue or purge its rows from its monitor once handled.
