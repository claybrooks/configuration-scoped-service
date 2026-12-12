namespace MBL.ConfigurationScopedService;

public enum ConfigurationScopedServiceState
{
    Starting,

    Healthy,

    Degraded,

    Draining,

    Unavailable,

    Stopped,
}
