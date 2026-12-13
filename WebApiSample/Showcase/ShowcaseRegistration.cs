using MBL.ConfigurationScopedService;
using Microsoft.AspNetCore.Mvc;
using MBL.ConfigurationScopedService.Advanced;

namespace WebApiSample.Showcase;

public static class ShowcaseRegistration
{
    public static IServiceCollection AddShowcase(this IServiceCollection services, IConfiguration configuration)
    {
        var showcase = configuration.GetSection("Showcase");

        // 1. Interface registration with no factory: GreetingOptions is passed to GreetingService's constructor and
        //    ILogger<GreetingService> comes from the container.
        services.Configure<GreetingOptions>(showcase.GetSection("Greeting"));
        services.AddConfigurationScoped<GreetingOptions, IGreetingService, GreetingService>();

        // 2. A disposable service with a factory, registered under an interface marked [ConfigurationScopedProxy] so it
        //    can be injected directly.  WarnWhenPhaseOutExceeds logs when a request hangs on to an old instance for longer
        //    than expected.
        //
        //    MaxLiveInstances caps how many clients can be alive at once (each would own a connection pool).  The limit
        //    comes from configuration so operations can set it per environment, with 0 meaning no limit: a small cap in
        //    production where connections are scarce, none in development.  It is read once at startup.
        services.Configure<ClientOptions>(showcase.GetSection("Client"));
        services.AddConfigurationScoped<ClientOptions, IShowcaseClient, ShowcaseClient>(b => b
            .UseFactory((sp, options) => new ShowcaseClient(options, sp.GetRequiredService<ILogger<ShowcaseClient>>()))
            .WarnWhenPhaseOutExceeds(TimeSpan.FromSeconds(20))
            .MaxLiveInstances(showcase.GetValue("Limits:ClientMaxLiveInstances", 0)));

        // 3. Drain before swap: at most one ExclusiveResource is ever alive.  If open scopes don't release the old one
        //    within 20 seconds, the swap is abandoned and retried later.
        //
        //    ExclusiveResource is disposable and has no interface (think of a type from another library), so it can't use
        //    a generated proxy.  ScopeFactoryOnly registers only IConfigurationScoped<ExclusiveResource> and the
        //    scope factory, whose GetServiceAsync/CreateAsync also let callers wait for a drain without blocking a thread.
        services.Configure<ExclusiveOptions>(showcase.GetSection("Exclusive"));
        services.AddConfigurationScoped<ExclusiveOptions, ExclusiveResource>(b => b
            .DrainBeforeSwap(TimeSpan.FromSeconds(20))
            .ScopeFactoryOnly());

        // 4. One service, two sections.  A change to either rebuilds PriceCalculator from both; DebounceChanges waits
        //    for edits to settle so a save touching both sections produces one rebuild.
        services.Configure<PricingOptions>(showcase.GetSection("Pricing"));
        services.Configure<TaxOptions>(showcase.GetSection("Tax"));
        services.AddConfigurationScoped<PriceCalculator>(b => b
            .WithOptions<PricingOptions>()
            .WithOptions<TaxOptions>()
            .DebounceChanges(TimeSpan.FromMilliseconds(500)));

        // 5. An async factory with warm up, checked at startup, retried with backoff when a rebuild fails, and announced
        //    with OnSwapped.  Only the very first build makes callers wait; rebuilds happen while the old catalog serves.
        services.Configure<CatalogOptions>(showcase.GetSection("Catalog"));
        services.AddConfigurationScoped<CatalogOptions, Catalog>(b => b
            .UseAsyncFactory((sp, options, ct) => Catalog.LoadAsync(options, sp.GetRequiredService<ILogger<Catalog>>(), ct))
            .ValidateOnStart()
            .RetryFailedRebuilds(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30))
            .OnSwapped((sp, options, catalog) => sp.GetRequiredService<ILogger<Catalog>>()
                .LogInformation("Catalog #{Instance} from {Source} is now in service", catalog.Instance, options.Source)));

        services.AddSingleton(sp => new RootServices(sp));

