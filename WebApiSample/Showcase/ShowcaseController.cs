using System.Diagnostics;
using MBL.ConfigurationScopedService;
using Microsoft.AspNetCore.Mvc;
using MBL.ConfigurationScopedService.Advanced;

namespace WebApiSample.Showcase;

[ApiController]
[Tags("3. Usage patterns (controller)")]
[Route("showcase")]
public class ShowcaseController : ControllerBase
{
    [HttpGet]
    public IActionResult Index() => Ok(new
    {
        HowToUse = new[]
        {
            "Quickest start: the /scenarios endpoints each run a complete demonstration and return a timeline. No setup needed.",
            "To change configuration from Swagger instead of editing appsettings.json, use PUT /config (and DELETE /config to revert).",
            "Every showcase service numbers its instances, so each response says which instance served it.",
            "Alternatively, edit WebApiSample/appsettings.json while the app runs; changes are picked up within about a second of saving. Runtime overrides from PUT /config take precedence until cleared.",
            "Each change must actually change a value: saving the same values again is ignored.",
            "The hold endpoints don't return until their time is up, so call them from their own browser tab or terminal and make the other calls from a second one. A single Swagger tab is stuck until the hold returns.",
            "Watch the app's console: services log when each instance is built and disposed.",
        },
        Endpoints = new object[]
        {
            Entry("GET /showcase/direct", "Inject the service directly into an action, like any scoped service."),
            Entry("GET /showcase/accessor", "Inject IConfigurationScoped<T> and read .Service."),
            Entry("GET /showcase/accessor-async", "Inject IConfigurationScoped<T> and await GetServiceAsync(). Never blocks a thread, even during a DrainBeforeSwap swap."),
            Entry("GET /showcase/manual-scope", "Open a scope yourself with IServiceScopeFactory<T>, the way background services do."),

            Walkthrough(
                "GET /showcase/pinned?seconds=10",
                "A request keeps the instance it started with, even if the configuration changes partway through.",
                [
                    "Call /showcase/pinned?seconds=10 from its own tab.",
                    "Within 10 seconds, change Showcase:Greeting:Name (e.g. \"world\" -> \"there\") and save.",
                    "Wait for the response.",
                ],
                [
                    "thisRequest.startedWith and thisRequest.endedWith are the same instance with the old message (sameInstance: true).",
                    "newRequestsGet is a new instance with the new message: requests that start now already see the change.",
                ]),

            Entry("GET /showcase/client", "A disposable service, injected through IConfigurationScoped<T>."),

            Walkthrough(
                "GET /showcase/client/hold?seconds=10",
                "Overlap mode (the default) with a disposable service: replaced instances stay usable for the requests holding them and are disposed only when the last one finishes.",
                [
                    "Call /showcase/client/hold?seconds=15 from its own tab. It takes the current instance, say #2.",
                    "Within a few seconds, change Showcase:Client:Endpoint (e.g. to https://api2.example.com) and save.",
                    "While the hold is still running, call /showcase/client from another tab.",
                    "Wait for the hold to return, and watch the console.",
                ],
                [
                    "Step 3 answers immediately with a new instance and the new endpoint. New requests never wait in overlap mode; two instances are briefly alive.",
                    "The hold returns its original instance with the old endpoint and disposedBeforeRequestEnded: false. The instance was replaced, but never disposed while this request was using it.",
                    "Right after the hold returns, the console logs 'Disposed ShowcaseClient #2'.",
                    "Optional: hold for 40 seconds and change the endpoint early. After 20 seconds the console warns that a phased out instance is still referenced (WarnWhenPhaseOutExceeds). That's how you'd spot a request or job holding an old instance far longer than expected.",
                ]),

            Entry("GET /showcase/third-party", "A type from another library (HttpClient), injected through a wrapper generated from [ConfigurationScopedProxy<HttpClient>] on a partial class. Change Showcase:Http:BaseAddress and call it again."),

            Entry("GET /showcase/client/proxy", "What the container actually injects for IShowcaseClient: a generated proxy, so ending the request disposes the proxy and never the shared client."),

            Walkthrough(
                "GET /showcase/exclusive/hold?seconds=15",
                "DrainBeforeSwap (20 second timeout): at most one instance is ever alive. On a change, new requests wait until the old instance is released, then get the new one.",
                [
                    "Call /showcase/exclusive/hold?seconds=15 from its own tab. It takes the current instance.",
                    "Within a few seconds, change Showcase:Exclusive:Port to a new number and save.",
                    "Right away, call /showcase/exclusive from another tab. It does not answer yet: it is waiting for the hold to release the old instance.",
                    "Wait for both to return, and watch the console.",
                ],
                [
                    "The hold returns its original instance and port.",
                    "The console logs 'Released ExclusiveResource #old' and only then 'Bound ExclusiveResource #new ... (1 alive)'. The two never overlapped.",
                    "/showcase/exclusive returns the new instance and port, instancesAliveWhenBuilt: 1, and waitedMilliseconds roughly equal to the time between your save and the end of the hold.",
                    "Every request for ExclusiveResource waits during the drain (including another hold). Other services are unaffected.",
                ],
                new
                {
                    WhenTheDrainTimesOut = new[]
                    {
                        "Repeat the steps with /showcase/exclusive/hold?seconds=40, longer than the 20 second timeout.",
                        "About 20 seconds after your save, the console warns 'Open scopes did not release the current ExclusiveResource within 00:00:20 ... it will be retried after 00:00:20'.",
                        "At that moment /showcase/exclusive returns the OLD instance and port (waitedMilliseconds about 20000): the swap was abandoned and the old instance put back into service, so callers are never stuck for longer than the timeout.",
                        "Requests keep getting the old instance until the retry, 20 seconds later. If the hold has ended by then, the swap goes through immediately and /showcase/exclusive shows the new port.",
                        "If something still holds the old instance at every retry, the change never applies, and every attempt makes callers wait up to 20 seconds. That's the cost of drain mode, and why it's only for services that truly can't have two instances at once.",
                    },
                }),

            Entry("GET /showcase/exclusive", "Get the DrainBeforeSwap resource. Waits (asynchronously) while a swap is draining and reports how long. Use it with /showcase/exclusive/hold."),
            Entry("GET /showcase/pricing?price=100", "A service built from two sections, Showcase:Pricing and Showcase:Tax. Change both in one save and it rebuilds once."),

            Walkthrough(
                "GET /showcase/catalog",
                "An async factory (UseAsyncFactory) that takes a while to load, checked at startup (ValidateOnStart), retried with backoff when a rebuild fails (RetryFailedRebuilds), and announced with OnSwapped.",
                [
                    "Call /showcase/catalog and note the instance and source.",
                    "Change Showcase:Catalog:Source to something new and save, then call /showcase/catalog right away, several times.",
                    "Now set Source to \"fail\" and save. Call /showcase/catalog and /showcase/status.",
                    "Set Source back to a normal value and save.",
                ],
                [
                    "Step 2: calls keep answering instantly with the old catalog while the new one loads (LoadMilliseconds), then switch. The console logs 'Catalog #n ... is now in service' from OnSwapped.",
                    "Step 3: the console logs a failed build, then retries after 2s, 4s, 8s... (capped at 30s). /showcase/catalog still serves the last good catalog, and /showcase/status shows it Degraded with the error.",
                    "Step 4: the new value is tried immediately, without waiting for the next retry, and the status returns to Healthy.",
                    "Startup: set Source to \"fail\" and restart the app. It refuses to start, because ValidateOnStart builds the catalog during startup.",
                ]),

            Walkthrough(
                "Showcase:Limits:ClientMaxLiveInstances",
                "MaxLiveInstances, with the limit taken from configuration and 0 meaning no limit. It is read once at startup.",
                [
                    "Set Showcase:Limits:ClientMaxLiveInstances to 2 and restart the app.",
                    "Start /showcase/client/hold?seconds=30 in its own tab.",
                    "Change Showcase:Client:Endpoint and save: the held client and the new one make two.",
                    "Change the endpoint again and save, then call /showcase/client and /showcase/status.",
                    "Wait for the hold to return, then call /showcase/client again.",
                ],
                [
                    "Step 4: the second change waits, because applying it would make three clients. /showcase/client still returns the second client, and /showcase/status reports the waiting change and the limit. The console warns once.",
                    "Step 5: once the held client is released and disposed, the waiting change is applied by itself.",
                    "With the limit at 0 (no limit), the second change applies immediately and three clients are briefly alive.",
                ]),

            Entry("GET /showcase/status", "IConfigurationScopedServiceDiagnostics: the state of every configuration scoped service (version, live instances, pending change, last error)."),
            Entry("GET /health", "ConfigurationScopedServicesHealthCheck: Unhealthy if a service has no instance, Degraded if one is serving older configuration, Healthy otherwise."),
            Entry("GET /showcase/root-resolution", "What happens if a configuration scoped service is resolved from the root provider, which is what injecting it into a singleton does: it is refused, because it would never reload. (In Development the container's own scope validation refuses it first.)"),
            Entry("GET /showcase/keyed/{key}", "Resolve a keyed service by key at runtime (Service1 or Service2)."),
            Entry("GET /keyed-services/service1", "Factory failure: set MyOptions1:WorkValue to \"throw\" and Service1 keeps its previous instance. Set it to anything else to recover."),
            Entry("GET /minimal/...", "The same interactions written as minimal APIs (see Swagger)."),
        },
    });

