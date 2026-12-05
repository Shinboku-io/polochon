# Polochon.Messaging.SqlServer

A durable, transactional outbox, with its error queue, and a durable poison queue for Polochon modules, stored in the module's own SQL Server database.

By default, a module's integration events go to an in-memory outbox once its transaction has committed. A crash or restart loses them, and so does a crash between the commit and the hand-over. With this package:

- integration events are saved **in the same transaction** as the changes that raised them: both are saved, or neither is;
- the event bus relays them **at least once**: a delivery that fails or is interrupted is retried, so a receiving module can get the same message twice. Integration events are immutable records, and their handlers must be idempotent;
- a message is **never dropped**: only one that cannot be read back, that an operator abandons, or that reaches the event bus's `MaxDeliveryAttempts` (when set) goes to the outbox's error queue, from which it can be requeued.

## Setup

1. Map the tables in the module's `DbContext`, then add a migration:

   ```csharp
   protected override void OnModelCreating(ModelBuilder modelBuilder)
   {
       modelBuilder.HasDefaultSchema("orders");
       modelBuilder.AddPolochonOutbox();      // tables [orders].[OutboxMessages] and [orders].[OutboxErrors]
       modelBuilder.AddPolochonPoisonQueue(); // table [orders].[PoisonMessages], optional
   }
   ```

   Modules sharing a database must not share these tables: give each its own schema or table names. Both methods take an options callback naming the schema, tables, columns, indexes and primary keys, e.g. `AddPolochonOutbox(o => o.TableName = "Outbox")` (`SqlServerOutboxTables`) or `AddPolochonPoisonQueue(o => o.Schema = "messaging")` (`SqlServerPoisonQueueTable`).

2. Register them on the module's declaration, after its durable inbox and persistence:

   ```csharp
   services.AddPolochon(p => p
       .Declare<OrdersModule>(m => m
           .WithAzureQueueInbox(ordersInboxOptions)
           .WithSqlServer<OrdersDbContext>(connectionString)
           .WithSqlServerOutbox<OrdersDbContext>()
           .WithSqlServerPoisonQueue<OrdersDbContext>())
       .Host<OrdersModule>());
   ```

   `WithSqlServerPoisonQueue` replaces the module's poison queue: call it after the durable inbox (e.g. `WithAzureQueueInbox`, whose inbox comes with an Azure poison queue). A local module (hosted, not declared) takes the same calls on its host builder, `p.Host<OrdersModule>(h => h.WithSqlServer<OrdersDbContext>(connectionString).WithSqlServerOutbox<OrdersDbContext>())`. See the repository's README, "Declaring and hosting modules", for the full rules.

The module's `UnitOfWork<OrdersDbContext>` then checks each integration event and adds it to the context before `SaveChanges`. Nothing else changes in the module's code.

When the module initializes, both registrations check that `OrdersDbContext` can be created and maps their table. A missing `AddPolochonOutbox()` or `AddPolochonPoisonQueue()`, or a missing `WithSqlServer`, fails the host's startup with a message saying how to fix it, instead of failing on the first message. The check builds the EF model only: it does not connect to the database, so it does not check that the migration was applied.

## How it works

| Step | What happens |
|---|---|
| Commit | Each integration event is checked (`Validate`, below), then becomes a row (`MessageId`, type, JSON payload) saved with the module's changes. An invalid event fails the commit: nothing is saved. |
| Read | The event bus leases pending rows readable now, in batches (`UPDLOCK, READPAST`): their readable-from date (`LockedUntil`) moves to the end of the lease, so readers in other processes skip them. |
| Delivered | The row is marked processed. |
| Retried | The row is given back, readable again after the bus's delay, for the modules that did not get it only (stored as JSON in the `Destinations` column). It is never dead-lettered for failing, unless the event bus's `MaxDeliveryAttempts` is set: it then moves to the outbox's error queue, with those modules. |
| Process crash | The lease expires after `LeaseDuration` and another reader takes the row over. |
| Unknown type | A row whose type this process cannot load (e.g. written by a newer version during a rolling deployment) stays pending, read again after `UnknownTypeRetryDelay`. |
| Unreadable | A row whose JSON cannot be read, or whose type is not an integration event, is moved to the outbox's error queue with its original content, in one transaction: written there and marked processed, or left pending. |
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

