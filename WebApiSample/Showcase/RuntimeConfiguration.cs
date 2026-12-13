using Microsoft.Extensions.Configuration;

namespace WebApiSample.Showcase;

public sealed class RuntimeConfiguration
{
    private readonly RuntimeConfigurationProvider _provider;

    internal RuntimeConfiguration(RuntimeConfigurationProvider provider)
    {
        _provider = provider;
    }

    public IReadOnlyDictionary<string, string?> Overrides => _provider.Snapshot();

    public void Set(string key, string? value) => _provider.Apply(data => data[key] = value);

    public void Clear(params string[] keys) => _provider.Apply(data =>
    {
        foreach (var key in keys)
        {
            data.Remove(key);
        }
    });

    public void ClearAll() => _provider.Apply(data => data.Clear());
}

internal sealed class RuntimeConfigurationSource : IConfigurationSource
{
    public RuntimeConfigurationProvider Provider { get; } = new();

    public IConfigurationProvider Build(IConfigurationBuilder builder) => Provider;
}

internal sealed class RuntimeConfigurationProvider : ConfigurationProvider
{
    private readonly object _lock = new();

    public IReadOnlyDictionary<string, string?> Snapshot()
    {
        lock (_lock)
        {
            return new Dictionary<string, string?>(Data, StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Apply(Action<IDictionary<string, string?>> change)
    {
        lock (_lock)
        {
            change(Data);
        }

        // Raises the change token, which is what IOptionsMonitor listens to
        OnReload();
    }
}

public static class RuntimeConfigurationExtensions
{
    public static RuntimeConfiguration AddRuntimeConfiguration(this IConfigurationBuilder configuration)
    {
        var source = new RuntimeConfigurationSource();
        configuration.Add(source);
        return new RuntimeConfiguration(source.Provider);
    }
}
