using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Polochon;
using Polochon.Messaging;
using Shop.Hosting;
using Shop.Notifications;

var builder = Host.CreateApplicationBuilder(args);
var shop = builder.Configuration.GetRequiredSection("Shop").Get<ShopInfrastructure>()!;
await ShopQueues.EnsureCreatedAsync(shop); // samples only: see ShopQueues

// A job started when the notifications worker inbox has messages (e.g. an Azure Container Apps job
// scaled by KEDA on the queue): it runs the notifications module as a Worker, the only process
// registering the confirmation sender, drains its worker inbox once, and exits. The event bus host
// relays what its handlers publish.
builder.Services.AddPolochon(p => p
    .AddShopModules(shop)
    .WithoutEventBus()
    .NotificationsWorker());

using var host = builder.Build();

// 0: every message handled; 1: a message failed (retried by a later run, or poisoned); 2: the job could not run.
return await host.RunWorkerAsync();
