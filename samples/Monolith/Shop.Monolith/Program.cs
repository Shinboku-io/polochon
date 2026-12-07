using Polochon;
using Shop.Catalog;
using Shop.Endpoints;
using Shop.Orders;

var builder = WebApplication.CreateBuilder(args);

// One process runs the catalog and the orders module, so they are local: hosted without being
// declared, with in-memory queues and databases, and the event bus relaying their outboxes here. Each
// Host's message pump reads its inbox as soon as the event bus delivers to it. The notifications
// module is not here: it has worker message handlers, which need a declared worker inbox and a Worker.
builder.Services.AddPolochon(p => p
    .HostCatalog()
    .HostOrders());

var app = builder.Build();
app.MapCatalogEndpoints();
app.MapOrdersEndpoints();
await app.RunAsync();
