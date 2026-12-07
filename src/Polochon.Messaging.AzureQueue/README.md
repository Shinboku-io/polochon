# Polochon.Messaging.AzureQueue

Gives a Polochon module a durable inbox and poison queue in [Azure Storage Queues](https://learn.microsoft.com/azure/storage/queues/storage-queues-introduction), in place of the default in-memory ones, and a durable worker inbox pair. The integration events other modules publish to it survive restarts, and can be delivered by one process and handled by another.

## Install

```sh
dotnet add package Polochon.Messaging.AzureQueue
```

## Quick start

```csharp
builder.Services.AddPolochon(p => p
    .Declare<SalesModule>(m => m.WithAzureQueueInbox(new PersistentInboxOptions
    {
        QueueEndpoint = "https://myaccount.queue.core.windows.net", // or "UseDevelopmentStorage=true" for Azurite
    }))                                                             // queues sales-inbox and sales-poison
    .Host<SalesModule>());
```

`WithAzureQueueInbox` replaces the module's inbox and poison queue in every process that knows the module. A Host reads the inbox with its message pump, on by default; turn it off with `WithoutInboxProcessing()` (from `Polochon`) where another process handles the module's events. Polochon never creates the queues: they must exist.

A worker inbox pair takes the same options: `m.WithWorker(w => w.WithAzureQueueInbox(options))`. A Worker (`p.Worker<SalesModule>()`) processes it.

## Queue names

A name left `null` is the module's name in kebab-case (`OrderHistory` → `order-history`) followed by:

| Pair | Queue | Poison queue |
|---|---|---|
| Inbox (`m.WithAzureQueueInbox`) | `{module}-inbox` | `{module}-poison` |
| Worker inbox (`w.WithAzureQueueInbox`) | `{module}-worker` | `{module}-worker-poison` |

So one options instance holding only `QueueEndpoint` serves every module and both pairs: each module gets a copy with its own names, and the instance itself is never changed. A name set explicitly wins (give the worker pair an instance of its own then). Names are checked against Azure's rules (3 to 63 lowercase letters, digits and single dashes) when the module starts; set them explicitly when the module's name does not fit. The host refuses to start when two queues, of one module or of two, have the same name in the same account.

A local module (hosted, not declared) can take the same inbox with `p.Host<SalesModule>(h => h.WithAzureQueueInbox(options))`. See the repository's README, "Declaring and running modules", for the full rules.

## Authentication

Queues are reached with a `DefaultAzureCredential` that follows the `AZURE_TOKEN_CREDENTIALS` environment variable, e.g. `prod` for a managed identity once hosted in Azure, or `dev` for the developer's signed-in identity. A user-assigned managed identity or a service principal is selected with `AZURE_CLIENT_ID`. A storage emulator connection string (`UseDevelopmentStorage=true`, or one naming `devstoreaccount1`) is used as is, without a credential.

## How messages are settled

| Case | What happens |
|---|---|
| Handled | The message is deleted. |
| Handling fails | The message stays, hidden for `RetryDelay`, then is received again. A valid message is never dead-lettered for failing. |
| Long handling | The message stays invisible for `VisibilityTimeout`, renewed every half of it, so no other reader receives it meanwhile. |
| Process stops | The message becomes visible again once its visibility timeout expires. |
| Unknown type | The message stays in the queue, with a warning, until a process that knows its type receives it (e.g. during a rolling deployment). |
| Invalid | An unreadable envelope, a type that is not a queued message, a message of the wrong kind (an inbox handles integration events, a worker inbox worker messages), or a handler rejecting it as poison: the message is written to the poison queue, then deleted. If the poison queue fails, it stays. |

## Options

| Option | Default | Meaning |
|---|---|---|
| `QueueEndpoint` | required | The queue service endpoint, or `UseDevelopmentStorage=true`. |
| `InboxQueueName` | `{module}-inbox`, or `{module}-worker` for a worker inbox | The module's inbox queue. |
| `PoisonQueueName` | `{module}-poison`, or `{module}-worker-poison` for a worker inbox | The inbox's poison queue. Until 0.10, it defaulted to `error-queue`. |
| `VisibilityTimeout` | 1 minute | How long a received message stays invisible to other readers. 1 second to 7 days. |
| `RetryDelay` | 30 minutes | How long a message whose handling failed stays hidden. 1 second to 7 days. |
| `DequeueCountWarningThreshold` | 5 | The dequeue count above which receiving a message logs a warning. Never removes it. |
| `IncludePayloadInValidationErrors` | `false` | Whether a failed validation carries the event's JSON. For debugging only: it may hold personal data. |

## Monitoring

`IInboxMonitor` and `IPoisonQueueMonitor` are limited by what Azure Storage Queues offer (`QueueMonitorCapabilities.None`): an approximate count, the first 32 visible messages with no paging, and abandoning, deleting or requeueing a message only while it is visible. Requeueing rebuilds the failed message and writes it back to the queue it came from: the module's inbox, or its worker inbox for the worker poison queue.

## Relaying from other processes

A process that runs the event bus but does not host the module declares it with the same options, without hosting it: the module is a facade there, so the events it relays reach the module's queue, while its commands and queries are refused:

```csharp
builder.Services.AddPolochon(p => p
    .Declare<SalesModule>(m => m.WithAzureQueueInbox(salesInboxOptions)));
```

The inbox and its poison queue are a pair: both are Azure Storage Queues. (Before 0.9.1, `WithSqlServerPoisonQueue` could replace the poison queue; to drain the rows it wrote, see the `Polochon.Messaging.SqlServer` README.)

See the [repository's README](https://github.com/Shinboku-io/polochon#readme) for the whole message lifecycle.
