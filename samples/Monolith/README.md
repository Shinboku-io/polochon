# Monolith

Every module in one ASP.NET Core process. Nothing to install.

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
var inProcess = new InboxProcessingOptions { Mode = InboxProcessingMode.InProcess };
builder.Services.AddPolochon(p => p
    .HostCatalog(h => h.WithAutoInboxProcessing(inProcess))
    .HostOrders(h => h.WithAutoInboxProcessing(inProcess)));
```

- **Local modules.** Both modules are hosted without being declared: no other process knows them, so they keep their defaults, an in-memory database, outbox and inbox. A local module needs a self-contained host, one that runs the event bus and knows no facade, which this one is.
- **The event bus runs here.** It relays the catalog's outbox to the orders inbox every second.
- **Inboxes read on delivery.** `InboxProcessingMode.InProcess` reads an inbox when the event bus delivers to it, instead of polling it.

In memory, a restart loses what the queues held. To keep the monolith's events across restarts, declare the modules with durable queues, as in [Microservices](../Microservices/README.md), and host them all in this one process.
