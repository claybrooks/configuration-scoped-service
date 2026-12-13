using MBL.ConfigurationScopedService.Internal;

namespace MBL.ConfigurationScopedService;

public abstract class ConfigurationScopedServiceBuilderBase<TBuilder, TOptions, TService>
    where TBuilder : ConfigurationScopedServiceBuilderBase<TBuilder, TOptions, TService>
    where TService : class
{
    public const int NoInstanceLimit = 0;

    internal ConfigurationScopeSettings Settings { get; } = new();

    internal Func<IServiceProvider, object?, TOptions, CancellationToken, ValueTask<TService>>? Factory { get; private set; }

    private protected ConfigurationScopedServiceBuilderBase()
    {
    }

    private TBuilder Self => (TBuilder)this;

    public TBuilder UseFactory(Func<IServiceProvider, TOptions, TService> factory)
    {
        if (factory is null) throw new ArgumentNullException(nameof(factory));
        return DoSetFactory((sp, _, options, _) => new ValueTask<TService>(factory(sp, options)));
    }

    public TBuilder UseFactory(Func<IServiceProvider, object?, TOptions, TService> factory)
    {
        if (factory is null) throw new ArgumentNullException(nameof(factory));
        return DoSetFactory((sp, key, options, _) => new ValueTask<TService>(factory(sp, key, options)));
    }

    public TBuilder UseAsyncFactory(Func<IServiceProvider, TOptions, CancellationToken, Task<TService>> factory)
    {
        if (factory is null) throw new ArgumentNullException(nameof(factory));
        return DoSetFactory((sp, _, options, ct) => new ValueTask<TService>(factory(sp, options, ct)));
    }

    public TBuilder UseAsyncFactory(Func<IServiceProvider, object?, TOptions, CancellationToken, Task<TService>> factory)
    {
        if (factory is null) throw new ArgumentNullException(nameof(factory));
        return DoSetFactory((sp, key, options, ct) => new ValueTask<TService>(factory(sp, key, options, ct)));
    }

    public TBuilder OnSwapped(Action<IServiceProvider, TOptions, TService> callback)
    {
        if (callback is null) throw new ArgumentNullException(nameof(callback));
        Settings.OnSwapped = (sp, options, service) => callback(sp, (TOptions)options, (TService)service);
        return Self;
    }

    public TBuilder DrainBeforeSwap(TimeSpan drainTimeout)
    {
        Settings.DrainTimeout = DoRequirePositive(drainTimeout, nameof(drainTimeout));
        return Self;
    }

    public TBuilder DebounceChanges(TimeSpan quietPeriod)
    {
        Settings.Debounce = DoRequirePositive(quietPeriod, nameof(quietPeriod));
        return Self;
    }

    public TBuilder WarnWhenPhaseOutExceeds(TimeSpan threshold)
    {
        Settings.WarnTime = DoRequirePositive(threshold, nameof(threshold));
        return Self;
    }

    public TBuilder RetryFailedRebuilds(TimeSpan? initialDelay = null, TimeSpan? maxDelay = null)
    {
        var initial = DoRequirePositive(initialDelay ?? ConfigurationScopeSettings.DefaultRetryInitialDelay, nameof(initialDelay));
        var max = maxDelay ?? (ConfigurationScopeSettings.DefaultRetryMaxDelay > initial ? ConfigurationScopeSettings.DefaultRetryMaxDelay : initial);
        if (max < initial) throw new ArgumentOutOfRangeException(nameof(maxDelay), "Maximum delay must be at least the initial delay.");

        Settings.RetryFailedRebuilds = true;
        Settings.RetryInitialDelay = initial;
        Settings.RetryMaxDelay = max;
        return Self;
    }

    public TBuilder MaxLiveInstances(int limit)
    {
        if (limit != NoInstanceLimit && limit < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), limit,
                "The limit counts the current instance and the new one, so it must be at least 2. Use DrainBeforeSwap for at most one instance, or 0 for no limit.");
        }

        Settings.MaxLiveInstances = limit == NoInstanceLimit ? null : limit;
        return Self;
    }

    public TBuilder ValidateOnStart()
    {
        Settings.ValidateOnStart = true;
        return Self;
    }

    public TBuilder ScopeFactoryOnly()
    {
        Settings.DirectInjection = false;
        return Self;
    }

    public TBuilder ThrowOnUndisposedScopes(bool enabled = true)
    {
        Settings.ThrowOnUndisposedScopes = enabled;
        return Self;
    }

    private TBuilder DoSetFactory(Func<IServiceProvider, object?, TOptions, CancellationToken, ValueTask<TService>> factory)
    {
        Factory = factory;
        return Self;
    }

    private static TimeSpan DoRequirePositive(TimeSpan value, string name) =>
        value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(name, value, $"{name} must be positive.");
}
