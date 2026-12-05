# Samples

One small shop, deployed three ways. The modules are the same in every sample; only the hosts change.

| Sample | What it shows | Needs |
|---|---|---|
| [Monolith](Monolith/README.md) | Every module in one process: local modules, in-memory queues, inboxes read as soon as the event bus delivers. | Nothing |
| [Microservices](Microservices/README.md) | One process per module, each built from the same shared declarations, and an event bus host where every module is a facade. Durable outboxes (SQL Server) and inboxes (Azure Storage Queues). | Docker |
| [ConsoleDrain](ConsoleDrain/README.md) | A job that drains a module's inbox once and exits with a status code, for a host started when the inbox has messages. Part of the Microservices deployment. | Docker |

## The shop

Two modules, in [Shop](Shop):

- **Catalog** registers items. Registering one publishes an `ItemRegistered` integration event.
- **Orders** keeps its own copy of the catalog's items, from those events, and takes orders for them. It never asks the catalog: an item becomes orderable once its event has been handled from the orders inbox.

| Project | Contents |
|---|---|
| `Shop.Contracts` | What the modules expose: commands, queries and the `ItemRegistered` event. |
| `Shop.Catalog`, `Shop.Orders` | The modules. Their types stay internal; hosts use `DeclareCatalog`/`HostCatalog` and `DeclareOrders`/`HostOrders`. |
| `Shop.Hosting` | `AddShopModules(...)`: the declarations every distributed host shares. |
| `Shop.Endpoints` | The HTTP endpoints, mapped by the monolith and by each API. |

## Endpoints

| Request | Module |
|---|---|
| `POST /catalog/items` `{ "name": "Stapler" }` | Catalog: registers an item |
| `GET /catalog/items` | Catalog: lists the items |
| `GET /orders/items` | Orders: lists the items it can take orders for |
| `POST /orders` `{ "itemId": "...", "quantity": 2 }` | Orders: places an order, `422 UNKNOWN_ITEM` until the item is known |

The samples create their databases (`EnsureCreated`) and queues on first run. An application applies migrations and provisions its queues with its infrastructure instead.
