namespace MBL.ConfigurationScopedService;

public sealed class ConfigurationScopedServiceUnavailableException : InvalidOperationException
{
    internal ConfigurationScopedServiceUnavailableException(Type serviceType, object? serviceKey, Exception? lastError, DateTimeOffset? nextAttempt)
        : base(DoBuildMessage(serviceType, serviceKey, lastError, nextAttempt), lastError)
    {
        ServiceType = serviceType;
        ServiceKey = serviceKey;
    }

    public Type ServiceType { get; }

    public object? ServiceKey { get; }

    private static string DoBuildMessage(Type serviceType, object? serviceKey, Exception? lastError, DateTimeOffset? nextAttempt)
    {
        var name = serviceKey is null ? serviceType.Name : $"{serviceType.Name} ['{serviceKey}']";
        var reason = lastError is null ? "" : $" The last build failed: {lastError.Message}";
        var retry = nextAttempt is { } at ? $" The next attempt is at {at:O}." : "";
        return $"Configuration scoped {name} is unavailable: no instance could be built.{reason}{retry}";
    }
}
