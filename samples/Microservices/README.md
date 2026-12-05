# Microservices

One process per module, and one for the event bus:

| Process | Runs | Knows as facades | Event bus |
|---|---|---|---|
| `Shop.Catalog.Api` (`:5101`) | Catalog, its inbox processed automatically | Orders | No |
| `Shop.Orders.Api` (`:5102`) | Orders, its inbox processed on request by [the drain job](../ConsoleDrain/README.md) | Catalog | No |
| `Shop.EventBus` | Nothing | Catalog, Orders | Yes |

Each module keeps its data and its outbox in a SQL Server database of its own, and receives events through an Azure Storage Queue.

## Run it

```sh
docker compose -f samples/Microservices/docker-compose.yml up -d    # SQL Server and Azurite

dotnet run --project samples/Microservices/Shop.Catalog.Api
dotnet run --project samples/Microservices/Shop.Orders.Api
dotnet run --project samples/Microservices/Shop.EventBus
```

Each in its own terminal. Then:

```sh
curl -X POST localhost:5101/catalog/items -H 'Content-Type: application/json' -d '{"name":"Stapler"}'
# within ~10 s the event bus relays ItemRegistered to the orders inbox
dotnet run --project samples/ConsoleDrain/Shop.Orders.Drain     # handles it, exits 0
curl localhost:5102/orders/items
curl -X POST localhost:5102/orders -H 'Content-Type: application/json' -d '{"itemId":"<itemId>","quantity":2}'
```

The connection strings are in each project's `appsettings.json` (`Shop` section). Override them with environment variables, e.g. `Shop__CatalogDatabase`.

## How it is wired

Every host calls the same declarations ([`ShopModules.AddShopModules`](../Shop/Shop.Hosting/ShopModules.cs)), so every host knows every module, then hosts what it runs:

```csharp
builder.Services.AddPolochon(p => p
    .AddShopModules(shop)                      // Declare<Catalog>, Declare<Orders>
    .WithoutEventBus()                         // Shop.EventBus relays the outboxes
    .HostCatalog(h => h.WithAutoInboxProcessing()));
```

A module's declaration holds its durable infrastructure, the same in every process:

```csharp
polochon.Declare<CatalogModule>(m => m
    .WithAzureQueueInbox(inbox)
    .WithSqlServer<CatalogDbContext>(connectionString)
    .WithSqlServerOutbox<CatalogDbContext>()
    .WithSqlServerPoisonQueue<CatalogDbContext>());
```

- **Facades.** A module declared but not hosted is a facade: the host's event bus delivers the events it handles to its inbox, and refuses its commands and queries. `Shop.EventBus` hosts no module at all: it only relays every module's outbox to every facade's inbox.
- **Without the event bus.** The two APIs leave relaying to `Shop.EventBus`. Polochon checks at startup that a module hosted there has a durable outbox, since the event bus host must be able to read it.
- **Relay delay.** A SQL Server outbox written by another process is read every `SqlServerOutboxOptions.IdlePollInterval` (10 s by default), which bounds how long an event waits for the event bus host.
- **Deploy order.** Deploy the event bus host first when a module is added: an event bus does not deliver to a module it does not know, so until it knows the new one, the events it relays do not go to it.