    private static object Entry(string endpoint, string shows) => new { Endpoint = endpoint, Shows = shows };

    private static object Walkthrough(string endpoint, string shows, string[] tryIt, string[] whatYoullSee, object? more = null) =>
        new { Endpoint = endpoint, Shows = shows, TryIt = tryIt, WhatYoullSee = whatYoullSee, More = more };

    [HttpGet("direct")]
    public IActionResult Direct([FromServices] IGreetingService greeter) =>
        Ok(new { greeter.Instance, Message = greeter.Greet() });

    [HttpGet("accessor")]
    public IActionResult Accessor([FromServices] IConfigurationScoped<IGreetingService> greeter) =>
        Ok(new { greeter.Service.Instance, Message = greeter.Service.Greet() });

    [HttpGet("accessor-async")]
    public async Task<IActionResult> AccessorAsync([FromServices] IConfigurationScoped<IGreetingService> greeter, CancellationToken ct)
    {
        var service = await greeter.GetServiceAsync(ct);
        return Ok(new { service.Instance, Message = service.Greet() });
    }

    [HttpGet("manual-scope")]
    public async Task<IActionResult> ManualScope([FromServices] IServiceScopeFactory<IGreetingService> factory, CancellationToken ct)
    {
        using var scope = await factory.CreateAsync(ct);
        return Ok(new { scope.Service.Instance, Message = scope.Service.Greet() });
    }

