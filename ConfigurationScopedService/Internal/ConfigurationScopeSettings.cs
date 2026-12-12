namespace MBL.ConfigurationScopedService.Internal;

internal sealed class ConfigurationScopeSettings
{
    public static readonly TimeSpan DefaultRetryInitialDelay = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan DefaultRetryMaxDelay = TimeSpan.FromMinutes(1);

    public bool ThrowOnUndisposedScopes { get; set; }
    public TimeSpan? WarnTime { get; set; }
    public TimeSpan? DrainTimeout { get; set; }
    public TimeSpan? Debounce { get; set; }
    public bool RetryFailedRebuilds { get; set; }
    public TimeSpan RetryInitialDelay { get; set; } = DefaultRetryInitialDelay;
    public TimeSpan RetryMaxDelay { get; set; } = DefaultRetryMaxDelay;
    public int? MaxLiveInstances { get; set; }
    public bool DirectInjection { get; set; } = true;
    public bool ValidateOnStart { get; set; }
    public Action<IServiceProvider, object, object>? OnSwapped { get; set; }

    // 1x, 2x, 4x, ... the initial delay, capped
    public TimeSpan GetRetryDelay(int consecutiveFailures) =>
        TimeSpan.FromTicks((long)Math.Min(RetryInitialDelay.Ticks * Math.Pow(2, Math.Min(Math.Max(consecutiveFailures - 1, 0), 30)), RetryMaxDelay.Ticks));
}
