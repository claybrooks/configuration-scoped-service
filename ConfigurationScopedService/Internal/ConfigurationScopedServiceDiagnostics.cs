namespace MBL.ConfigurationScopedService.Internal;

internal sealed class ConfigurationScopedServiceDiagnostics(IServiceProvider root, IEnumerable<ConfigurationScopedRegistration> registrations) : IConfigurationScopedServiceDiagnostics
{
    public IServiceProvider Root { get; } = root;

    public IReadOnlyList<ConfigurationScopedServiceStatus> GetStatuses() =>
        registrations.Select(r => r.Resolve(Root).GetStatus()).ToList();

    public Task WhenIdleAsync(CancellationToken cancellationToken = default) =>
        Task.WhenAll(registrations.Select(r => r.Resolve(Root).WhenIdleAsync())).WaitWithCancellationAsync(cancellationToken);
}
