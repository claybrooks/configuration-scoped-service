namespace MBL.ConfigurationScopedService.Internal;

internal interface IConfigurationScopedManager
{
    ConfigurationScopedServiceStatus GetStatus();

    int LiveInstances { get; }

    KeyValuePair<string, object?>[] MetricTags { get; }

    Task WaitUntilReadyAsync(CancellationToken cancellationToken);

    Task WhenIdleAsync();
}
