using Polochon;
using Shop.Endpoints;
using Shop.Hosting;
using Shop.Notifications;
using Shop.Orders;

var builder = WebApplication.CreateBuilder(args);
var shop = builder.Configuration.GetRequiredSection("Shop").Get<ShopInfrastructure>()!;
await ShopQueues.EnsureCreatedAsync(shop); // samples only: see ShopQueues

// Knows every module (the shared declarations) and runs two as Hosts, each with its message pump
// reading its inbox: the orders module, for its endpoints, and the notifications module, which maps
// each OrderPlaced event to a worker message. The notifications Worker (samples/Worker) sends the
// confirmations: this process never holds their sender. The event bus host relays the outboxes; the
// catalog is a facade here.
builder.Services.AddPolochon(p => p
    .AddShopModules(shop)
    .WithoutEventBus()
    .HostOrders()
    .HostNotifications());

var app = builder.Build();
app.MapOrdersEndpoints();
await app.RunAsync();
