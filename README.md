# ConfigurationScopedService

[![Nuget](https://img.shields.io/nuget/v/ConfigurationScopedService)](https://www.nuget.org/packages/ConfigurationScopedService)
![.NET Version](https://img.shields.io/badge/.NET-10%2B_%7C_Standard_2.0-blue)

Painless live reloading for services built from configuration.

- Your service takes its options in the constructor and never thinks about reloading.
- When the configuration changes, new requests get a freshly built instance.
- Requests already in flight keep the instance they started with, so nothing changes under them.
- The old instance is disposed once the last request using it ends.

```
dotnet add package ConfigurationScopedService
```

Supports .NET 10 and later, and .NET Standard 2.0 (.NET Framework). The compile-time features need the .NET 8 SDK or later.

## Contents

- [Quick start](#quick-start)
- [Examples](#examples)
  - [Factories and interfaces](#factories-and-interfaces)
  - [Background work](#background-work)
  - [Disposable services](#disposable-services)
  - [Keyed services](#keyed-services)
  - [Slow or fallible construction](#slow-or-fallible-construction)
  - [Services that can't run twice](#services-that-cant-run-twice)
  - [Several options sections](#several-options-sections)
  - [The raw instance](#the-raw-instance)
- [In depth](#in-depth)
  - [Why](#why)
  - [How instances are shared](#how-instances-are-shared)
  - [Builder reference](#builder-reference)
  - [Rules](#rules)
  - [Monitoring](#monitoring)
  - [Testing](#testing)
- [Sample](#sample)

## Quick start

```csharp
public record GreetingOptions
{
    public string Greeting { get; init; } = "Hello";
}

public class Greeter(GreetingOptions options)
{
    public string Greet(string name) => $"{options.Greeting}, {name}!";
}

builder.Services.Configure<GreetingOptions>(builder.Configuration.GetSection("Greeting"));
builder.Services.AddConfigurationScoped<GreetingOptions, Greeter>();

app.MapGet("/hello/{name}", (string name, Greeter greeter) => greeter.Greet(name));
```

Edit `Greeting` in `appsettings.json` while the app runs, and the next request uses a new `Greeter`. The constructor receives the options value; its other parameters are resolved from the container.

Make options types `record`s or implement `IEquatable<T>`. Configuration sources often report a change when nothing changed, and value equality lets the library skip those rebuilds. Without it, every notification rebuilds the service, and a warning is logged at startup.

## Examples

### Factories and interfaces

```csharp
// Build instances yourself
builder.Services.AddConfigurationScoped<MyOptions, MyService>((sp, options) => new MyService(options));

// Register an implementation under an interface
builder.Services.AddConfigurationScoped<MyOptions, IMyService, MyService>();

// Bind to named options, and configure further through the builder
builder.Services.AddConfigurationScoped<MyOptions, MyService>(b => b
    .WithOptionsName("Primary")
    .UseFactory((sp, options) => new MyService(options, sp.GetRequiredService<ILogger<MyService>>()))
    .DebounceChanges(TimeSpan.FromMilliseconds(500)));
```

Factories run outside any scope. Singletons resolve normally, but resolving a scoped service such as a `DbContext` throws, because the instance would keep it for its whole life and share it across requests. If you need one only while building, create a scope inside the factory:

```csharp
.UseFactory((sp, options) =>
{
    using var scope = sp.CreateScope();
    var seed = scope.ServiceProvider.GetRequiredService<AppDbContext>().LoadSeedData();
    return new MyService(options, seed);
})
```

### Background work

Code with no request scope, such as a `BackgroundService`, uses `IServiceScopeFactory<T>` and creates one scope per unit of work. A scope held for the worker's whole life would keep its instance forever and never see a change.

```csharp
public class Worker(IServiceScopeFactory<MyService> scopes) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            using (var scope = await scopes.CreateAsync(stoppingToken))
            {
                scope.Service.DoWork();
            }

            await Task.Delay(1000, stoppingToken);
        }
    }
}
```

`IServiceScopeFactory<T>` is the library's generic type, not the container's `IServiceScopeFactory`. Don't inject a configuration scoped service into a singleton or resolve it from `app.Services`: that would keep the first instance forever, so the library throws.

### Disposable services

The container disposes whatever a scope resolves when the scope ends. A configuration scoped instance is shared between scopes, so a disposable one can't be handed to the container directly. The package's source generator gives you three options.

**Mark your interface with `[ConfigurationScopedProxy]`** (recommended):

```csharp
[ConfigurationScopedProxy]
public interface IPaymentClient : IDisposable
{
    Task<Receipt> ChargeAsync(Payment payment, CancellationToken cancellationToken);
}

builder.Services.AddConfigurationScoped<PaymentOptions, IPaymentClient, PaymentClient>();

public class CheckoutController(IPaymentClient client) : ControllerBase { }
```

Each scope gets a small generated proxy that forwards calls to the scope's instance. Disposing the proxy at the end of the scope releases the instance; the library disposes the instance itself once it's been replaced and no scope uses it. Don't dispose an injected proxy yourself, since others in the scope share it. Proxies also:

- wait asynchronously in `Task` and `ValueTask` members while an instance isn't ready yet, which makes them useful for non-disposable services with an [async factory](#slow-or-fallible-construction) or [`DrainBeforeSwap`](#services-that-cant-run-twice);
- detach event handlers when the scope ends;
- support generic interfaces, such as `IRepository<Order>`.

**Wrap a type you don't own with `[ConfigurationScopedProxy<T>]`** on an empty partial class:

```csharp
[ConfigurationScopedProxy<HttpClient>]
public partial class ScopedHttpClient;

builder.Services.AddConfigurationScoped<ApiOptions, HttpClient>(b => b
    .UseFactory((_, o) => new HttpClient { BaseAddress = o.BaseAddress }));

public class OrdersController(ScopedHttpClient http) : ControllerBase { }
```

The generated class has every public member of `T`. It also gets the extension methods in scope where it's declared, so with `using System.Net.Http.Json;` in that file, `ScopedHttpClient` has `GetFromJsonAsync`. C# 14 extension members are included with the .NET 11 SDK or later. Turn this off with `ForwardExtensions = false`. You can add your own members to the class. When `T` is an interface, such as a vendor's `IAmazonS3`, the class implements it and is injected as `T`.

**Use explicit scopes only**, with `ScopeFactoryOnly()`. The service is then available only through `IServiceScopeFactory<T>`:

```csharp
builder.Services.AddConfigurationScoped<SocketOptions, ThirdPartySocket>(b => b.ScopeFactoryOnly());
```

Registering a disposable service any other way is a compile-time error (`CSS010`), with a quick fix for each option, and is refused at startup.

### Keyed services

Register one service type several times, each bound to its own configuration:

```csharp
builder.Services.Configure<MyOptions>("Primary", builder.Configuration.GetSection("Primary"));
builder.Services.Configure<MyOptions>("Secondary", builder.Configuration.GetSection("Secondary"));

builder.Services.AddKeyedConfigurationScoped<MyOptions, MyService>("primary", b => b.WithOptionsName("Primary"));
builder.Services.AddKeyedConfigurationScoped<MyOptions, MyService>("secondary", b => b.WithOptionsName("Secondary"));

// Keyed factories receive the key
builder.Services.AddKeyedConfigurationScoped<MyOptions, MyService>("tertiary", (sp, key, options) => new MyService(options));
```

Resolve them with `[FromKeyedServices("primary")]`, or `GetRequiredKeyedService<IServiceScopeFactory<MyService>>("primary")` for explicit scopes.

### Slow or fallible construction

A service that must connect or load data before use can be built asynchronously. Combine that with startup validation, retries and a swap notification:

```csharp
builder.Services.AddConfigurationScoped<CatalogOptions, Catalog>(b => b
    .UseAsyncFactory(async (sp, options, ct) =>
    {
        var catalog = new Catalog(options);
        await catalog.LoadAsync(ct);
        return catalog;
    })
    .ValidateOnStart()
    .RetryFailedRebuilds(initialDelay: TimeSpan.FromSeconds(1), maxDelay: TimeSpan.FromMinutes(1))
    .OnSwapped((sp, options, catalog) =>
        sp.GetRequiredService<ILogger<Catalog>>().LogInformation("New catalog in service")));
```

- **`ValidateOnStart()`** builds the first instance during startup, so a bad initial configuration stops the app instead of failing the first request.
- **When a rebuild fails**, the error is logged and the current instance keeps serving. By default the next configuration change tries again; `RetryFailedRebuilds` retries the same configuration with backoff, for transient failures such as a dependency that's briefly down.
- **When no instance can be served** at all (the first build failed), callers get `ConfigurationScopedServiceUnavailableException` immediately rather than hanging, and the build is retried in the background.
- **`OnSwapped`** runs after each instance enters service. Work the instance needs before use belongs in the factory.

Only the first build delays callers. Code that waits for it synchronously (a directly injected service, or `Create` rather than `CreateAsync`) blocks a thread, and a wait over half a second is logged.

### Services that can't run twice

By default, old and new instances overlap while old scopes finish. A service that binds a port or holds an exclusive lock can't allow that. `DrainBeforeSwap` makes new scopes wait until the old instance is released and disposed, then builds the new one:

```csharp
builder.Services.AddConfigurationScoped<ListenerOptions, PortListener>(b => b
    .DrainBeforeSwap(TimeSpan.FromSeconds(20)));
```

If the old instance isn't released within the timeout, the swap is abandoned: the old instance goes back into service and the change is tried again later. Every change can therefore delay callers by up to the timeout, so use this only when overlap is impossible.

When overlap is fine but each instance is expensive, such as one holding a connection pool, cap the number alive at once instead. A change that would exceed the cap waits until an old instance is disposed:

```csharp
// 0 means no limit, so the cap can come from configuration and differ per environment
.MaxLiveInstances(builder.Configuration.GetValue("Limits:ClientMaxLiveInstances", 0))
```

### Several options sections

Prefer one options type per service. When an existing constructor already takes several, declare each section:

```csharp
public LegacyService(DbOptions db, CacheOptions cache, ILogger<LegacyService> logger) { }

builder.Services.AddConfigurationScoped<LegacyService>(b => b
    .WithOptions<DbOptions>()
    .WithOptions<CacheOptions>("Primary")
    .DebounceChanges(TimeSpan.FromMilliseconds(500)));
```

A change to any declared section rebuilds the service from the current values of all of them. `DebounceChanges` helps when two files are saved together and the combination in between is invalid.

Two named instances of the same options type need a factory, which receives an `OptionsSet`. Use `UseImplementation<T>()` to choose the implementation for an interface when there's no factory.

```csharp
builder.Services.AddConfigurationScoped<IReportService>(b => b
    .WithOptions<CacheOptions>("Primary")
    .WithOptions<CacheOptions>("Fallback")
    .UseFactory((sp, options) => new ReportService(
        options.Get<CacheOptions>("Primary"),
        options.Get<CacheOptions>("Fallback"))));
```

### The raw instance

A class wrapper isn't a `T`. When you need the actual instance, for example to pass it to code that requires a `T`, inject `IConfigurationScoped<T>` from the `MBL.ConfigurationScopedService.Advanced` namespace. It returns the same instance for the whole scope. Never dispose it.

```csharp
using MBL.ConfigurationScopedService.Advanced;

app.MapGet("/orders/{id}", async (int id, IConfigurationScoped<HttpClient> http, VendorSdk sdk, CancellationToken ct) =>
{
    var client = await http.GetServiceAsync(ct);
    return await sdk.GetOrderAsync(client, id, ct);
});
```

## In depth

### Why

The usual way to support reloadable configuration is to inject `IOptionsMonitor<T>` and update state in `OnChange`. That makes every such service responsible for thread safety and for consistency within a request:

```csharp
public class MyService
{
    private MyOptions _options;

    public MyService(IOptionsMonitor<MyOptions> monitor)
    {
        _options = monitor.CurrentValue;
        monitor.OnChange(o => _options = o);
    }

    public bool IsFeatureEnabled() => _options.FeatureEnabled;

    public int UseFeature() => _options.FeatureEnabled ? 1 : throw new InvalidOperationException("Feature is disabled");
}

// In a request: if the configuration changes between these two calls, UseFeature throws,
// a state no single configuration can produce.
if (service.IsFeatureEnabled())
{
    return service.UseFeature();
}
```

This library moves that responsibility out of the service. An instance never sees a configuration change, so:

- Services take their options in the constructor and treat them as immutable. No `IOptionsMonitor`, `OnChange` or locks.
- A scope, such as an HTTP request, sees one configuration from start to finish.
- Resources tied to an old configuration are released by the service's own `Dispose`.
- Reload handling is written once, in the library, instead of in every service.

### How instances are shared

While the configuration is unchanged, the service behaves like a singleton: every scope gets the same instance. When the configuration changes:

1. A new instance is built from the new configuration. The current one keeps serving meanwhile, so callers never wait for a rebuild.
2. New scopes get the new instance.
3. Scopes already using the old instance keep it until they end.
4. The old instance is disposed when the last scope using it ends.

Only the very first build makes callers wait.

### Builder reference

Every setting is optional.

| Method | Effect |
|---|---|
| `WithOptionsName(name)` | Bind to named options instead of the default. |
| `UseFactory(...)` | Build instances with a delegate. Overloads receive the service key. |
| `UseAsyncFactory(...)` | Build instances asynchronously. |
| `DebounceChanges(period)` | Apply a change only once the configuration has been stable for `period`. |
| `RetryFailedRebuilds(initial, max)` | Retry failed builds with exponential backoff. |
| `ValidateOnStart()` | Build the first instance during startup, and fail startup if that fails. |
| `OnSwapped(callback)` | Run after each instance enters service, including the first. |
| `DrainBeforeSwap(timeout)` | Never run two instances at once. Can't be combined with `MaxLiveInstances`. |
| `MaxLiveInstances(limit)` | Cap the instances alive at once (2 or more; `0` for no limit). |
| `WarnWhenPhaseOutExceeds(threshold)` | Log a warning when a replaced instance stays in use longer than `threshold`. |
| `ScopeFactoryOnly()` | Register only `IServiceScopeFactory<T>` and `IConfigurationScoped<T>`, not the service itself. |
| `ThrowOnUndisposedScopes()` | Throw when the container is disposed while scopes are still open. For development. |
| `WithOptions<T>(name)`, `UseImplementation<T>()` | Several options sections only: declare a section, or choose the implementation type. |

### Rules

These are checked in every environment, not only in Development:

- **One registration per service.** Registering the same service twice, or also registering it some other way (such as `AddScoped<MyService>()`), throws. Use keys for several instances of one type.
- **No scoped dependencies in factories**, and **no resolution from singletons or the root provider**, as explained above.
- **A constructor for the options.** Without a factory, the service needs a public constructor taking its options type (one per section type for several sections).
- **Disposable services** need a proxy, a wrapper or `ScopeFactoryOnly()`.

Most mistakes are reported while you type:

| Id | Severity | Meaning |
|---|---|---|
| `CSS001` | Error | An interface member a proxy can't forward. |
| `CSS002` | Error | A proxy interface that isn't public or internal. |
| `CSS003` | Error | A wrapper class or its type argument that isn't supported. |
| `CSS004` | Warning | A member with pointer types, not forwarded by a wrapper. |
| `CSS005` | Error | Two proxies or wrappers for the same type. |
| `CSS010` | Error | A disposable service registered for direct injection. Has quick fixes. |
| `CSS011` | Info | `IConfigurationScoped<T>` injected where the proxy or wrapper would do. |
| `CSS012` | Warning | A service without a factory that has no constructor taking its options. |
| `CSS013` | Warning | Disposing an injected proxy or a scope's shared instance. |
| `CSS014` | Warning | A registration without a factory inside a generic method, or of a private type: use `UseFactory`. |

If a class library registers a service whose wrapper is declared in a project it can't see, the registration still works at run time. Lower `CSS010` for that library in `.editorconfig` with `dotnet_diagnostic.CSS010.severity = warning`.

The library uses no reflection to create services, so apps using it can be trimmed and published with Native AOT.

### Monitoring

`IConfigurationScopedServiceDiagnostics` is registered automatically. `GetStatuses()` returns each registration's state (`Starting`, `Healthy`, `Degraded`, `Draining`, `Unavailable` or `Stopped`), its current version, whether a change is pending, how many instances are alive, and the last build error.

Add the health check to report it. It's unhealthy when a service is unavailable, and degraded while starting or when the latest configuration failed to build.

```csharp
builder.Services.AddHealthChecks()
    .AddCheck<ConfigurationScopedServicesHealthCheck>("configuration-scoped-services");
```

Metrics are published on the meter `MBL.ConfigurationScopedService`, tagged with `service.type` and `service.key`:

| Instrument | Description |
|---|---|
| `configscoped.builds` | Builds, tagged `result` = `success` or `failure`. |
| `configscoped.drains.abandoned` | `DrainBeforeSwap` swaps given up after the timeout. |
| `configscoped.instances.live` | Instances not yet disposed. |
| `configscoped.wait.duration` | Seconds callers waited for an instance. |

```csharp
builder.Services.AddOpenTelemetry().WithMetrics(m => m.AddMeter(ConfigurationScopedServiceMetrics.MeterName));
```

### Testing

Changes are applied in the background. After changing configuration in a test, await `WhenIdleAsync()` instead of a delay:

```csharp
configuration["Payments:Endpoint"] = "https://new.example";
configuration.Reload();
await provider.GetRequiredService<IConfigurationScopedServiceDiagnostics>().WhenIdleAsync();

using var scope = provider.CreateScope();
Assert.Equal("https://new.example", scope.ServiceProvider.GetRequiredService<IPaymentClient>().Endpoint);
```

A failed rebuild doesn't fault `WhenIdleAsync()`; check `GetStatuses()`.

The library uses the container's `TimeProvider`. Register a `FakeTimeProvider` (from Microsoft.Extensions.TimeProvider.Testing) to control debouncing, drain timeouts and retry backoff without real delays.

## Sample

`WebApiSample` demonstrates every feature:

```powershell
dotnet run --project WebApiSample
```

Swagger UI opens with the endpoints grouped in order:

1. **Scenarios** run a complete demonstration and return a timeline, with no setup. Start with `/scenarios/options-monitor-race`, which runs the race from [Why](#why) against both approaches side by side.
2. **Change configuration** with `PUT /config?key=...&value=...`, which goes through the normal reload pipeline. `DELETE /config` reverts.
3. **Usage patterns** show each way of consuming a service. `GET /showcase` lists them with instructions.
4. **Keyed services** shows two keyed registrations, also used by a background worker.
