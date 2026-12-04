# Polochon.Serilog

Replaces Polochon's default console logging with [Serilog](https://serilog.net/), for the whole host or for a single module. Each module has its own logger factory, so a module's Serilog configuration never affects the host or another module.

## Install

```sh
dotnet add package Polochon.Serilog
```

The package brings the console sink only. Add any other sink (e.g. `Serilog.Sinks.Seq`) to write elsewhere.

## The host

```csharp
using Polochon.Serilog;

builder.Services.AddPolochon().WithSerilog();

// or extend Polochon's base configuration:
builder.Services.AddPolochon().WithSerilog(config => config
    .MinimumLevel.Warning()
    .WriteTo.Seq("http://seq:5341"));
```

The host's logger also becomes the process-wide `Serilog.Log.Logger`.

## One module

```csharp
builder.Services.AddModule<InventoryModule>().WithSerilog();

builder.Services.AddModule<BillingModule>().WithSerilog(config => config
    .MinimumLevel.Debug());
```

Each module gets its own Serilog logger, with every event tagged with the module's name. It never touches `Serilog.Log.Logger`, so modules configured differently do not interfere with one another or with the host.

## Other logging providers

At either level, Serilog still hands every event to the other logging providers of the same container, such as OpenTelemetry's (`Polochon.Telemetry.OpenTelemetry`), so the two combine in either order:

```csharp
builder.Services.AddModule<InventoryModule>().WithSerilog().WithOpenTelemetry();
```

Polochon's base console provider is the exception: `WithSerilog()` removes it, since Serilog's console sink replaces it and events would otherwise be written twice.

See the [repository's README](https://github.com/Shinboku-io/polochon#readme) for the rest of the kernel.