    [HttpGet("pinned")]
    public async Task<IActionResult> Pinned(
        [FromServices] IConfigurationScoped<IGreetingService> greeter,
        [FromServices] IServiceScopeFactory<IGreetingService> factory,
        int seconds = 10,
        CancellationToken ct = default)
    {
        var at_start = await greeter.GetServiceAsync(ct);
        var start_message = at_start.Greet();

        await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 60)), ct);

        var at_end = await greeter.GetServiceAsync(ct);

        // A brand new scope, standing in for a request that starts now
        using var fresh = await factory.CreateAsync(ct);

        return Ok(new
        {
            ThisRequest = new
            {
                StartedWith = new { at_start.Instance, Message = start_message },
                EndedWith = new { at_end.Instance, Message = at_end.Greet() },
                SameInstance = ReferenceEquals(at_start, at_end),
            },
            NewRequestsGet = new { fresh.Service.Instance, Message = fresh.Service.Greet() },
        });
    }

    [HttpGet("client")]
    public async Task<IActionResult> Client(IShowcaseClient client, CancellationToken ct) =>
        Ok(new { client.Instance, client.Options.Endpoint, Sent = await client.SendAsync("hello", ct) });

    [HttpGet("client/hold")]
    public async Task<IActionResult> HoldClient(IShowcaseClient client, int seconds = 10, CancellationToken ct = default)
    {
        var endpoint = client.Options.Endpoint;

        await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 60)), ct);

        return Ok(new { client.Instance, Endpoint = endpoint, DisposedBeforeRequestEnded = client.IsDisposed, Sent = await client.SendAsync("still here", ct) });
    }

    [HttpGet("third-party")]
    public IActionResult ThirdParty(ShowcaseHttpClient http) =>
        Ok(new
        {
            InjectedType = http.GetType().Name,
            BaseAddress = http.BaseAddress?.ToString(),
            TimeoutSeconds = http.Timeout.TotalSeconds,
            Explanation = "ShowcaseHttpClient is an empty partial class marked [ConfigurationScopedProxy<HttpClient>]. The generator adds a member " +
                          "forwarding each public member of HttpClient (GetAsync, SendAsync, BaseAddress, ...) to the HttpClient pinned for this request.",
        });

    [HttpGet("client/proxy")]
    public IActionResult ClientProxy(IShowcaseClient client, [FromServices] IConfigurationScoped<IShowcaseClient> pinned) =>
        Ok(new
        {
            InjectedType = client.GetType().Name,
            SharedInstanceType = pinned.Service.GetType().Name,
            client.Instance,
            Explanation = "Registering a disposable service under an interface marked [ConfigurationScopedProxy] makes the container receive this proxy " +
                          "instead of the shared instance. A disposable service without such an interface fails to compile (CSS010) unless it is " +
                          "registered with ScopeFactoryOnly() and consumed through IConfigurationScoped<T>.",
        });

    [HttpGet("exclusive/hold")]
    public async Task<IActionResult> HoldExclusive([FromServices] IConfigurationScoped<ExclusiveResource> resource, int seconds = 15, CancellationToken ct = default)
    {
        var service = await resource.GetServiceAsync(ct);
        await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 60)), ct);
        return Ok(new { service.Instance, service.Port, HeldForSeconds = seconds });
    }

    [HttpGet("exclusive")]
    public async Task<IActionResult> Exclusive([FromServices] IConfigurationScoped<ExclusiveResource> resource, CancellationToken ct)
    {
        var waited = Stopwatch.StartNew();
        var service = await resource.GetServiceAsync(ct);

        return Ok(new
        {
            service.Instance,
            service.Port,
            InstancesAliveWhenBuilt = service.AliveAtConstruction,
            WaitedMilliseconds = waited.ElapsedMilliseconds,
        });
    }

    [HttpGet("pricing")]
    public IActionResult Pricing([FromServices] PriceCalculator calculator, decimal price = 100) => Ok(calculator.Quote(price));

    [HttpGet("catalog")]
    public async Task<IActionResult> Catalog([FromServices] IConfigurationScoped<Catalog> catalog, CancellationToken ct)
    {
        var service = await catalog.GetServiceAsync(ct);
        return Ok(new { service.Instance, service.Options.Source, service.Items, service.CreatedAt });
    }

    [HttpGet("status")]
    public IActionResult Status([FromServices] IConfigurationScopedServiceDiagnostics diagnostics) =>
        Ok(diagnostics.GetStatuses().Select(s => new
        {
            Service = s.ServiceType.Name,
            Key = s.ServiceKey,
            s.Options,
            State = s.State.ToString(),
            s.CurrentVersion,
            s.CurrentSince,
            s.ChangePending,
            s.LiveInstances,
            LastError = s.LastError?.Message,
            s.LastErrorAt,
            s.Detail,
        }));

    [HttpGet("root-resolution")]
    public IActionResult RootResolution([FromServices] RootServices root)
    {
        try
        {
            root.Provider.GetRequiredService<IGreetingService>();
            return Ok("Resolved from the root provider (this should not happen)");
        }
        catch (InvalidOperationException ex)
        {
            return Ok(new { Refused = true, ex.Message });
        }
    }

    [HttpGet("keyed/{key}")]
    public async Task<IActionResult> Keyed(string key, CancellationToken ct)
    {
        if (key is not (MyServiceKeys.Service1 or MyServiceKeys.Service2))
        {
            return NotFound($"Use {MyServiceKeys.Service1} or {MyServiceKeys.Service2}.");
        }

        var accessor = HttpContext.RequestServices.GetRequiredKeyedService<IConfigurationScoped<MyService>>(key);
        var service = await accessor.GetServiceAsync(ct);

        return Ok(new { Key = key, Enabled = service.IsEnabled(), Value = service.IsEnabled() ? service.DoWork() : null });
    }
}
