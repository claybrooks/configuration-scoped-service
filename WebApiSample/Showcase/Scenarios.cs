using System.Diagnostics;
using MBL.ConfigurationScopedService;
using MBL.ConfigurationScopedService.Advanced;

namespace WebApiSample.Showcase;

public static class Scenarios
{
    private static readonly TimeSpan SwapTimeout = TimeSpan.FromSeconds(30);

    public static IEndpointRouteBuilder MapScenarios(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/scenarios").WithTags("1. Scenarios (start here)");

        group.MapGet("/options-monitor-race", OptionsMonitorRace)
            .WithSummary("The problem: IOptionsMonitor vs. a configuration scoped service")
            .WithDescription("A caller checks a feature flag, the flag is switched off, then the caller uses the feature. The IOptionsMonitor-based singleton throws; the configuration scoped service completes, because the request keeps the instance it started with.");

        group.MapGet("/request-keeps-its-instance", RequestKeepsItsInstance)
            .WithSummary("A scope keeps its instance across a configuration change")
            .WithDescription("Pins a greeting service, changes Showcase:Greeting:Name, and shows that the pinned instance is unchanged while new scopes receive a new instance.");

        group.MapGet("/disposal", Disposal)
            .WithSummary("A disposable service, injected directly, is disposed only after its last scope ends")
            .WithDescription("Resolves IShowcaseClient in a scope, as a request would. Because the interface is marked [ConfigurationScopedProxy], the scope receives a generated proxy. Changes Showcase:Client:Endpoint, shows the old client is still usable, then ends the scope and shows the old client being disposed by the library, never by the container.");

        group.MapGet("/drain-before-swap", DrainBeforeSwap)
            .WithSummary("DrainBeforeSwap: callers wait for the old instance to be released")
            .WithDescription("Holds the exclusive resource for holdSeconds, changes Showcase:Exclusive:Port, and requests a new instance. With holdSeconds below the 20 second drain timeout the request waits and receives the new instance; above it, the swap is abandoned and the request receives the old one.");

        group.MapGet("/failed-rebuild", FailedRebuild)
            .WithSummary("A failed rebuild keeps the previous instance in service")
            .WithDescription("Sets MyOptions1:WorkValue to \"throw\", which makes Service1's factory fail, and shows the previous instance still serving with the registration reported as Degraded. Then restores the value and shows recovery.");

        return app;
    }

    private static async Task<IResult> OptionsMonitorRace(
        RuntimeConfiguration configuration,
        OptionsMonitorFeatureService monitorService,
        IServiceScopeFactory<ConfigurationScopedFeatureService> scopedFactory)
    {
        const string key = "Showcase:Feature:Enabled";
        var timeline = new Timeline();

        try
        {
            configuration.Set(key, "true");
            await WaitForAsync(async () => await IsEnabledAsync(scopedFactory) && monitorService.IsEnabled());
            timeline.Add($"Set {key} = true.");

            // The "request" begins: both callers check the flag before using the feature
            using var request = await scopedFactory.CreateAsync();
            var scoped = request.Service;

            timeline.Add($"Request checks IsEnabled(): IOptionsMonitor service = {monitorService.IsEnabled()}, configuration scoped service = {scoped.IsEnabled()}.");

            configuration.Set(key, "false");
            await WaitForAsync(async () => !await IsEnabledAsync(scopedFactory) && !monitorService.IsEnabled());
            timeline.Add($"Set {key} = false while the request is in progress.");

            var monitor_result = Try(monitorService.UseFeature);
            var scoped_result = Try(scoped.UseFeature);

            timeline.Add($"Request calls UseFeature() on the IOptionsMonitor service: {monitor_result}");
            timeline.Add($"Request calls UseFeature() on the configuration scoped service: {scoped_result}");

            return Results.Ok(new
            {
                Scenario = "IOptionsMonitor race",
                Timeline = timeline.Entries,
                Conclusion = "The IOptionsMonitor-based service changed underneath the request between the check and the use. " +
                             "The configuration scoped request kept the instance it started with, so the check and the use agreed.",
            });
        }
        finally
        {
            configuration.Clear(key);
        }
    }

