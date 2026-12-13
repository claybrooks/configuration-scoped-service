namespace MBL.ConfigurationScopedService;

public sealed class ConfigurationScopedServiceBuilder<TOptions, TImplementation>
    : ConfigurationScopedServiceBuilderBase<ConfigurationScopedServiceBuilder<TOptions, TImplementation>, TOptions, TImplementation>
    where TOptions : class
    where TImplementation : class
{
    internal string? OptionsName { get; private set; }

    internal ConfigurationScopedServiceBuilder()
    {
    }

    public ConfigurationScopedServiceBuilder<TOptions, TImplementation> WithOptionsName(string optionsName)
    {
        OptionsName = optionsName ?? throw new ArgumentNullException(nameof(optionsName));
        return this;
    }
}
