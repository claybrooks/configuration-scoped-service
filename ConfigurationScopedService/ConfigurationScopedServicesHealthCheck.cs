using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace MBL.ConfigurationScopedService;

public sealed class ConfigurationScopedServicesHealthCheck : IHealthCheck
{
    private readonly IConfigurationScopedServiceDiagnostics _diagnostics;

    public ConfigurationScopedServicesHealthCheck(IConfigurationScopedServiceDiagnostics diagnostics)
    {
        _diagnostics = diagnostics;
    }

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var statuses = _diagnostics.GetStatuses();
        var data = new Dictionary<string, object>();
        var problems = new List<string>();
        var worst = HealthStatus.Healthy;
        Exception? exception = null;

        foreach (var status in statuses)
        {
            var name = status.ServiceKey is null ? status.ServiceType.Name : $"{status.ServiceType.Name}[{status.ServiceKey}]";
            data[name] = status.State.ToString();

            var health = status.State switch
            {
                ConfigurationScopedServiceState.Unavailable => HealthStatus.Unhealthy,
                ConfigurationScopedServiceState.Degraded or ConfigurationScopedServiceState.Starting => HealthStatus.Degraded,
                _ => HealthStatus.Healthy,
            };

            if (health == HealthStatus.Healthy)
            {
                continue;
            }

            problems.Add(status.ToString());
            exception ??= status.LastError;

            if (health < worst)
            {
                worst = health;
            }
        }

        var description = problems.Count == 0
            ? $"{statuses.Count} configuration scoped service(s) healthy"
            : string.Join("; ", problems);

        return Task.FromResult(new HealthCheckResult(worst, description, exception, data));
    }
}
