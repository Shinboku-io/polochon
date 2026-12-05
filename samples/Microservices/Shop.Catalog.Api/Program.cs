using Polochon;
using Polochon.Messaging;
using Shop.Catalog;
using Shop.Endpoints;
using Shop.Hosting;

var builder = WebApplication.CreateBuilder(args);
var shop = builder.Configuration.GetRequiredSection("Shop").Get<ShopInfrastructure>()!;
await ShopQueues.EnsureCreatedAsync(shop); // samples only: see ShopQueues

// Knows every module (the shared declarations), runs the catalog, and leaves the outboxes to
// the event bus host. The orders module is a facade here.
builder.Services.AddPolochon(p => p
    .AddShopModules(shop)
    .WithoutEventBus()
    .HostCatalog(h => h.WithAutoInboxProcessing()));

var app = builder.Build();
app.MapCatalogEndpoints();
await app.RunAsync();
