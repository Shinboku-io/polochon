# Samples

One small shop, deployed three ways. The modules are the same in every sample; only the hosts change.

| Sample | What it shows | Needs |
|---|---|---|
| [Monolith](Monolith/README.md) | The catalog and the orders module in one process: local modules, in-memory queues, inboxes read as soon as the event bus delivers. | Nothing |
| [Microservices](Microservices/README.md) | Web hosts running modules as Hosts, each built from the same shared declarations, and an event bus host where every module is a facade. Durable outboxes (SQL Server) and inboxes (Azure Storage Queues, and SQL Server for the notifications module). | Docker |
| [Worker](Worker/README.md) | A job running the notifications module as a Worker: it drains the module's worker inbox once, sending the order confirmations no web host can send, and exits with a status code. Part of the Microservices deployment. | Docker |

## The shop

Three modules, in [Shop](Shop):

- **Catalog** registers items. Registering one publishes an `ItemRegistered` integration event.
- **Orders** keeps its own copy of the catalog's items, from those events, and takes orders for them. It never asks the catalog: an item becomes orderable once its event has been handled from the orders inbox. Placing an order publishes an `OrderPlaced` integration event.
- **Notifications** confirms each order, in two hops. Its Host handles `OrderPlaced` from its inbox and maps it to `SendOrderConfirmation`, a worker message internal to the module; the event bus relays that to the module's worker inbox, where its Worker sends the confirmation. The sender, standing for a client holding a secret, is registered only in Worker mode (`ConfigureWorkerServices`), so no Host ever holds it.

| Project | Contents |
|---|---|
| `Shop.Contracts` | What the modules expose: commands, queries and the `ItemRegistered` and `OrderPlaced` events. |
| `Shop.Catalog`, `Shop.Orders`, `Shop.Notifications` | The modules. Their types stay internal; hosts use `DeclareCatalog`/`HostCatalog`, `DeclareOrders`/`HostOrders` and `DeclareNotifications`/`HostNotifications`/`NotificationsWorker`. |
| `Shop.Hosting` | `AddShopModules(...)`: the declarations every distributed host shares, and `ShopQueues`, which creates the Azure Storage queues. |
| `Shop.Endpoints` | The HTTP endpoints, mapped by the monolith and by each API. |

## Endpoints

| Request | Module |
|---|---|
| `POST /catalog/items` `{ "name": "Stapler" }` | Catalog: registers an item |
| `GET /catalog/items` | Catalog: lists the items |
| `GET /orders/items` | Orders: lists the items it can take orders for |
| `POST /orders` `{ "itemId": "...", "quantity": 2 }` | Orders: places an order, `422 UNKNOWN_ITEM` until the item is known |

The notifications module has no endpoint: it only reacts to `OrderPlaced`.

The samples create their databases and schemas (`EnsureCreated`) and their Azure Storage queues on first run. Polochon never creates queues: an application applies migrations and provisions its queues with its infrastructure instead.
