using System.Collections.Concurrent;
using MBL.ConfigurationScopedService;
using MBL.ConfigurationScopedService.Internal;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace ConfigurationScopedService.Tests;

public sealed record TestOptions
{
    public int Value { get; set; }
}

public interface ITestService
{
    int Value { get; }
}

public sealed class TestService : ITestService
{
    public TestService(TestOptions options) => Value = options.Value;
    public int Value { get; }
}

public sealed class DisposableTestService : ITestService, IDisposable
{
    private readonly Action? _onDispose;

    public DisposableTestService(TestOptions options, Action? onDispose = null)
    {
        Value = options.Value;
        _onDispose = onDispose;
    }

    public int Value { get; }
    public bool IsDisposed { get; private set; }

    public void Dispose()
    {
        _onDispose?.Invoke();
        IsDisposed = true;
    }
}

internal sealed class TestHost : IAsyncDisposable
{
    public static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    public TestHost(Action<IServiceCollection> configure, int initialValue = 1, bool validateScopes = true, Dictionary<string, string?>? extraConfig = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["Test:Value"] = initialValue.ToString(),
            ["Named:Value"] = "10",
        };

        foreach (var (key, value) in extraConfig ?? [])
        {
            values[key] = value;
        }

        Config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(Logs).SetMinimumLevel(LogLevel.Debug));
        services.AddSingleton<TimeProvider>(Time);
        services.Configure<TestOptions>(Config.GetSection("Test"));
        services.Configure<TestOptions>("Named", Config.GetSection("Named"));
        configure(services);

        Provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validateScopes, ValidateOnBuild = validateScopes });
    }

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    public ListLoggerProvider Logs { get; } = new();

    public IConfigurationRoot Config { get; }

    public ServiceProvider Provider { get; }

    public IServiceScopeFactory<T> Factory<T>() =>
        Provider.GetRequiredService<IServiceScopeFactory<T>>();

    public IServiceScopeFactory<T> Factory<T>(object key) =>
        Provider.GetRequiredKeyedService<IServiceScopeFactory<T>>(key);

    public void Set(int value, string section = "Test")
    {
        Config[$"{section}:Value"] = value.ToString();
        Config.Reload();
    }

    public Task IdleAsync<T>() => ((IConfigurationScopedManager)Factory<T>()).WhenIdleAsync().WaitAsync(HangGuard);

    public async Task SetAndSettleAsync<T>(int value)
    {
        Set(value);
        await IdleAsync<T>();
    }

    public async Task AdvanceAsync<T>(TimeSpan by)
    {
        await IdleAsync<T>();
        Time.Advance(by);
        await IdleAsync<T>();
    }

    public int Current<T>() where T : class
    {
        using var scope = Factory<T>().Create();
        return scope.Service switch
        {
            ITestService s => s.Value,
            IVersioned v => v.Version,
            IAsyncOnlyClient a => a.Version,
            VendorClient v => v.Version,
            _ => throw new InvalidOperationException("Unsupported service"),
        };
    }

    public ConfigurationScopedServiceStatus Status<T>() => ((IConfigurationScopedManager)Factory<T>()).GetStatus();

    public ValueTask DisposeAsync() => Provider.DisposeAsync();
}

internal sealed class ListLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

    public IEnumerable<string> At(LogLevel level) => Entries.Where(e => e.Level == level).Select(e => e.Message);

    public ILogger CreateLogger(string categoryName) => new ListLogger(this);

    public void Dispose()
    {
    }

    private sealed class ListLogger(ListLoggerProvider provider) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            provider.Entries.Enqueue((logLevel, formatter(state, exception)));
    }
}
