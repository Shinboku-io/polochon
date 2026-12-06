using Polochon;
using Shop.Catalog;
using Shop.Endpoints;
using Shop.Orders;

var builder = WebApplication.CreateBuilder(args);

// One process runs every module, so the modules are local: hosted without being declared, with
// in-memory queues and databases, and the event bus relaying their outboxes here. Each Host's
// message pump reads its inbox as soon as the event bus delivers to it.
builder.Services.AddPolochon(p => p
    .HostCatalog()
    .HostOrders());

var app = builder.Build();
app.MapCatalogEndpoints();
app.MapOrdersEndpoints();
await app.RunAsync();
