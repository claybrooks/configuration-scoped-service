namespace MBL.ConfigurationScopedService;

public interface IConfigurationScopedServiceDiagnostics
{
    IReadOnlyList<ConfigurationScopedServiceStatus> GetStatuses();

    Task WhenIdleAsync(CancellationToken cancellationToken = default);
}
