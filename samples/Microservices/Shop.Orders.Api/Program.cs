using Polochon;
using Polochon.Messaging;
using Shop.Endpoints;
using Shop.Hosting;
using Shop.Orders;

var builder = WebApplication.CreateBuilder(args);
var shop = builder.Configuration.GetRequiredSection("Shop").Get<ShopInfrastructure>()!;
await ShopQueues.EnsureCreatedAsync(shop); // samples only: see ShopQueues

// Runs the orders module for its commands and queries, with its message pump off: the drain job
// (samples/ConsoleDrain) processes its inbox when it has messages, and this host logs so at
// startup. The catalog is a facade here.
builder.Services.AddPolochon(p => p
    .AddShopModules(shop)
    .WithoutEventBus()
    .HostOrders(h => h.WithoutInboxProcessing()));

var app = builder.Build();
app.MapOrdersEndpoints();
await app.RunAsync();
