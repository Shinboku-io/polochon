# ConsoleDrain

A job that processes the orders inbox once, then exits: the orders inbox of the [Microservices](../Microservices/README.md) deployment is processed here, not in `Shop.Orders.Api`. Run something like it when the inbox has messages, e.g. an Azure Container Apps job that KEDA scales on the queue's length.

```sh
docker compose -f samples/Microservices/docker-compose.yml up -d
dotnet run --project samples/ConsoleDrain/Shop.Orders.Drain
echo $?
```

The whole program:

```csharp
builder.Services.AddPolochon(p => p
    .AddShopModules(shop)
    .WithoutEventBus()
    .HostOrders(h => h.WithoutInboxProcessing())); // no message pump: processed on request

using var host = builder.Build();
return await host.RunInboxDrainAsync();
```

`RunInboxDrainAsync` starts the host, drains the inbox of every Host whose message pump is off, relays what their handlers published when the host runs the event bus, stops the host, and returns the exit code:

| Code | Meaning |
|---|---|
| `0` | Every message was handled. |
| `1` | A message failed: it stays in the inbox for a later run (or went to the poison queue, if invalid), or a queue could not be used. |
| `2` | The job could not run, e.g. a module failed its startup checks, or no module is hosted with its pump off. |

This job runs without the event bus: the events the orders handlers publish stay in the orders outbox (SQL Server) until `Shop.EventBus` relays them. To drain one module from a host that does other things, call `DrainInboxAsync<TModule>()` or `DrainInboxesAsync()` on its services instead.
