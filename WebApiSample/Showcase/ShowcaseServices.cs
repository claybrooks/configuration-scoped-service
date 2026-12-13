using MBL.ConfigurationScopedService;
namespace WebApiSample.Showcase;

public abstract class NumberedInstance
{
    private static int s_next;

    public int Instance { get; } = Interlocked.Increment(ref s_next);
    public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
}

// ---------------------------------------------------------------------------------------------------------------------
// Greeting: the plain case.  One options section, registered against an interface, built without a factory (the options
// are passed to the constructor and everything else comes from the container).
// ---------------------------------------------------------------------------------------------------------------------

public sealed record GreetingOptions
{
    public string Greeting { get; set; } = "Hello";
    public string Name { get; set; } = "world";
}

public interface IGreetingService
{
    int Instance { get; }
    DateTimeOffset CreatedAt { get; }
    string Greet();
}

public sealed class GreetingService : NumberedInstance, IGreetingService
{
    private readonly GreetingOptions _options;

    public GreetingService(GreetingOptions options, ILogger<GreetingService> logger)
    {
        _options = options;
        logger.LogInformation("Built GreetingService #{Instance}: {Greeting}, {Name}", Instance, options.Greeting, options.Name);
    }

    public string Greet() => $"{_options.Greeting}, {_options.Name}!";
}

// ---------------------------------------------------------------------------------------------------------------------
// Client: a disposable service, the kind this library is most useful for (it owns a connection or a pool).  Its
// interface is marked [ConfigurationScopedProxy], so it is injected directly like any other service: the container
// receives a generated per-request proxy, and disposing that proxy never disposes the shared client.
// ---------------------------------------------------------------------------------------------------------------------

public sealed record ClientOptions
{
    public string Endpoint { get; set; } = "";
    public int TimeoutSeconds { get; set; }
}

[ConfigurationScopedProxy]
public interface IShowcaseClient : IAsyncDisposable
{
    int Instance { get; }
    ClientOptions Options { get; }
    bool IsDisposed { get; }
    Task<string> SendAsync(string message, CancellationToken cancellationToken);
}

public sealed class ShowcaseClient : NumberedInstance, IShowcaseClient
{
    private readonly ILogger _logger;

    public ShowcaseClient(ClientOptions options, ILogger<ShowcaseClient> logger)
    {
        Options = options;
        _logger = logger;
        _logger.LogInformation("Opened ShowcaseClient #{Instance} to {Endpoint}", Instance, options.Endpoint);
    }

    public ClientOptions Options { get; }
    public bool IsDisposed { get; private set; }

    public async Task<string> SendAsync(string message, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        await Task.Delay(10, cancellationToken);
        return $"Client #{Instance} sent \"{message}\" to {Options.Endpoint}";
    }

    public ValueTask DisposeAsync()
    {
        IsDisposed = true;
        _logger.LogInformation("Disposed ShowcaseClient #{Instance} ({Endpoint})", Instance, Options.Endpoint);
        return ValueTask.CompletedTask;
    }
}

// ---------------------------------------------------------------------------------------------------------------------
// Exclusive: a resource two instances can't share (think: binds a port), registered with DrainBeforeSwap.
// ---------------------------------------------------------------------------------------------------------------------

public sealed record ExclusiveOptions
{
    public int Port { get; set; }
}

public sealed class ExclusiveResource : NumberedInstance, IDisposable
{
    private static int s_alive;

    private readonly ILogger _logger;

    public ExclusiveResource(ExclusiveOptions options, ILogger<ExclusiveResource> logger)
    {
        Port = options.Port;
        _logger = logger;
        AliveAtConstruction = Interlocked.Increment(ref s_alive);
        _logger.LogInformation("Bound ExclusiveResource #{Instance} to port {Port} ({Alive} alive)", Instance, Port, AliveAtConstruction);
    }

    public int Port { get; }

    public int AliveAtConstruction { get; }

    public void Dispose()
    {
        Interlocked.Decrement(ref s_alive);
        _logger.LogInformation("Released ExclusiveResource #{Instance} (port {Port})", Instance, Port);
    }
}

// ---------------------------------------------------------------------------------------------------------------------
// Pricing: a service that depends on two sections, written the way existing code often is (one constructor parameter
// per options class).  Registered with WithOptions<T>() for each, plus DebounceChanges.
// ---------------------------------------------------------------------------------------------------------------------

public sealed record PricingOptions
{
    public string Currency { get; set; } = "USD";
    public decimal Discount { get; set; }
}

public sealed record TaxOptions
{
    public decimal Rate { get; set; }
}

public sealed class PriceCalculator : NumberedInstance
{
    private readonly PricingOptions _pricing;
    private readonly TaxOptions _tax;

    public PriceCalculator(PricingOptions pricing, TaxOptions tax, ILogger<PriceCalculator> logger)
    {
        _pricing = pricing;
        _tax = tax;
        logger.LogInformation("Built PriceCalculator #{Instance}: {Currency}, discount {Discount}, tax {Rate}", Instance, pricing.Currency, pricing.Discount, tax.Rate);
    }

    public object Quote(decimal listPrice)
    {
        var discounted = listPrice * (1 - _pricing.Discount);
        var total = discounted * (1 + _tax.Rate);

        return new
        {
            Instance,
            _pricing.Currency,
            ListPrice = listPrice,
            _pricing.Discount,
            TaxRate = _tax.Rate,
            Total = Math.Round(total, 2),
        };
    }
}

// ---------------------------------------------------------------------------------------------------------------------
// Catalog: built asynchronously (it "loads" its items before it can be used), validated at startup, and retried with
// backoff when a build fails.  Set Showcase:Catalog:Source to "fail" to watch it keep serving the previous catalog while
// retrying in the background, then set it back to recover.
// ---------------------------------------------------------------------------------------------------------------------

public sealed record CatalogOptions
{
    public string Source { get; set; } = "";
    public int LoadMilliseconds { get; set; }
}

public sealed class Catalog : NumberedInstance
{
    private Catalog(CatalogOptions options, IReadOnlyList<string> items)
    {
        Options = options;
        Items = items;
    }

    public CatalogOptions Options { get; }
    public IReadOnlyList<string> Items { get; }

    public static async Task<Catalog> LoadAsync(CatalogOptions options, ILogger logger, CancellationToken cancellationToken)
    {
        logger.LogInformation("Loading catalog from {Source}...", options.Source);

        // Stands in for connecting to something slow, or warming a cache, before the instance may be used
        await Task.Delay(options.LoadMilliseconds, cancellationToken);

        if (options.Source == "fail")
        {
            throw new InvalidOperationException($"Could not load the catalog from '{options.Source}'.");
        }

        return new Catalog(options, [$"{options.Source}/apples", $"{options.Source}/pears"]);
    }
}

public sealed class RootServices(IServiceProvider provider)
{
    public IServiceProvider Provider { get; } = provider;
}

// ---------------------------------------------------------------------------------------------------------------------
// A type from another library: HttpClient has no interface to mark and can't be changed.  [ConfigurationScopedProxy<T>]
// on a partial class generates a wrapper forwarding HttpClient's public members, which is injected in its place.  A
// change to Showcase:Http builds a new HttpClient; the old one is disposed once no request is using it.
// ---------------------------------------------------------------------------------------------------------------------

public sealed record HttpApiOptions
{
    public string BaseAddress { get; set; } = "";
    public int TimeoutSeconds { get; set; }
}

[ConfigurationScopedProxy<HttpClient>]
public partial class ShowcaseHttpClient;