    private static async Task<IResult> RequestKeepsItsInstance(
        RuntimeConfiguration configuration,
        IServiceScopeFactory<IGreetingService> factory)
    {
        const string key = "Showcase:Greeting:Name";
        var timeline = new Timeline();

        try
        {
            using var held = await factory.CreateAsync();
            timeline.Add($"Scope A pins instance #{held.Service.Instance}: \"{held.Service.Greet()}\".");

            configuration.Set(key, "scenario");
            var current = await WaitForNewInstanceAsync(factory, held.Service.Instance, s => s.Instance);
            timeline.Add($"Set {key} = \"scenario\". New scopes now receive instance #{current.Instance}: \"{current.Greet()}\".");

            timeline.Add($"Scope A still has instance #{held.Service.Instance}: \"{held.Service.Greet()}\".");

            return Results.Ok(new
            {
                Scenario = "A scope keeps its instance",
                Timeline = timeline.Entries,
                Conclusion = "The change applied to new scopes immediately, and the existing scope observed one configuration throughout.",
            });
        }
        finally
        {
            configuration.Clear(key);
        }
    }

    private static async Task<IResult> Disposal(
        RuntimeConfiguration configuration,
        IServiceScopeFactory scopes,
        IServiceScopeFactory<IShowcaseClient> factory)
    {
        const string key = "Showcase:Client:Endpoint";
        var timeline = new Timeline();

        try
        {
            // Scope A stands in for a request that injected IShowcaseClient
            var scope_a = scopes.CreateScope();
            var client = scope_a.ServiceProvider.GetRequiredService<IShowcaseClient>();
            var old = scope_a.ServiceProvider.GetRequiredService<IConfigurationScoped<IShowcaseClient>>().Service;
            timeline.Add($"Scope A injects IShowcaseClient and receives a {client.GetType().Name} forwarding to client #{client.Instance} ({client.Options.Endpoint}).");

            configuration.Set(key, "https://scenario.example.com");
            var current = await WaitForNewInstanceAsync(factory, old.Instance, s => s.Instance);
            timeline.Add($"Set {key}. New scopes receive client #{current.Instance} ({current.Options.Endpoint}).");
            timeline.Add($"Scope A's client still works: {await client.SendAsync("from scope A", default)}. Disposed: {old.IsDisposed}.");

            scope_a.Dispose();
            timeline.Add("Scope A ends. The container disposes the proxy it handed out; that releases scope A's use of client #" + old.Instance + ".");

            await WaitForAsync(() => Task.FromResult(old.IsDisposed));
            timeline.Add($"Client #{old.Instance} disposed by the library: {old.IsDisposed}. Client #{current.Instance} is unaffected: disposed {current.IsDisposed}.");

            return Results.Ok(new
            {
                Scenario = "Disposal of a replaced instance",
                Timeline = timeline.Entries,
                Conclusion = "The disposable client was injected directly. The replaced client stayed usable while a scope held it, and was disposed " +
                             "as soon as that scope ended; the container only ever disposed the per-scope proxy.",
            });
        }
        finally
        {
            configuration.Clear(key);
        }
    }

