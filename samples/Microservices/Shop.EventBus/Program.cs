using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Polochon;
using Shop.Hosting;

var builder = Host.CreateApplicationBuilder(args);
var shop = builder.Configuration.GetRequiredSection("Shop").Get<ShopInfrastructure>()!;
await ShopQueues.EnsureCreatedAsync(shop); // samples only: see ShopQueues

// Runs no module: every one is a facade. Its event bus reads every module's SQL Server outbox and
// delivers each event to the inbox of every module handling it.
builder.Services.AddPolochon(p => p.AddShopModules(shop));

using var host = builder.Build();
await host.RunAsync();
