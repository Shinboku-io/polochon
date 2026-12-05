using Polochon;
using Shop.Endpoints;
using Shop.Hosting;
using Shop.Orders;

var builder = WebApplication.CreateBuilder(args);
var shop = builder.Configuration.GetRequiredSection("Shop").Get<ShopInfrastructure>()!;
await ShopQueues.EnsureCreatedAsync(shop); // samples only: see ShopQueues

// Runs the orders module for its commands and queries. Its inbox is not processed here: the
// drain job (samples/ConsoleDrain) processes it when it has messages, and this host logs so at
// startup. The catalog is a facade here.
builder.Services.AddPolochon(p => p
    .AddShopModules(shop)
    .WithoutEventBus()
    .HostOrders());

var app = builder.Build();
app.MapOrdersEndpoints();
await app.RunAsync();
