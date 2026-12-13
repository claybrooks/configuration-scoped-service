using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace MBL.ConfigurationScopedService.Internal;

internal sealed class ConfigurationScopedServiceManager<TOptions, TService> : IServiceScopeFactory<TService>, IConfigurationScopedManager, IAsyncDisposable, IDisposable
    where TOptions : class
    where TService : class
{
    private enum Phase
    {
        Starting,
        Available,
        Draining,
        Unavailable,
        Disposed,
    }

    private readonly object _lock = new();
    private readonly string _serviceName;
    private readonly object? _serviceKey;
    private readonly string _optionsDescription;
    private readonly ConfigurationScopeSettings _settings;
    private readonly Func<TOptions, CancellationToken, ValueTask<TService>> _create;
    private readonly IServiceProvider _factoryServices;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ITimer _timer;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Action _unsubscribe;

    private static readonly TimeSpan BlockingWarningThreshold = TimeSpan.FromMilliseconds(500);
    private int _warnedBlocking;

    // Guarded by _lock
    private Phase _phase = Phase.Starting;
    private Instance? _current;
    private Instance? _draining;
    private DateTimeOffset _drainDeadline;
    private readonly List<Instance> _retired = [];
    private readonly HashSet<Task> _disposals = [];
    private TOptions? _pending;
    private DateTimeOffset _lastChangeAt;
    private DateTimeOffset _notBefore = DateTimeOffset.MinValue;
    private bool _backingOff;
    private TOptions? _lastGood;
    private int _consecutiveFailures;
    private Exception? _lastError;
    private DateTimeOffset? _lastErrorAt;
    private bool _degraded;
    private string? _detail;
    private bool _waitingForCapLogged;
    private int _lastVersion;
    private TaskCompletionSource<bool> _stateChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _workRequested;
    private bool _pumpRunning;
    private Task _pumpTask = Task.CompletedTask;

    private int _disposed;

    public ConfigurationScopedServiceManager(
        string optionsDescription,
        object? serviceKey,
        ConfigurationScopeSettings settings,
        Func<Action<TOptions>, Action> subscribe,
        Func<TOptions, CancellationToken, ValueTask<TService>> create,
        IServiceProvider factoryServices,
        TimeProvider time,
        ILogger logger)
    {
        _serviceName = typeof(TService).Name;
        _serviceKey = serviceKey;
        _optionsDescription = optionsDescription;
        _settings = settings;
        _create = create;
        _factoryServices = factoryServices;
        _time = time;
        _logger = logger;

        MetricTags = Metrics.CreateTags(typeof(TService), serviceKey);
        _timer = time.CreateTimer(static state => (state as ConfigurationScopedServiceManager<TOptions, TService>)?.DoSchedule(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        Metrics.Track(this);

        // Delivers the current options straight away, which builds the first instance in the background; callers wait for it
        _unsubscribe = subscribe(ConsumeChange);
    }

    public KeyValuePair<string, object?>[] MetricTags { get; }

    private void ConsumeChange(TOptions options)
    {
        lock (_lock)
        {
            if (_phase == Phase.Disposed)
            {
                return;
            }

            _pending = options;
            _lastChangeAt = _time.GetUtcNow();

            // A new configuration may fix whatever failed, so try it straight away
            if (_backingOff)
            {
                _backingOff = false;
                _notBefore = DateTimeOffset.MinValue;
            }
        }

        DoSchedule();
    }

    public async Task<IServiceScope<TService>> CreateAsync(CancellationToken cancellationToken = default)
    {
        long wait_started = 0;

        while (true)
        {
            Task wait;

            lock (_lock)
            {
                if (DoTryAcquire(out wait) is { } scope)
                {
                    DoFinishWait(wait_started, waitedFor: null);
                    return scope;
                }
            }

            if (wait_started == 0)
            {
                wait_started = Stopwatch.GetTimestamp();
            }

            await wait.WaitWithCancellationAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public IServiceScope<TService> Create(CancellationToken cancellationToken = default)
    {
        long wait_started = 0;
        var waited_for = Phase.Starting;

        while (true)
        {
            Task wait;

            lock (_lock)
            {
                if (DoTryAcquire(out wait) is { } scope)
                {
                    DoFinishWait(wait_started, waited_for);
                    return scope;
                }

                waited_for = _phase;
            }

            if (wait_started == 0)
            {
                wait_started = Stopwatch.GetTimestamp();
            }

            wait.Wait(cancellationToken);
        }
    }

    // Under _lock
    private Scope? DoTryAcquire(out Task wait)
    {
        wait = Task.CompletedTask;

        switch (_phase)
        {
            case Phase.Available:
                var current = DoRequireCurrent();
                current.References++;
                return new Scope(this, current);

            case Phase.Unavailable:
                throw new ConfigurationScopedServiceUnavailableException(typeof(TService), _serviceKey, _lastError, _notBefore);

            case Phase.Disposed:
                throw new ObjectDisposedException(GetType().Name);

            default:
                // Starting or draining
                wait = _stateChanged.Task;
                return null;
        }
    }

    // Under _lock
    private Instance DoRequireCurrent() =>
        _current ?? throw new InvalidOperationException($"Internal error: {_serviceName} is {_phase} but has no current instance.");

    // Records how long a caller waited, and warns once when a synchronous caller blocked a thread for long
    private void DoFinishWait(long waitStarted, Phase? waitedFor)
    {
        if (waitStarted == 0)
        {
            return;
        }

        var elapsed = TimeSpan.FromSeconds((Stopwatch.GetTimestamp() - waitStarted) / (double)Stopwatch.Frequency);
        Metrics.WaitDuration.Record(elapsed.TotalSeconds, MetricTags);

        if (waitedFor is null || elapsed < BlockingWarningThreshold || Interlocked.Exchange(ref _warnedBlocking, 1) != 0)
        {
            return;
        }

        _logger.LogWarning(
            "Resolving {ServiceType} synchronously blocked a thread for {Elapsed} while {Reason}. Under load, blocked threads can starve the thread pool. " +
            "Use IServiceScopeFactory<{ServiceType}>.CreateAsync, or the async members of its generated proxy, which wait without blocking. Logged once.",
            _serviceName,
            elapsed,
            waitedFor == Phase.Draining ? "DrainBeforeSwap waited for open scopes to release the previous instance" : "the first instance was being built",
            _serviceName);
    }

    private void DoRelease(Instance instance)
    {
        lock (_lock)
        {
            instance.References--;

            if (instance.References == 0 && instance.Retired)
            {
                DoStartDisposal(instance);
            }
        }
    }

    private void DoSchedule()
    {
        lock (_lock)
        {
            _workRequested = true;

            if (_pumpRunning || _phase == Phase.Disposed)
            {
                return;
            }

            _pumpRunning = true;
            _pumpTask = Task.Run(DoPumpAsync);
        }
    }

    private async Task DoPumpAsync()
    {
        while (true)
        {
            lock (_lock)
            {
                if (!_workRequested || _phase == Phase.Disposed)
                {
                    _pumpRunning = false;
                    return;
                }

                _workRequested = false;
            }

            try
            {
                while (await DoProcessAsync().ConfigureAwait(false))
                {
                }

                DoUpdateTimer();
            }
            catch (Exception ex)
            {
                // Never let a single failure stop reload processing for the rest of the application's lifetime
                _logger.LogError(ex, "Unhandled error while managing {ServiceType} bound to {Options}", _serviceName, _optionsDescription);
            }
        }
    }

    private async Task<bool> DoProcessAsync()
    {
        var now = _time.GetUtcNow();
        TOptions target;
        TOptions? fallback = null;
        bool overlap;

        DoWarnAboutLingeringInstances(now);

        lock (_lock)
        {
            switch (_phase)
            {
                case Phase.Disposed:
                    return false;

                case Phase.Starting:
                case Phase.Unavailable:
                    if (now < _notBefore)
                    {
                        return false;
                    }

                    // Starting has the initial options pending; unavailable has a change pending or a configuration that worked
                    if ((_pending ?? _lastGood) is not { } options)
                    {
                        return false;
                    }

                    target = options;
                    fallback = _lastGood;
                    overlap = false;
                    break;

                case Phase.Draining:
                    var draining = _draining ?? throw new InvalidOperationException($"Internal error: {_serviceName} is draining but has no draining instance.");
                    if (draining.Disposed)
                    {
                        // The drained instance is gone; build the change, or rebuild what was drained if the change was reverted
                        target = _pending ?? draining.Options;
                        fallback = _lastGood;
                        overlap = false;
                        break;
                    }

                    if (draining.References > 0 && now >= _drainDeadline && _settings.DrainTimeout is { } retry_after)
                    {
                        DoAbandonDrain(now, draining, retry_after);
                        return true;
                    }

                    return false;

                default:
                    if (_pending is null || now < _notBefore || now < _lastChangeAt + (_settings.Debounce ?? TimeSpan.Zero))
                    {
                        return false;
                    }

                    if (_pending.Equals(DoRequireCurrent().Options))
                    {
                        // Unchanged, or reverted to what is already live
                        _pending = null;
                        DoClearProblems();
                        return true;
                    }

                    if (!DoIsWithinInstanceLimit())
                    {
                        return false;
                    }

                    if (_consecutiveFailures > 0 && _backingOff)
                    {
                        _logger.LogInformation("Retrying the rebuild of {ServiceType} from {Options} (attempt {Attempt})", _serviceName, _optionsDescription, _consecutiveFailures + 1);
                    }
                    else
                    {
                        _logger.LogInformation("Configuration change detected in {Options}; rebuilding {ServiceType}", _optionsDescription, _serviceName);
                    }

                    if (_settings.DrainTimeout is { } drain_timeout)
                    {
                        DoStartDrain(now, drain_timeout);
                        return true;
                    }

                    target = _pending;
                    overlap = true;
                    break;
            }
        }

        var (instance, error) = await DoBuildAsync(target).ConfigureAwait(false);
        var built_from = target;

        // A drained or unavailable service has nothing to fall back on, so rebuild from the last configuration that worked
        if (instance is null && !overlap && fallback is not null && !ReferenceEquals(fallback, target))
        {
            (instance, _) = await DoBuildAsync(fallback).ConfigureAwait(false);
            built_from = fallback;

            if (instance is not null)
            {
                _logger.LogWarning("Rebuilt {ServiceType} from the last configuration of {Options} that worked", _serviceName, _optionsDescription);
            }
        }

        now = _time.GetUtcNow();
        Instance? published = null;

        lock (_lock)
        {
            if (_phase == Phase.Disposed)
            {
                if (instance is not null)
                {
                    instance.Retired = true;
                    DoStartDisposal(instance);
                }

                return false;
            }

            if (error is not null)
            {
                DoRecordFailure(error, now, target);
            }

            if (instance is null)
            {
                if (!overlap)
                {
                    // Nothing to serve.  Callers get an exception instead of waiting, and the build is retried.
                    _phase = Phase.Unavailable;
                    _detail = $"No instance could be built; retrying at {_notBefore:O}.";
                    DoSignalStateChanged();
                }

                return true;
            }

            published = DoPublish(instance, built_from, ReferenceEquals(built_from, target), now);
        }

        DoNotifySwapped(published);
        return true;
    }

    // Under _lock
    private bool DoIsWithinInstanceLimit()
    {
        if (_settings.MaxLiveInstances is not { } max)
        {
            return true;
        }

        // The current instance, every phased out one not yet disposed, and the new one
        var after_swap = 1 + _retired.Count + 1;

        if (after_swap <= max)
        {
            _waitingForCapLogged = false;
            return true;
        }

        _detail = $"A configuration change is waiting: {_retired.Count + 1} instance(s) are still alive and the limit is {max}.";

        if (!_waitingForCapLogged)
        {
            _waitingForCapLogged = true;
            _logger.LogWarning("Configuration change to {Options} is waiting: {Live} instance(s) of {ServiceType} are still alive and the limit is {Max}. It will be applied once older instances are released.",
                _optionsDescription, _retired.Count + 1, _serviceName, max);
        }

        return false;
    }

    // Under _lock
    private void DoStartDrain(DateTimeOffset now, TimeSpan drainTimeout)
    {
        var old = DoRequireCurrent();
        _current = null;
        _draining = old;
        _drainDeadline = now + drainTimeout;
        _phase = Phase.Draining;

        old.Retired = true;

        if (old.References == 0)
        {
            DoStartDisposal(old);
        }
    }

    // Under _lock
    private void DoAbandonDrain(DateTimeOffset now, Instance old, TimeSpan retryAfter)
    {
        // Put the old instance back into service rather than stall callers any longer
        old.Retired = false;
        _draining = null;
        _current = old;
        _phase = Phase.Available;

        // Try again later, unless a newer change arrives first (it replaces this one, but still waits)
        _notBefore = now + retryAfter;
        _backingOff = false;
        _degraded = true;
        _detail = $"Open scopes did not release the current instance within {_settings.DrainTimeout}; the change will be retried at {_notBefore:O}.";

        DoSignalStateChanged();
        Metrics.DrainsAbandoned.Add(1, MetricTags);

        _logger.LogWarning("Open scopes did not release the current {ServiceType} within {DrainTimeout}. The change to {Options} was not applied; it will be retried after {DrainTimeout}.",
            _serviceName, _settings.DrainTimeout, _optionsDescription, _settings.DrainTimeout);
    }

    // Under _lock
    private void DoRecordFailure(Exception error, DateTimeOffset now, TOptions target)
    {
        _consecutiveFailures++;
        _lastError = error;
        _lastErrorAt = now;
        _degraded = true;

        // A newer configuration arrived while this one was building.  It may fix the problem, so it is tried straight
        // away rather than after this failure's backoff.
        if (_pending is not null && !ReferenceEquals(_pending, target))
        {
            _notBefore = DateTimeOffset.MinValue;
            _backingOff = false;
            _detail = "The last rebuild failed; a newer configuration is being tried.";
            return;
        }

        // An instance is still being served only in overlap mode (Available).  Without retries the failed change is dropped
        // and the next change is waited for; with nothing to serve, retrying is not optional.
        if (_phase == Phase.Available && !_settings.RetryFailedRebuilds)
        {
            if (ReferenceEquals(_pending, target))
            {
                _pending = null;
            }

            _detail = "The last rebuild failed; serving the previous configuration until the configuration changes again.";
            return;
        }

        _notBefore = now + _settings.GetRetryDelay(_consecutiveFailures);
        _backingOff = true;
        _detail = $"The last rebuild failed; retrying at {_notBefore:O}.";
    }

    // Under _lock
    private void DoClearProblems()
    {
        _consecutiveFailures = 0;
        _lastError = null;
        _lastErrorAt = null;
        _degraded = false;
        _detail = null;
        _notBefore = DateTimeOffset.MinValue;
        _backingOff = false;
    }

    // Under _lock
    private Instance DoPublish(Instance instance, TOptions options, bool isTarget, DateTimeOffset now)
    {
        var previous = _current;

        instance.Since = now;
        _current = instance;
        _draining = null;
        _lastGood = options;
        _phase = Phase.Available;

        if (previous is not null)
        {
            previous.Retired = true;
            previous.RetiredAt = now;

            if (previous.References == 0)
            {
                DoStartDisposal(previous);
            }
            else
            {
                _retired.Add(previous);
            }
        }

        if (isTarget)
        {
            // A newer change may have arrived while building; keep it for the next pass
            if (ReferenceEquals(_pending, options))
            {
                _pending = null;
            }

            DoClearProblems();
        }
        else
        {
            // Built from the fallback.  The change that failed stays pending only if failures are retried.
            if (!_settings.RetryFailedRebuilds)
            {
                _pending = null;
            }

            _detail = _settings.RetryFailedRebuilds
                ? $"The latest configuration failed to build; serving the last configuration that worked and retrying at {_notBefore:O}."
                : "The latest configuration failed to build; serving the last configuration that worked until the configuration changes again.";
        }

        DoSignalStateChanged();
        return instance;
    }

    private async Task<(Instance? Instance, Exception? Error)> DoBuildAsync(TOptions options)
    {
        int version;

        lock (_lock)
        {
            version = ++_lastVersion;
        }

        try
        {
            var service = await _create(options, _stopping.Token).ConfigureAwait(false)
                          ?? throw new InvalidOperationException($"The factory for {_serviceName} returned null.");

            Metrics.Builds.Add(1, DoTagsWith("result", "success"));
            _logger.LogDebug("Built {ServiceType} v{Version} from {Options}", _serviceName, version, _optionsDescription);

            return (new Instance(service, options, version), null);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            return (null, null);
        }
        catch (Exception ex)
        {
            Metrics.Builds.Add(1, DoTagsWith("result", "failure"));
            _logger.LogError(ex, "Error creating {ServiceType} from {Options}", _serviceName, _optionsDescription);
            return (null, ex);
        }
    }

    private void DoNotifySwapped(Instance instance)
    {
        if (_settings.OnSwapped is not { } callback)
        {
            return;
        }

        try
        {
            callback(_factoryServices, instance.Options, instance.Service);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OnSwapped callback for {ServiceType} threw", _serviceName);
        }
    }

    private void DoWarnAboutLingeringInstances(DateTimeOffset now)
    {
        if (_settings.WarnTime is not { } warn_time)
        {
            return;
        }

        var lingering = 0;

        lock (_lock)
        {
            foreach (var instance in _retired)
            {
                if (!instance.WarnedLingering && instance.References > 0 && now - instance.RetiredAt >= warn_time)
                {
                    instance.WarnedLingering = true;
                    lingering++;
                }
            }
        }

        for (var i = 0; i < lingering; i++)
        {
            _logger.LogWarning("A phased out {ServiceType} has still been referenced by an open scope for longer than {WarnTime}. Check for long running or undisposed configuration scopes.", _serviceName, warn_time);
        }
    }

    private void DoUpdateTimer()
    {
        var now = _time.GetUtcNow();
        DateTimeOffset? next = null;

        void Consider(DateTimeOffset at)
        {
            // Only future times: anything already due was handled by the pass that just finished, or is waiting on an event
            if (at > now && (next is null || at < next))
            {
                next = at;
            }
        }

        lock (_lock)
        {
            switch (_phase)
            {
                case Phase.Disposed:
                    return;

                case Phase.Starting:
                case Phase.Unavailable:
                    Consider(_notBefore);
                    break;

                case Phase.Draining:
                    if (_draining is { Disposed: false, References: > 0 })
                    {
                        Consider(_drainDeadline);
                    }
                    break;

                default:
                    if (_pending is not null)
                    {
                        var settled = _lastChangeAt + (_settings.Debounce ?? TimeSpan.Zero);
                        Consider(settled > _notBefore ? settled : _notBefore);
                    }
                    break;
            }

            if (_settings.WarnTime is { } warn_time)
            {
                foreach (var instance in _retired)
                {
                    if (!instance.WarnedLingering && instance.References > 0)
                    {
                        Consider(instance.RetiredAt + warn_time);
                    }
                }
            }

            try
            {
                // Measured from a fresh reading so time spent above doesn't push the deadline back
                var due = next is { } at ? at - _time.GetUtcNow() : Timeout.InfiniteTimeSpan;
                _timer.Change(due < TimeSpan.Zero && due != Timeout.InfiniteTimeSpan ? TimeSpan.Zero : due, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
                // Disposing
            }
        }
    }

    // Under _lock
    private void DoStartDisposal(Instance instance)
    {
        if (instance.Disposal is not null)
        {
            return;
        }

        if (!_retired.Contains(instance) && !ReferenceEquals(instance, _draining))
        {
            _retired.Add(instance);
        }

        instance.Disposal = Task.Run(() => DoDisposeInstanceAsync(instance));
        _disposals.Add(instance.Disposal);
    }

    private async Task DoDisposeInstanceAsync(Instance instance)
    {
        try
        {
            switch (instance.Service)
            {
                case IAsyncDisposable async_disposable:
                    await async_disposable.DisposeAsync().ConfigureAwait(false);
                    break;
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }

            _logger.LogDebug("Disposed {ServiceType} v{Version}", _serviceName, instance.Version);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error disposing phased out {ServiceType} v{Version}", _serviceName, instance.Version);
        }

        lock (_lock)
        {
            instance.Disposed = true;
            _retired.Remove(instance);
            if (instance.Disposal is { } disposal)
            {
                _disposals.Remove(disposal);
            }
        }

        // A drain may be waiting on this, or a change may be waiting for the instance limit
        DoSchedule();
    }

    public int LiveInstances
    {
        get
        {
            lock (_lock)
            {
                return DoCountLive();
            }
        }
    }

    // Under _lock
    private int DoCountLive() => (_current is null ? 0 : 1) + (_draining is { Disposed: false } ? 1 : 0) + _retired.Count;

    public ConfigurationScopedServiceStatus GetStatus()
    {
        lock (_lock)
        {
            var state = _phase switch
            {
                Phase.Starting => ConfigurationScopedServiceState.Starting,
                Phase.Draining => ConfigurationScopedServiceState.Draining,
                Phase.Unavailable => ConfigurationScopedServiceState.Unavailable,
                Phase.Disposed => ConfigurationScopedServiceState.Stopped,
                _ => _degraded ? ConfigurationScopedServiceState.Degraded : ConfigurationScopedServiceState.Healthy,
            };

            var change_pending = _phase is Phase.Available or Phase.Draining && _pending is not null && !_pending.Equals(_current?.Options);

            return new ConfigurationScopedServiceStatus(
                typeof(TService),
                _serviceKey,
                _optionsDescription,
                state,
                _current?.Version,
                _current?.Since,
                change_pending,
                DoCountLive(),
                _lastError,
                _lastErrorAt,
                _detail ?? (change_pending && _settings.Debounce is not null ? "Waiting for the configuration to settle." : null));
        }
    }

    public async Task WaitUntilReadyAsync(CancellationToken cancellationToken) => (await CreateAsync(cancellationToken).ConfigureAwait(false)).Dispose();

    public async Task WhenIdleAsync()
    {
        while (true)
        {
            Task[] busy;

            lock (_lock)
            {
                busy = [.. _disposals];

                if (_pumpRunning)
                {
                    busy = [.. busy, _pumpTask];
                }

                if (busy.Length == 0)
                {
                    return;
                }
            }

            try
            {
                await Task.WhenAll(busy).ConfigureAwait(false);
            }
            catch
            {
                // Failures are logged where they happen
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _unsubscribe();
        Metrics.Untrack(this);

        Task pump;

        lock (_lock)
        {
            _phase = Phase.Disposed;
            pump = _pumpTask;
            DoSignalStateChanged();
        }

        // Cancel an in-flight build and wait for the pump to finish, so nothing below races with it
        try
        {
            _stopping.Cancel();
        }
        catch (AggregateException)
        {
            // A factory's cancellation callback threw; nothing to do about it here
        }

        try
        {
            await pump.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Configuration scoped service pump faulted");
        }

        _timer.Dispose();

        Task[] disposals;
        int still_referenced;

        lock (_lock)
        {
            foreach (var instance in new[] { _current, _draining })
            {
                if (instance is null || instance.Disposal is not null)
                {
                    continue;
                }

                instance.Retired = true;

                if (instance.References == 0)
                {
                    DoStartDisposal(instance);
                }
                else if (!_retired.Contains(instance))
                {
                    _retired.Add(instance);
                }
            }

            _current = null;
            _draining = null;
            disposals = [.. _disposals];
            still_referenced = _retired.Count(i => i.References > 0);
        }

        await Task.WhenAll(disposals).ConfigureAwait(false);
        _stopping.Dispose();

        if (still_referenced > 0)
        {
            _logger.LogWarning("{Count} {ServiceType} instance(s) were still referenced by open scopes when the container was disposed. They will be disposed when their last scope ends.", still_referenced, _serviceName);

            if (_settings.ThrowOnUndisposedScopes)
            {
                throw new InvalidOperationException($"{still_referenced} {_serviceName} instance(s) are still referenced. A configuration scope was not disposed.");
            }
        }

        GC.SuppressFinalize(this);
    }

    public void Dispose()
    {
        // Supports containers disposed synchronously (e.g. `using var sp = services.BuildServiceProvider()`), which throw
        // if a singleton only implements IAsyncDisposable.  Running the async path on the thread pool means no
        // SynchronizationContext is captured, so blocking here cannot deadlock on a UI or classic ASP.NET thread even if a
        // service's DisposeAsync awaits without ConfigureAwait(false).
        Task.Run(() => DisposeAsync().AsTask()).GetAwaiter().GetResult();
    }

    // Under _lock
    private void DoSignalStateChanged()
    {
        var signal = _stateChanged;
        _stateChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.TrySetResult(true);
    }

    private KeyValuePair<string, object?>[] DoTagsWith(string key, object value) => [.. MetricTags, new(key, value)];

    private sealed class Instance(TService service, TOptions options, int version)
    {
        public TService Service { get; } = service;
        public TOptions Options { get; } = options;
        public int Version { get; } = version;

        // All below guarded by the manager's lock
        public int References { get; set; }
        public bool Retired { get; set; }
        public DateTimeOffset Since { get; set; }
        public DateTimeOffset RetiredAt { get; set; }
        public bool WarnedLingering { get; set; }
        public Task? Disposal { get; set; }
        public bool Disposed { get; set; }
    }

    private sealed class Scope(ConfigurationScopedServiceManager<TOptions, TService> manager, Instance instance) : IServiceScope<TService>
    {
        private int _disposed;

        public TService Service => Volatile.Read(ref _disposed) == 0
            ? instance.Service
            : throw new ObjectDisposedException(nameof(IServiceScope<>), "The configuration scope has been disposed.");

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                manager.DoRelease(instance);
            }
        }
    }
}
