namespace MBL.ConfigurationScopedService.Internal;

internal sealed class ConfigurationScopedRegistration(bool validateOnStart, Func<IServiceProvider, IConfigurationScopedManager> resolve)
{
    public bool ValidateOnStart { get; } = validateOnStart;

    public Func<IServiceProvider, IConfigurationScopedManager> Resolve { get; } = resolve;
}
