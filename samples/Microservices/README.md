# Microservices

Two web hosts running the modules as Hosts, an event bus host, and a [Worker job](../Worker/README.md):

| Process | Runs | Knows as facades | Event bus |
|---|---|---|---|
| `Shop.Catalog.Api` (`:5101`) | Catalog, as a Host (inbox pump on) | Orders, Notifications | No |
| `Shop.Orders.Api` (`:5102`) | Orders and Notifications, as Hosts (inbox pumps on) | Catalog | No |
| `Shop.EventBus` | Nothing | Catalog, Orders, Notifications | Yes |
| [`Shop.Notifications.Worker`](../Worker/README.md) (job) | Notifications, as a Worker (worker inbox drained once) | Catalog, Orders | No |

Each module keeps its data and its outbox in a SQL Server database of its own. The catalog and the orders module receive events through Azure Storage Queues; the notifications module keeps both its queue pairs in its SQL Server database, and its worker inbox pair in Azure Storage Queues.

Why the notifications Host runs in `Shop.Orders.Api`: it has no endpoint, and its Host holds no secret, since it only maps `OrderPlaced` to a worker message. Any process can host it; one that already runs a module avoids a process of its own. Its Worker, the only process registering the confirmation sender, runs apart.

## Run it

```sh
docker compose -f samples/Microservices/docker-compose.yml up -d    # SQL Server and Azurite

dotnet run --project samples/Microservices/Shop.EventBus
dotnet run --project samples/Microservices/Shop.Catalog.Api
dotnet run --project samples/Microservices/Shop.Orders.Api
```

Each in its own terminal. Then:

```sh
curl -X POST localhost:5101/catalog/items -H 'Content-Type: application/json' -d '{"name":"Stapler"}'
# within ~10 s the event bus relays ItemRegistered to the orders inbox, which Shop.Orders.Api reads
curl localhost:5102/orders/items
curl -X POST localhost:5102/orders -H 'Content-Type: application/json' -d '{"itemId":"<itemId>","quantity":2}'
# within ~20 s: OrderPlaced reaches the notifications inbox, its Host maps it to a worker message,
# and the event bus relays that to the notifications-worker queue
dotnet run --project samples/Worker/Shop.Notifications.Worker      # logs the confirmation, exits 0
```

The connection strings are in each project's `appsettings.json` (`Shop` section). Override them with environment variables, e.g. `Shop__CatalogDatabase`, `Shop__OrdersDatabase`, `Shop__NotificationsDatabase` and `Shop__QueueEndpoint`.

At startup, each process logs one line per module: how it runs it, where its queues are and who relays its outbox. With `Shop__*` variables pointing to a SQL Server named `sqlserver` and an Azurite named `azurite`, `Shop.Orders.Api` logs:

```text
Module catalog: facade; outbox SQL Server sqlserver/PolochonSampleCatalog/catalog.OutboxMessages (errors sqlserver/PolochonSampleCatalog/catalog.OutboxErrors), relayed by another process; inbox Azure Storage Queue azurite:10001/devstoreaccount1/catalog-inbox (poison azurite:10001/devstoreaccount1/catalog-poison)
Module orders: Host (inbox pump on); outbox SQL Server sqlserver/PolochonSampleOrders/orders.OutboxMessages (errors sqlserver/PolochonSampleOrders/orders.OutboxErrors), relayed by another process; inbox Azure Storage Queue azurite:10001/devstoreaccount1/orders-inbox (poison azurite:10001/devstoreaccount1/orders-poison)
Module notifications: Host (inbox pump on); outbox SQL Server sqlserver/PolochonSampleNotifications/notifications.OutboxMessages (errors sqlserver/PolochonSampleNotifications/notifications.OutboxErrors), relayed by another process; inbox SQL Server sqlserver/PolochonSampleNotifications/notifications.InboxMessages (poison sqlserver/PolochonSampleNotifications/notifications.PoisonMessages); worker inbox Azure Storage Queue azurite:10001/devstoreaccount1/notifications-worker (poison azurite:10001/devstoreaccount1/notifications-worker-poison)
```

`Shop.EventBus` logs every module as a `facade` whose outbox is `relayed here`.

## How it is wired

Every host calls the same declarations ([`ShopModules.AddShopModules`](../Shop/Shop.Hosting/ShopModules.cs)), so every host knows every module, then runs what it runs:

```csharp
builder.Services.AddPolochon(p => p
    .AddShopModules(shop)          // Declare<Catalog>, Declare<Orders>, Declare<Notifications>
    .WithoutEventBus()             // Shop.EventBus relays the outboxes
    .HostOrders()                  // Host<OrdersModule>: its message pump reads the orders inbox
    .HostNotifications());         // Host<NotificationsModule>: maps OrderPlaced to a worker message
```

A module's declaration holds its infrastructure, the same in every process:

```csharp
// One PersistentInboxOptions for every module: the queue names it leaves unset follow the module's name.
var queues = new PersistentInboxOptions { QueueEndpoint = shop.QueueEndpoint };

polochon.Declare<CatalogModule>(m => m
    .WithAzureQueueInbox(queues)                        // catalog-inbox, catalog-poison
    .WithSqlServer<CatalogDbContext>(connectionString)
    .WithSqlServerOutbox<CatalogDbContext>());

polochon.Declare<NotificationsModule>(m => m
    .WithSqlServer<NotificationsDbContext>(connectionString)
    .WithSqlServerQueues<NotificationsDbContext>()      // outbox and inbox pairs, schema notifications
    .WithWorker(w => w.WithAzureQueueInbox(queues)));   // notifications-worker, notifications-worker-poison
```

- **Facades.** A module declared but not run is a facade: the host's event bus delivers the events it handles to its inbox, and its worker messages to its worker inbox, and refuses its commands and queries. `Shop.EventBus` runs no module at all: it only relays every module's outbox.
- **Without the event bus.** The APIs and the Worker job leave relaying to `Shop.EventBus`. Polochon checks at startup that a module run there has a durable outbox, since the event bus host must be able to read it.
- **Queue names.** Left unset, Azure Storage queue names are the module's name in kebab-case with `-inbox`, `-poison`, `-worker` and `-worker-poison`. Polochon never creates queues: the samples create them on first run ([`ShopQueues`](../Shop/Shop.Hosting/ShopQueues.cs)).
- **SQL schemas.** The catalog and orders contexts call `HasDefaultSchema`; the notifications context does not, so its default schema is the module's name in snake_case, `notifications`, for its own tables and Polochon's alike. An application's design-time factory would call `UsePolochonModule("notifications")`, so its migrations use that schema too.
- **Worker messages, two hops.** The notifications Host handles `OrderPlaced` from its SQL Server inbox with an `IntegrationEventToWorkerMessageHandler`, which writes `SendOrderConfirmation` to the module's outbox. `Shop.EventBus` relays it to the module's own worker inbox, never to another module. The Worker runs it through the module's pipeline (its validator, then its one handler) and sends the confirmation.
- **Relay delay.** A SQL Server outbox written by another process is read every `SqlServerOutboxOptions.IdlePollInterval` (10 s by default), which bounds how long a message waits for the event bus host at each hop.
- **Deploy order.** Deploy the event bus host first when a module is added: an event bus does not deliver to a module it does not know, so until it knows the new one, the events it relays do not go to it.
