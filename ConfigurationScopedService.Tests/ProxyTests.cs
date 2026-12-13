using System.Diagnostics.CodeAnalysis;
using MBL.ConfigurationScopedService;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using MBL.ConfigurationScopedService.Advanced;

namespace ConfigurationScopedService.Tests;

public interface IVersioned
{
    int Version { get; }
}

[ConfigurationScopedProxy]
public interface IProxiedClient : IVersioned, IDisposable
{
    string Name { get; }
    int Counter { get; set; }
    string this[int index] { get; }
    event EventHandler? Changed;
    void RaiseChanged();
    string Echo(string text);
    bool TryGet(int key, [MaybeNullWhen(false)] out string value);
    void Increment(ref int value);
    T Identity<T>(T value);
    ref int CounterRef();
    IProxiedClient Self();
    Task<string> EchoAsync(string text, CancellationToken cancellationToken);
    ValueTask PingAsync();
}

public sealed class ProxiedClient(TestOptions options) : IProxiedClient
{
    private int _counter;

    public int Version { get; } = options.Value;
    public string Name => $"client {Version}";
    public int Counter { get => _counter; set => _counter = value; }
    public string this[int index] => $"{Version}:{index}";
    public event EventHandler? Changed;
    public bool IsDisposed { get; private set; }
    public int Pings { get; private set; }

    public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
    public string Echo(string text) => $"{Version}:{text}";

    public bool TryGet(int key, [MaybeNullWhen(false)] out string value)
    {
        value = key > 0 ? $"{Version}:{key}" : null;
        return value is not null;
    }

    public void Increment(ref int value) => value += Version;
    public T Identity<T>(T value) => value;
    public ref int CounterRef() => ref _counter;
    public IProxiedClient Self() => this;
    public Task<string> EchoAsync(string text, CancellationToken cancellationToken) => Task.FromResult(Echo(text));

    public ValueTask PingAsync()
    {
        Pings++;
        return default;
    }

    public void Dispose() => IsDisposed = true;
}

[ConfigurationScopedProxy]
public interface IRepository<T> where T : class
{
    T? Find(string id);
}

public sealed class Repository<T>(TestOptions options) : IRepository<T>, IDisposable where T : class
{
    public T? Find(string id) => id == options.Value.ToString() ? (T)(object)$"found {id}" : null;
    public void Dispose() { }
}

[ConfigurationScopedProxy]
public interface INotifying
{
    event EventHandler? Changed;
}

public sealed class Notifying(TestOptions options) : INotifying
{
    public event EventHandler? Changed;
    public int Version { get; } = options.Value;
    public int Handlers => Changed?.GetInvocationList().Length ?? 0;
}

[ConfigurationScopedProxy]
public interface IAsyncOnlyClient : IAsyncDisposable
{
    int Version { get; }
}

public sealed class AsyncOnlyClient(TestOptions options) : IAsyncOnlyClient
{
    public int Version { get; } = options.Value;
    public bool IsDisposed { get; private set; }

    public ValueTask DisposeAsync()
    {
        IsDisposed = true;
        return default;
    }
}

public class ProxyTests
{
    private static readonly TimeSpan Guard = TestHost.HangGuard;

    private static TestHost CreateHost(Action<ConfigurationScopedServiceBuilder<TestOptions, ProxiedClient>>? configure = null) =>
        new(s => s.AddConfigurationScoped<TestOptions, IProxiedClient, ProxiedClient>(configure));

    private static ProxiedClient Instance(IServiceScopeFactory<IProxiedClient> factory)
    {
        using var scope = factory.Create();
        return (ProxiedClient)scope.Service;
    }

    [Fact]
    public async Task A_disposable_service_registered_under_a_marked_interface_is_injected_as_a_proxy()
    {
        await using var host = CreateHost();

        using var scope = host.Provider.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<IProxiedClient>();

        Assert.IsNotType<ProxiedClient>(client);
        Assert.Same(client, scope.ServiceProvider.GetRequiredService<IProxiedClient>());
        Assert.Equal(1, client.Version);
    }

