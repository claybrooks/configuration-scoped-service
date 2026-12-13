namespace MBL.ConfigurationScopedService;

public sealed class ConfigurationScopedServiceStatus
{
    internal ConfigurationScopedServiceStatus(
        Type serviceType,
        object? serviceKey,
        string options,
        ConfigurationScopedServiceState state,
        int? currentVersion,
        DateTimeOffset? currentSince,
        bool changePending,
        int liveInstances,
        Exception? lastError,
        DateTimeOffset? lastErrorAt,
        string? detail)
    {
        ServiceType = serviceType;
        ServiceKey = serviceKey;
        Options = options;
        State = state;
        CurrentVersion = currentVersion;
        CurrentSince = currentSince;
        ChangePending = changePending;
        LiveInstances = liveInstances;
        LastError = lastError;
        LastErrorAt = lastErrorAt;
        Detail = detail;
    }

    public Type ServiceType { get; }

    public object? ServiceKey { get; }

    public string Options { get; }

    public ConfigurationScopedServiceState State { get; }

    public int? CurrentVersion { get; }

    public DateTimeOffset? CurrentSince { get; }

    public bool ChangePending { get; }

    public int LiveInstances { get; }

    public Exception? LastError { get; }

    public DateTimeOffset? LastErrorAt { get; }

    public string? Detail { get; }

    public override string ToString() =>
        $"{ServiceType.Name}{(ServiceKey is null ? "" : $" [{ServiceKey}]")}: {State}" +
        (CurrentVersion is { } version ? $", v{version}" : "") +
        $", {LiveInstances} live" +
        (Detail is null ? "" : $". {Detail}");
}
