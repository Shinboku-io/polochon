# Polochon.Messaging.AzureQueue

Gives a Polochon module a durable inbox and error queue in [Azure Storage Queues](https://learn.microsoft.com/azure/storage/queues/storage-queues-introduction), in place of the default in-memory ones. The integration events other modules publish to it survive restarts, and can be delivered by one process and handled by another.

## Install

```sh
dotnet add package Polochon.Messaging.AzureQueue
```

## Quick start

```csharp
builder.Services.AddModule<SalesModule>()
    .WithAzureQueueInbox(new PersistentInboxOptions
    {
        QueueEndpoint = "https://myaccount.queue.core.windows.net", // or "UseDevelopmentStorage=true" for Azurite
        InboxQueueName = "sales-inbox",
        PoisonQueueName = "sales-errors",
    })
    .WithAutoInboxProcessing();
```

`WithAzureQueueInbox` replaces the module's inbox and error queue. `WithAutoInboxProcessing()` (from `Polochon`) reads the inbox in this process; leave it out where another process handles the module's events.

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
| Invalid | An unreadable envelope, a type that is not an integration event, or a handler rejecting it as poison: the message is written to the error queue, then deleted. If the error queue fails, it stays. |

## Options

| Option | Default | Meaning |
|---|---|---|
| `QueueEndpoint` | required | The queue service endpoint, or `UseDevelopmentStorage=true`. |
| `InboxQueueName` | required | The module's inbox queue. |
| `PoisonQueueName` | `error-queue` | The module's error queue. |
| `VisibilityTimeout` | 1 minute | How long a received message stays invisible to other readers. 1 second to 7 days. |
| `RetryDelay` | 30 minutes | How long a message whose handling failed stays hidden. 1 second to 7 days. |
| `DequeueCountWarningThreshold` | 5 | The dequeue count above which receiving a message logs a warning. Never removes it. |
| `IncludePayloadInValidationErrors` | `false` | Whether a failed validation carries the event's JSON. For debugging only: it may hold personal data. |

## Monitoring

`IInboxMonitor` and `IPoisonQueueMonitor` are limited by what Azure Storage Queues offer (`QueueMonitorCapabilities.None`): an approximate count, the first 32 visible messages with no paging, and abandoning, deleting or requeueing a message only while it is visible. Requeueing rebuilds the failed integration event and writes it to the module's inbox again.

## Relaying from other processes

A process that runs the event bus but does not host the module registers it as an inbox facade with the same options, so the events it relays reach the module's queue:

```csharp
builder.Services.AddInboxFacade<SalesModule>()
    .WithAzureQueueInbox(salesInboxOptions);
```

To keep invalid messages in SQL Server instead, register `WithSqlServerPoisonQueue` (from `Polochon.Messaging.SqlServer`) after `WithAzureQueueInbox`.

See the [repository's README](https://github.com/Shinboku-io/polochon#readme) for the whole message lifecycle.
