using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace MBL.ConfigurationScopedService.Internal;

internal static class Metrics
{
    private static readonly Meter Meter = new(ConfigurationScopedServiceMetrics.MeterName, PackageVersion.Value);

    private static readonly ConcurrentDictionary<IConfigurationScopedManager, byte> Managers = new();

    public static readonly Counter<long> Builds = Meter.CreateCounter<long>(
        ConfigurationScopedServiceMetrics.Builds, "{instance}", "Configuration scoped service instances built.");

    public static readonly Counter<long> DrainsAbandoned = Meter.CreateCounter<long>(
        ConfigurationScopedServiceMetrics.DrainsAbandoned, "{swap}", "DrainBeforeSwap swaps abandoned because the old instance was not released in time.");

    public static readonly Histogram<double> WaitDuration = Meter.CreateHistogram<double>(
        ConfigurationScopedServiceMetrics.WaitDuration, "s", "How long callers waited for a configuration scoped service instance.");

    static Metrics()
    {
        Meter.CreateObservableGauge(
            ConfigurationScopedServiceMetrics.LiveInstances,
            () => Managers.Keys.Select(m => new Measurement<int>(m.LiveInstances, m.MetricTags)),
            "{instance}",
            "Configuration scoped service instances not yet disposed.");
    }

    public static KeyValuePair<string, object?>[] CreateTags(Type serviceType, object? serviceKey) =>
        serviceKey is null
            ? [new KeyValuePair<string, object?>("service.type", serviceType.Name)]
            : [new KeyValuePair<string, object?>("service.type", serviceType.Name), new KeyValuePair<string, object?>("service.key", serviceKey.ToString())];

    public static void Track(IConfigurationScopedManager manager) => Managers.TryAdd(manager, 0);

    public static void Untrack(IConfigurationScopedManager manager) => Managers.TryRemove(manager, out _);
}
