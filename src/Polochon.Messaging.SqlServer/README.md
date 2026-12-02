# Polochon.Messaging.SqlServer

A durable, transactional outbox for Polochon modules, stored in the module's own SQL Server database.

By default, a module's integration events go to an in-memory outbox once its transaction has committed. A crash or restart loses them, and so does a crash between the commit and the hand-over. With this package:

- integration events are saved **in the same transaction** as the changes that raised them: both are saved, or neither is;
- the event bus relays them **at least once**: a delivery that fails or is interrupted is retried, so a receiving module can get the same message twice;
- a message that keeps failing goes to the module's `IErrorQueue` after `MaxAttempts`.

## Setup

1. Map the outbox table in the module's `DbContext`, then add a migration:

   ```csharp
   protected override void OnModelCreating(ModelBuilder modelBuilder)
   {
       modelBuilder.HasDefaultSchema("orders");
       modelBuilder.AddPolochonOutbox(); // table [orders].[OutboxMessages]
   }
   ```

   Modules sharing a database must not share an outbox table: give each its own schema or table name.

2. Register it on the module, after its persistence:

   ```csharp
   services.AddModule<OrdersModule>()
       .WithSqlServer<OrdersModule, OrdersDbContext>(connectionString)
       .WithSqlServerOutbox<OrdersModule, OrdersDbContext>();
   ```

The module's `UnitOfWork<OrdersDbContext>` then adds raised integration events to the context before `SaveChanges`. Nothing else changes in the module's code.

## How it works

| Step | What happens |
|---|---|
| Commit | Each integration event becomes a row (`MessageId`, type, JSON payload) saved with the module's changes. |
| Read | The event bus leases pending rows in batches (`UPDLOCK, READPAST`), so readers in several processes never relay the same row at once. |
| Delivered | The row is marked processed. |
| Failed | The lease is given back and the row is retried on a later read. After `MaxAttempts`, it goes to the `IErrorQueue` and is marked processed. |
| Process crash | The lease expires after `LeaseDuration` and another reader takes the row over. A row leased more than `MaxAttempts` times is rejected as poison. |
| Cleanup | During reads, at most every `CleanupInterval`, processed rows older than `Retention` are deleted in batches. Pending rows are never deleted. |

All dates come from the database clock, so leases hold across processes.

## Options

| Option | Default | Meaning |
|---|---|---|
| `LeaseDuration` | 5 minutes | How long a reader holds a message it is delivering. Released as soon as delivery succeeds or fails, so it only delays a retry after a crash. |
| `Retention` | 1 day | How long a processed message is kept before it is deleted. |
| `CleanupInterval` | 5 minutes | Shortest time between two deletions of expired messages. |
| `CleanupBatchSize` | 500 | Most rows deleted at once, to avoid locking the whole table. |
| `ClaimBatchSize` | 50 | Most rows leased by one query. |
| `MaxAttempts` | 5 | Delivery attempts before a message goes to the error queue. |
| `IdlePollInterval` | 10 seconds | How often the table is read when this process has committed nothing since the last read. Messages this process commits are relayed on the next bus pass regardless. |
| `VerifyRoundTrip` | `true` | Checks before saving that each event is read back unchanged; if not, the commit throws and nothing is saved. |
| `SerializerOptions` | `JsonSerializerDefaults.General` | How events are serialized. |

```csharp
.WithSqlServerOutbox<OrdersModule, OrdersDbContext>(new SqlServerOutboxOptions
{
    Retention = TimeSpan.FromDays(7),
    MaxAttempts = 10,
});
```

## Events must survive a JSON round trip

Events are stored as JSON and read back when relayed. An event type that serializes but does not come back the same would only be noticed after its transaction committed: dead-lettered if it cannot be read back, or delivered with missing values. So, by default (`VerifyRoundTrip`), each event is serialized, read back and serialized again before `SaveChanges`. If the two JSONs differ, or reading back fails, the commit throws an `InvalidOperationException` and nothing is saved.

The error names the event type and the JSON paths that change (e.g. `$.Items[0].Price`), never their values, so personal data does not end up in logs. Usual causes:

- a property without a public setter (or `init`) and no matching constructor parameter;
- a property declared as an abstract type or an interface;
- a property declared as a base type but holding a derived one (only the base type's properties are written).

Positional records and classes with public `init` properties round-trip without any change. The check costs two extra JSON operations per event; turn it off only if profiling shows it matters.

## Limits

- Delivery is at least once: when one destination fails, every destination receives the message again on retry. Handlers must tolerate duplicates; `OutboxMessage.MessageId` identifies a message across attempts.
- A row whose type cannot be loaded or whose payload cannot be deserialized is marked processed without delivery, with the reason in its `LastError` column and in the logs. It is deleted with the other processed rows after `Retention`.
- Only events committed through a `UnitOfWork` are transactional. `IOutboxWriter.PublishMessageAsync` stores the event durably, but in a transaction of its own.