    [Fact]
    public async Task Every_kind_of_member_is_forwarded_to_the_pinned_instance()
    {
        await using var host = CreateHost();
        using var scope = host.Provider.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<IProxiedClient>();
        var instance = (ProxiedClient)scope.ServiceProvider.GetRequiredService<IConfigurationScoped<IProxiedClient>>().Service;

        Assert.Equal("client 1", client.Name);
        client.Counter = 5;
        Assert.Equal(5, instance.Counter);
        Assert.Equal("1:3", client[3]);
        Assert.Equal("1:hi", client.Echo("hi"));
        Assert.True(client.TryGet(2, out var found));
        Assert.Equal("1:2", found);
        Assert.False(client.TryGet(0, out _));

        var value = 10;
        client.Increment(ref value);
        Assert.Equal(11, value);

        Assert.Equal("x", client.Identity("x"));
        client.CounterRef() = 42;
        Assert.Equal(42, instance.Counter);

        var raised = 0;
        EventHandler handler = (_, _) => raised++;
        client.Changed += handler;
        instance.RaiseChanged();
        client.Changed -= handler;
        instance.RaiseChanged();
        Assert.Equal(1, raised);

        Assert.Equal("1:async", await client.EchoAsync("async", CancellationToken.None));
        await client.PingAsync();
        Assert.Equal(1, instance.Pings);
    }

    [Fact]
    public async Task Event_handlers_attached_through_a_proxy_are_removed_when_its_scope_ends()
    {
        await using var host = CreateHost();
        var instance = Instance(host.Factory<IProxiedClient>());

        var raised = 0;
        for (var i = 0; i < 3; i++)
        {
            using var scope = host.Provider.CreateScope();
            var client = scope.ServiceProvider.GetRequiredService<IProxiedClient>();
            client.Changed += (_, _) => raised++;
            EventHandler removed = (_, _) => raised += 100;
            client.Changed += removed;
            client.Changed -= removed;
            instance.RaiseChanged();
        }

        // Each scope sees only its own handler: the earlier ones were removed when their scopes ended
        Assert.Equal(3, raised);
        instance.RaiseChanged();
        Assert.Equal(3, raised);
    }

