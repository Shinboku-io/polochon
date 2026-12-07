# Monolith

The catalog and the orders module in one ASP.NET Core process. Nothing to install.

```sh
dotnet run --project samples/Monolith/Shop.Monolith
```

It listens on `http://localhost:5100`:

```sh
curl -X POST localhost:5100/catalog/items -H 'Content-Type: application/json' -d '{"name":"Stapler"}'
curl localhost:5100/orders/items        # the item, a moment later
curl -X POST localhost:5100/orders -H 'Content-Type: application/json' -d '{"itemId":"<itemId>","quantity":2}'
```

## How it is wired

```csharp
builder.Services.AddPolochon(p => p
    .HostCatalog()
    .HostOrders());
```

- **Local modules.** Both modules are hosted without being declared: no other process knows them, so they keep their defaults, an in-memory database, outbox and inbox. A local module needs a self-contained host, one that runs the event bus and knows no facade, which this one is.
- **The event bus runs here.** It relays the catalog's outbox to the orders inbox every second. The `OrderPlaced` events of the orders module have no destination here: no module of this process handles them.
- **Inboxes read on delivery.** Each Host's message pump, on by default, reads its inbox when the event bus delivers to it: an in-memory inbox is not polled.

At startup, the host logs one line per module:

```text
Module catalog: Host (inbox pump on); outbox memory, relayed here; inbox memory
Module orders: Host (inbox pump on); outbox memory, relayed here; inbox memory
```

## Why there is no notifications module here

The notifications module sends its confirmations from a Worker: it has worker message handlers, and a worker message waits in the module's worker inbox for a Worker process. A local module has no worker inbox (the worker inbox pair is always durable, and only a declaration gives one), so Polochon refuses to start a local module with worker message handlers. Running it means declaring it with its durable queues and running a Worker for it, as the [Microservices](../Microservices/README.md) deployment and its [Worker](../Worker/README.md) job do.

In memory, a restart loses what the queues held. To keep the monolith's events across restarts, declare the modules with durable queues, as in [Microservices](../Microservices/README.md), and host them all in this one process.