        // 6. A type from another library, injected through a generated wrapper (ShowcaseHttpClient).  HttpClient is
        //    disposable, and the wrapper is what makes direct injection allowed.
        services.Configure<HttpApiOptions>(showcase.GetSection("Http"));
        services.AddConfigurationScoped<HttpApiOptions, HttpClient>(b => b
            .UseFactory((_, options) => new HttpClient
            {
                BaseAddress = new Uri(options.BaseAddress),
                Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds),
            }));

        // 7. The IOptionsMonitor race (see /scenarios/options-monitor-race): the same service written the common way, as
        //    a singleton following IOptionsMonitor.OnChange, and registered as configuration scoped.
        services.Configure<FeatureOptions>(showcase.GetSection("Feature"));
        services.AddSingleton<OptionsMonitorFeatureService>();
        services.AddConfigurationScoped<FeatureOptions, ConfigurationScopedFeatureService>();

        return services;
    }

    public static IEndpointRouteBuilder MapRuntimeConfiguration(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/config").WithTags("2. Change configuration");

        group.MapGet("/", (IConfiguration configuration, string section = "Showcase") =>
                Results.Ok(configuration.GetSection(section).AsEnumerable(makePathsRelative: false)
                    .Where(kv => kv.Value is not null)
                    .OrderBy(kv => kv.Key)
                    .ToDictionary(kv => kv.Key, kv => kv.Value)))
            .WithSummary("Show the effective configuration of a section")
            .WithDescription("Includes values from appsettings.json and any runtime overrides.");

        group.MapPut("/", (RuntimeConfiguration runtime, string key, string value) =>
            {
                runtime.Set(key, value);
                return Results.Ok(runtime.Overrides);
            })
            .WithSummary("Override a configuration value at runtime")
            .WithDescription("Example: key = Showcase:Greeting:Name, value = there. The change goes through the normal reload pipeline, exactly like saving appsettings.json. Overrides win over appsettings.json until cleared.");

        group.MapGet("/overrides", (RuntimeConfiguration runtime) => Results.Ok(runtime.Overrides))
            .WithSummary("List the runtime overrides");

        group.MapDelete("/", (RuntimeConfiguration runtime) =>
            {
                runtime.ClearAll();
                return Results.NoContent();
            })
            .WithSummary("Clear all runtime overrides, reverting to appsettings.json");

        return app;
    }

    public static IEndpointRouteBuilder MapShowcaseMinimalApis(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/minimal").WithTags("4. Usage patterns (minimal APIs)");

        // Inject the service directly, like any scoped service
        group.MapGet("/greeting", (IGreetingService greeter) =>
            new { greeter.Instance, Message = greeter.Greet() });

        // Inject the accessor and await it.  Never blocks a thread, even during a DrainBeforeSwap swap.
        group.MapGet("/greeting-async", async (IConfigurationScoped<IGreetingService> greeter, CancellationToken ct) =>
        {
            var service = await greeter.GetServiceAsync(ct);
            return new { service.Instance, Message = service.Greet() };
        });

        // A disposable service behind a [ConfigurationScopedProxy] interface is injected like any other
        group.MapGet("/client", async (IShowcaseClient client, CancellationToken ct) =>
            new { client.Instance, client.Options.Endpoint, Sent = await client.SendAsync("hello", ct) });

        // Keyed services resolve with [FromKeyedServices], directly or through the accessor
        group.MapGet("/keyed/service2", ([FromKeyedServices(MyServiceKeys.Service2)] MyService service) =>
            service.IsEnabled() ? service.DoWork() : "Disabled");

        group.MapGet("/keyed/service2-accessor", async ([FromKeyedServices(MyServiceKeys.Service2)] IConfigurationScoped<MyService> accessor, CancellationToken ct) =>
        {
            var service = await accessor.GetServiceAsync(ct);
            return service.IsEnabled() ? service.DoWork() : "Disabled";
        });

        // A service built from two sections
        group.MapGet("/pricing", (PriceCalculator calculator, decimal price) => calculator.Quote(price));

        return app;
    }
}