    [Fact]
    public async Task A_proxy_for_a_non_disposable_interface_with_events_detaches_them_too()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, INotifying, Notifying>());

        using (var scope = host.Provider.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<INotifying>().Changed += (_, _) => { };
        }

        using var check = await host.Factory<INotifying>().CreateAsync();
        Assert.Equal(0, ((Notifying)check.Service).Handlers);
    }

    [Fact]
    public async Task A_member_returning_the_instance_itself_returns_the_proxy()
    {
        await using var host = CreateHost();
        using var scope = host.Provider.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<IProxiedClient>();

        Assert.Same(client, client.Self());
    }

    [Fact]
    public async Task The_proxy_keeps_its_instance_for_the_whole_scope()
    {
        await using var host = CreateHost();
        using var scope = host.Provider.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<IProxiedClient>();
        Assert.Equal(1, client.Version);

        await host.SetAndSettleAsync<IProxiedClient>(2);

        Assert.Equal(1, client.Version);
        using var next = host.Provider.CreateScope();
        Assert.Equal(2, next.ServiceProvider.GetRequiredService<IProxiedClient>().Version);
    }

    [Fact]
    public async Task Ending_a_scope_disposes_the_proxy_but_not_the_shared_instance()
    {
        await using var host = CreateHost();
        var factory = host.Factory<IProxiedClient>();
        var instance = Instance(factory);

        IProxiedClient client;
        using (var scope = host.Provider.CreateScope())
        {
            client = scope.ServiceProvider.GetRequiredService<IProxiedClient>();
            _ = client.Version;
        }

        await host.IdleAsync<IProxiedClient>();
        Assert.False(instance.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => client.Version);

        // Replaced and released by every scope: now the library disposes it
        await host.SetAndSettleAsync<IProxiedClient>(2);
        Assert.True(instance.IsDisposed);
    }

    [Fact]
    public async Task Disposing_the_proxy_explicitly_leaves_the_instance_alone()
    {
        await using var host = CreateHost();
        using var scope = host.Provider.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<IProxiedClient>();
        var instance = Instance(host.Factory<IProxiedClient>());

        using (client)
        {
            Assert.Equal(1, client.Version);
        }

        Assert.False(instance.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => client.Echo("after"));
    }

    [Fact]
    public async Task A_scope_holding_a_proxy_for_an_async_only_interface_can_be_disposed_synchronously()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, IAsyncOnlyClient, AsyncOnlyClient>());
        AsyncOnlyClient instance;

        // IServiceScope.Dispose throws if the scope holds an object that is only IAsyncDisposable
        using (var scope = host.Provider.CreateScope())
        {
            Assert.Equal(1, scope.ServiceProvider.GetRequiredService<IAsyncOnlyClient>().Version);
            instance = (AsyncOnlyClient)scope.ServiceProvider.GetRequiredService<IConfigurationScoped<IAsyncOnlyClient>>().Service;
        }

        await host.SetAndSettleAsync<IAsyncOnlyClient>(2);
        Assert.True(instance.IsDisposed);
    }

    [Fact]
    public async Task Async_members_wait_for_the_first_build_without_blocking()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = CreateHost(b => b.UseAsyncFactory(async (_, o, ct) =>
        {
            await gate.Task.WaitAsync(ct);
            return new ProxiedClient(o);
        }));

        using var scope = host.Provider.CreateScope();

        // Resolving the proxy does not pin anything, so it never waits
        var client = scope.ServiceProvider.GetRequiredService<IProxiedClient>();

        var echo = client.EchoAsync("waited", CancellationToken.None);
        Assert.False(echo.IsCompleted);

        gate.SetResult();
        Assert.Equal("1:waited", await echo.WaitAsync(Guard));
    }

    [Fact]
    public async Task Async_members_use_their_cancellation_token_while_waiting()
    {
        await using var host = CreateHost(b => b.UseAsyncFactory(async (_, o, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new ProxiedClient(o);
        }));

        using var scope = host.Provider.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<IProxiedClient>();
        using var cts = new CancellationTokenSource();

        var echo = client.EchoAsync("never", cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => echo.WaitAsync(Guard));
    }

    [Fact]
    public async Task Keyed_registrations_are_injected_as_proxies()
    {
        await using var host = new TestHost(s => s.AddKeyedConfigurationScoped<TestOptions, IProxiedClient, ProxiedClient>("a"));
        using var scope = host.Provider.CreateScope();

        var client = scope.ServiceProvider.GetRequiredKeyedService<IProxiedClient>("a");
        Assert.IsNotType<ProxiedClient>(client);
        Assert.Equal(1, client.Version);
    }

    [Fact]
    public async Task Generic_interfaces_get_a_generic_proxy()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, IRepository<string>, Repository<string>>());
        using var scope = host.Provider.CreateScope();

        var repository = scope.ServiceProvider.GetRequiredService<IRepository<string>>();
        Assert.IsNotType<Repository<string>>(repository);
        Assert.Equal("found 1", repository.Find("1"));
        Assert.Null(repository.Find("2"));
    }

    [Fact]
    public async Task ScopeFactoryOnly_skips_the_proxy()
    {
        await using var host = CreateHost(b => b.ScopeFactoryOnly());
        using var scope = host.Provider.CreateScope();

        Assert.Null(scope.ServiceProvider.GetService<IProxiedClient>());
        Assert.Equal(1, scope.ServiceProvider.GetRequiredService<IConfigurationScoped<IProxiedClient>>().Service.Version);
    }
}
