using MBL.ConfigurationScopedService.Advanced;
namespace MBL.ConfigurationScopedService.Internal;

internal sealed class ConfigurationScopeServiceAccessor<TService>(IServiceScopeFactory<TService> factory) : IConfigurationScoped<TService>, IDisposable
{
    private readonly object _lock = new();

    private IServiceScope<TService>? _scope;
    private bool _disposed;

    public TService Service => DoTryGetPinned() is { } pinned ? pinned.Service : DoPin(factory.Create()).Service;

    public ValueTask<TService> GetServiceAsync(CancellationToken cancellationToken = default)
    {
        if (DoTryGetPinned() is { } pinned)
        {
            return new ValueTask<TService>(pinned.Service);
        }

        return DoGetServiceSlowAsync(cancellationToken);
    }

    private async ValueTask<TService> DoGetServiceSlowAsync(CancellationToken cancellationToken)
    {
        var scope = await factory.CreateAsync(cancellationToken).ConfigureAwait(false);
        return DoPin(scope).Service;
    }

    private IServiceScope<TService>? DoTryGetPinned()
    {
        lock (_lock)
        {
            return _disposed ? throw new ObjectDisposedException(nameof(IConfigurationScoped<>)) : _scope;
        }
    }

    private IServiceScope<TService> DoPin(IServiceScope<TService> scope)
    {
        lock (_lock)
        {
            // Another caller on this scope may have pinned first; keep theirs so the whole scope sees one instance
            if (!_disposed && _scope is null)
            {
                _scope = scope;
                return scope;
            }

            var pinned = _scope;
            scope.Dispose();

            return pinned ?? throw new ObjectDisposedException(nameof(IConfigurationScoped<>));
        }
    }

    public void Dispose()
    {
        IServiceScope<TService>? scope;

        lock (_lock)
        {
            _disposed = true;
            scope = _scope;
            _scope = null;
        }

        scope?.Dispose();
    }
}
