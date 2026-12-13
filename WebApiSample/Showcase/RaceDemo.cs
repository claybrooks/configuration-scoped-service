using Microsoft.Extensions.Options;

namespace WebApiSample.Showcase;

// ---------------------------------------------------------------------------------------------------------------------
// The race this library exists to remove.  Two implementations of the same service: one written the common way, a
// singleton that follows IOptionsMonitor.OnChange, and one registered as configuration scoped.  Callers do the right
// thing (check the flag, then use the feature), but only one of the two survives a change between those two calls.
// ---------------------------------------------------------------------------------------------------------------------

public sealed record FeatureOptions
{
    public bool Enabled { get; set; }
}

public interface IFeatureService
{
    bool IsEnabled();

    string UseFeature();
}

public sealed class OptionsMonitorFeatureService : IFeatureService
{
    private FeatureOptions _options;

    public OptionsMonitorFeatureService(IOptionsMonitor<FeatureOptions> monitor)
    {
        _options = monitor.CurrentValue;
        monitor.OnChange(o => _options = o);
    }

    public bool IsEnabled() => _options.Enabled;

    public string UseFeature() => _options.Enabled
        ? "Feature used"
        : throw new InvalidOperationException("The feature is disabled. The caller checked IsEnabled() first, but the configuration changed in between.");
}

public sealed class ConfigurationScopedFeatureService(FeatureOptions options) : IFeatureService
{
    public bool IsEnabled() => options.Enabled;

    public string UseFeature() => options.Enabled
        ? "Feature used"
        : throw new InvalidOperationException("The feature is disabled.");
}
