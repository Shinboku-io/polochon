# Worker

A job that runs the notifications module as a **Worker**: it drains the module's worker inbox once, sending the order confirmations, then exits with a status code. It is part of the [Microservices](../Microservices/README.md) deployment, where `Shop.Orders.Api` runs the same module as a Host. Run something like it when the worker inbox has messages, e.g. an Azure Container Apps job that KEDA scales on the `notifications-worker` queue's length.

```sh
docker compose -f samples/Microservices/docker-compose.yml up -d
dotnet run --project samples/Worker/Shop.Notifications.Worker
echo $?
```

The whole program:

```csharp
builder.Services.AddPolochon(p => p
    .AddShopModules(shop)
    .WithoutEventBus()
    .NotificationsWorker());        // p.Worker<NotificationsModule>()

using var host = builder.Build();
return await host.RunWorkerAsync();
```

`RunWorkerAsync` starts the host, drains the worker inbox of every module run as a Worker, relays what their handlers published when the host runs the event bus, stops the host, and returns the exit code:

| Code | Meaning |
|---|---|
| `0` | Every message was handled, or there was none. |
| `1` | A message failed: it stays in the worker inbox for a later run, or went to the worker poison queue if invalid; or a queue could not be used. |
| `2` | The job could not run, e.g. a module failed its startup checks, or no module runs as a Worker. |

At startup, it logs how it runs each module (here against a SQL Server named `sqlserver` and an Azurite named `azurite`), then the confirmations it sends:

```text
Module notifications: Worker (worker inbox drained on request); outbox SQL Server sqlserver/PolochonSampleNotifications/notifications.OutboxMessages (errors sqlserver/PolochonSampleNotifications/notifications.OutboxErrors), relayed by another process; inbox SQL Server sqlserver/PolochonSampleNotifications/notifications.InboxMessages (poison sqlserver/PolochonSampleNotifications/notifications.PoisonMessages); worker inbox Azure Storage Queue azurite:10001/devstoreaccount1/notifications-worker (poison azurite:10001/devstoreaccount1/notifications-worker-poison)
Order confirmation sent for order 73e300d5-3bc5-4ffe-ac4e-da0edc964656: 2 x Stapler
```

## What only a Worker has

- **The worker message handler and its validator.** `SendOrderConfirmationHandler` (an `IWorkerMessageHandler<SendOrderConfirmation>`) and `SendOrderConfirmationValidator` are found by the module's assembly scan, but registered in Worker mode only. Each message runs through the module's pipeline, like a command: telemetry, logging, the validator, then the handler, as the system identity.
- **The sender.** The module registers `IOrderConfirmationSender` in `ConfigureWorkerServices`, which only a Worker runs. Here it only logs; in an application it would be a client holding a secret. A Host of the module never builds the handler, so it never needs the sender, nor its secret.

The outcome settles each message: a success removes it; a validator's rejection moves it to the worker poison queue (`notifications-worker-poison`), since it can never succeed; any other failure leaves it in the worker inbox for the next run. The handler is idempotent on the order, since delivery is at least once.

This job runs the notifications module only: its inbox (`OrderPlaced` events) is processed by its Host in `Shop.Orders.Api`, never here. It runs without the event bus: what its handlers publish stays in the notifications outbox (SQL Server) until `Shop.EventBus` relays it. To process the worker inbox until the process stops instead, e.g. in a long-running container, use `p.Worker<TModule>(w => w.WithContinuousProcessing())` and `host.RunAsync()`.
