using Polochon;
using Polochon.Messaging;
using Shop.Catalog;
using Shop.Endpoints;
using Shop.Orders;

var builder = WebApplication.CreateBuilder(args);

// One process runs every module, so the modules are local: hosted without being declared, with
// in-memory queues and databases, and the event bus relaying their outboxes here. Each inbox is
// read as soon as the event bus delivers to it.
var inProcess = new InboxProcessingOptions { Mode = InboxProcessingMode.InProcess };
builder.Services.AddPolochon(p => p
    .HostCatalog(h => h.WithAutoInboxProcessing(inProcess))
    .HostOrders(h => h.WithAutoInboxProcessing(inProcess)));

var app = builder.Build();
app.MapCatalogEndpoints();
app.MapOrdersEndpoints();
await app.RunAsync();