    private static async Task<IResult> DrainBeforeSwap(
        RuntimeConfiguration configuration,
        IConfiguration config,
        IServiceScopeFactory<ExclusiveResource> factory,
        IConfigurationScopedServiceDiagnostics diagnostics,
        int holdSeconds = 3)
    {
        const string key = "Showcase:Exclusive:Port";
        holdSeconds = Math.Clamp(holdSeconds, 1, 30);
        var timeline = new Timeline();

        try
        {
            var held = await factory.CreateAsync();
            var old = held.Service;
            timeline.Add($"Scope A holds resource #{old.Instance} on port {old.Port}, and will release it after {holdSeconds}s.");

            var release = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(holdSeconds));
                held.Dispose();
                timeline.Add("Scope A releases the resource.");
            });

            var new_port = config.GetValue<int>(key) + 1;
            configuration.Set(key, new_port.ToString());
            await WaitForAsync(() => Task.FromResult(diagnostics.GetStatuses()
                .Single(s => s.ServiceType == typeof(ExclusiveResource)).State == ConfigurationScopedServiceState.Draining));
            timeline.Add($"Set {key} = {new_port}. The swap is draining; new scopes wait.");

            var wait = Stopwatch.StartNew();
            using (var next = await factory.CreateAsync())
            {
                var outcome = next.Service.Instance == old.Instance
                    ? "the old instance: the drain timed out, so the swap was abandoned and will be retried later"
                    : $"new resource #{next.Service.Instance} on port {next.Service.Port}, built while {next.Service.AliveAtConstruction} instance(s) were alive";

                timeline.Add($"Scope B waited {wait.Elapsed.TotalSeconds:0.0}s and received {outcome}.");
            }

            await release;

            return Results.Ok(new
            {
                Scenario = "DrainBeforeSwap",
                Timeline = timeline.Entries,
                Conclusion = holdSeconds < 20
                    ? "Scope B waited for the old instance to be released and disposed, so the two instances never overlapped."
                    : "The old instance was held longer than the 20 second drain timeout, so the swap was abandoned rather than stalling callers indefinitely.",
            });
        }
        finally
        {
            configuration.Clear(key);
        }
    }

    private static async Task<IResult> FailedRebuild(
        RuntimeConfiguration configuration,
        IServiceProvider services,
        IConfigurationScopedServiceDiagnostics diagnostics)
    {
        const string key = "MyOptions1:WorkValue";
        const string enabled_key = "MyOptions1:Enabled";
        var timeline = new Timeline();
        var factory = services.GetRequiredKeyedService<IServiceScopeFactory<MyService>>(MyServiceKeys.Service1);

        ConfigurationScopedServiceStatus Status() =>
            diagnostics.GetStatuses().Single(s => Equals(s.ServiceKey, MyServiceKeys.Service1));

        async Task<string> CurrentValueAsync()
        {
            using var scope = await factory.CreateAsync();
            return scope.Service.IsEnabled() ? scope.Service.DoWork() : "(disabled)";
        }

        try
        {
            configuration.Set(enabled_key, "true");
            configuration.Set(key, "before");
            await WaitForAsync(async () => await CurrentValueAsync() == "before");
            timeline.Add($"Service1 serves version {Status().CurrentVersion}, WorkValue \"before\". State: {Status().State}.");

            configuration.Set(key, "throw");
            await WaitForAsync(() => Task.FromResult(Status().State == ConfigurationScopedServiceState.Degraded));
            timeline.Add($"Set {key} = \"throw\". The factory threw. State: {Status().State}. Detail: {Status().Detail}");
            timeline.Add($"Service1 still serves version {Status().CurrentVersion}, WorkValue \"{await CurrentValueAsync()}\".");

            configuration.Set(key, "after");
            await WaitForAsync(async () => await CurrentValueAsync() == "after");
            timeline.Add($"Set {key} = \"after\". Service1 serves version {Status().CurrentVersion}, WorkValue \"after\". State: {Status().State}.");

            return Results.Ok(new
            {
                Scenario = "Failed rebuild",
                Timeline = timeline.Entries,
                Conclusion = "A configuration that could not be built never replaced a working instance, and the next valid configuration was applied normally.",
            });
        }
        finally
        {
            configuration.Clear(key, enabled_key);
        }
    }

    // ---- helpers ----

    private static async Task<bool> IsEnabledAsync(IServiceScopeFactory<ConfigurationScopedFeatureService> factory)
    {
        using var scope = await factory.CreateAsync();
        return scope.Service.IsEnabled();
    }

    private static async Task<T> WaitForNewInstanceAsync<T>(IServiceScopeFactory<T> factory, int oldInstance, Func<T, int> instanceOf)
    {
        var deadline = DateTime.UtcNow + SwapTimeout;
        while (true)
        {
            using (var scope = await factory.CreateAsync())
            {
                if (instanceOf(scope.Service) != oldInstance)
                {
                    return scope.Service;
                }
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The expected configuration change was not observed in time.");
            }

            await Task.Delay(25);
        }
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + SwapTimeout;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The expected configuration change was not observed in time.");
            }

            await Task.Delay(25);
        }
    }

    private static string Try(Func<string> action)
    {
        try
        {
            return $"returned \"{action()}\".";
        }
        catch (Exception ex)
        {
            return $"threw {ex.GetType().Name}: {ex.Message}";
        }
    }

    private sealed class Timeline
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly List<string> _entries = [];

        public IReadOnlyList<string> Entries
        {
            get
            {
                lock (_entries) return [.. _entries];
            }
        }

        public void Add(string entry)
        {
            lock (_entries) _entries.Add($"{_clock.Elapsed.TotalSeconds,5:0.00}s  {entry}");
        }
    }
}