## Events must survive a JSON round trip

Events are stored as JSON and read back when relayed. So `Validate` serializes each event, reads it back and serializes it again: if the two JSONs differ, or reading back fails, the event is invalid. The unit of work then throws an `InvalidIntegrationEventException` before saving anything, and `PublishMessageAsync` throws it before storing.

The error names the event type and the JSON paths that change (e.g. `$.Items[0].Price`), never their values, so personal data does not end up in logs. To debug, `exception.IntegrationEvent` holds the event itself, and `IncludePayloadInValidationErrors` adds the full JSON. Usual causes:

- a property without a public setter (or `init`) and no matching constructor parameter;
- a property declared as an abstract type or an interface;
- a property declared as a base type but holding a derived one (only the base type's properties are written).

Positional records and records with `init` properties round-trip without any change.

## Monitoring

The outbox, its error queue and the poison queue support every monitor capability. Resolve them from the module (`module.GetRequiredService<IOutboxMonitor>()`, its `ErrorQueue`, and `IPoisonQueueMonitor`):

- `CountAsync`: pending outbox messages, or error queue or poison queue rows;
- `GetStatisticsAsync`: for the outbox, the pending count, the oldest pending message, how many are leased or waiting for a retry and the highest attempt, in one query covered by the claim index;
- `PeekAsync(cursor, pageSize)`: messages in order, including those waiting for a retry, with their `VisibleAt`, `Attempt`, `LastError` and remaining `Destinations`;
- `IOutboxMonitor.AbandonAsync(id, reason)`: moves the message to the outbox's error queue, with the modules it is still owed to, and marks it processed, in one transaction;
- `IOutboxErrorQueueMonitor.RequeueAsync(id)`: puts the row back into the outbox, for the modules it was still owed to, and deletes it, in one transaction. A row whose type this process does not know, or whose content does not read back, stays;
- `IPoisonQueueMonitor.RequeueAsync(id, inbox)`: rebuilds the row's integration event (with the poison queue's serializer options), writes it to the inbox, then deletes the row. A row whose type this process does not know, or whose content does not read back, stays;
- `DeleteAsync(id)`, on both: deletes an error queue or poison queue row for good;
- `PurgeAsync(failedBefore)`, on both: deletes the rows failed before a time, or all of them, in batches of 1,000.

## Indexes

| Index | Table | Used by |
|---|---|---|
| `IX_{table}_Pending` on `Sequence`, filtered on pending rows, including `LockedUntil`, `Attempts`, `CreatedAt` | outbox | claiming rows, counting and the statistics |
| `IX_{table}_Processed` on `ProcessedAt`, filtered on processed rows | outbox | cleanup |
| `IX_{table}_MessageId`, unique, filtered on pending rows | outbox | abandoning a message by id |
| `IX_{table}_Id`, unique | outbox error queue, poison queue | deleting and requeueing a row by id |
| `IX_{table}_FailedAt` | outbox error queue, poison queue | purging by failure time |

Every other read goes through the primary key (`Sequence`). The options' `IndexName` callback renames them. Upgrading from an earlier version adds or changes some of them, and adds the `OutboxErrors` table: add a migration. The poison queue's default table is now `PoisonMessages`: set its `TableName` to keep an existing one.

## Limits

- Delivery is at least once. A message retried for some modules is not delivered again to the others, but a crash between a delivery and its settlement redelivers it to every destination. Handlers must be idempotent; `OutboxMessage.MessageId` identifies a message across attempts.
- A message retried later keeps its position: rows are read in sequence order among those readable.
- A message whose delivery keeps failing is retried until an operator abandons it from the monitor, or until the event bus's `MaxDeliveryAttempts` when set. Watch the outbox count and the retry logs.
- An event type that was really removed is retried forever as an unknown type: abandon its rows from the monitor.
- Only events committed through a `UnitOfWork` are transactional. `PublishMessageAsync` stores the event durably, but in a transaction of its own.
- Neither the outbox's error queue nor the poison queue has automatic retention: delete, requeue or purge their rows from their monitors once handled.
