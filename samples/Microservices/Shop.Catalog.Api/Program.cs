using Polochon;
using Shop.Catalog;
using Shop.Endpoints;
using Shop.Hosting;

var builder = WebApplication.CreateBuilder(args);
var shop = builder.Configuration.GetRequiredSection("Shop").Get<ShopInfrastructure>()!;
await ShopQueues.EnsureCreatedAsync(shop); // samples only: see ShopQueues

// Knows every module (the shared declarations), runs the catalog as a Host - its message pump reads
// its inbox - and leaves the outboxes to the event bus host. The orders and notifications modules are
// facades here.
builder.Services.AddPolochon(p => p
    .AddShopModules(shop)
    .WithoutEventBus()
    .HostCatalog());

var app = builder.Build();
app.MapCatalogEndpoints();
await app.RunAsync();
