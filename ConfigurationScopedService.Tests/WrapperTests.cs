using MBL.ConfigurationScopedService;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ConfigurationScopedService.Tests;

// Stand-ins for types from another library: no interface to mark, and nothing in them can be changed

public class VendorClientBase
{
    public string Region { get; set; } = "eu";
    public virtual string Describe() => $"base in {Region}";
}

public sealed class VendorClient(TestOptions options) : VendorClientBase, IDisposable
{
    public int Limit;
    public readonly int Version = options.Value;

    public event EventHandler? Sent;
    public string Name { get; private set; } = $"vendor {options.Value}";
    public bool IsDisposed { get; private set; }
    public int Calls { get; private set; }

    public override string Describe() => $"vendor {Version} in {Region}";
    public override string ToString() => "VendorClient";

    public string Send(string message, int retries = 3, string prefix = "msg", params string[] tags)
    {
        Calls++;
        Sent?.Invoke(this, EventArgs.Empty);
        return $"{prefix}:{message}:{retries}:{string.Join("|", tags)}:{Version}";
    }

    public string Send(int code) => $"code {code}";
    public T Echo<T>(T value) where T : notnull => value;

    public async Task<string> SendAsync(string message, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        return Send(message);
    }

    public VendorClient Self() => this;
    public void Dispose() => IsDisposed = true;
}

public interface IVendorApi : IDisposable
{
    int Version { get; }
    Task<string> FetchAsync(string id, CancellationToken cancellationToken);
}

public sealed class VendorApi(TestOptions options) : IVendorApi
{
    public int Version { get; } = options.Value;
    public bool IsDisposed { get; private set; }
    public Task<string> FetchAsync(string id, CancellationToken cancellationToken) => Task.FromResult($"{id}@{Version}");
    public void Dispose() => IsDisposed = true;
}

public sealed class VendorSettings(TestOptions options)
{
    public int Version { get; } = options.Value;
}

// Extensions another library might ship for its types.  Those on VendorClient or its base class are forwarded by the
// wrapper, because they are in scope where it is declared.

public static class VendorClientExtensions
{
    public static string Greet(this VendorClient client, string name = "you") => $"hello {name} from {client.Version}";
    public static string Tag(this VendorClientBase client) => $"tag {client.Region}";
    public static TResult Convert<TResult>(this VendorClient client, Func<int, TResult> convert) => convert(client.Version);

    public static async Task<string> GreetAsync(this VendorClient client, string name, CancellationToken cancellationToken)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        return client.Greet(name);
    }

    public static bool IsDisposable(this IDisposable value) => value is not null;
    public static T Identity<T>(this T value) => value;

    extension(VendorClient client)
    {
        public string Summary => $"{client.Name} ({client.Calls} calls)";
        public T Pick<T>(T first, T second) => client.Version % 2 == 1 ? first : second;
    }
}

// The wrappers.  Members of your own can be added alongside the generated ones.

[ConfigurationScopedProxy<VendorClient>]
public partial class ScopedVendorClient
{
    public string Shout(string message) => Send(message.ToUpperInvariant());
}

[ConfigurationScopedProxy<IVendorApi>]
public partial class ScopedVendorApi;

[ConfigurationScopedProxy<VendorSettings>]
public partial class ScopedVendorSettings;

public class WrapperTests
{
    private static TestHost CreateHost(Action<ConfigurationScopedServiceBuilder<TestOptions, VendorClient>>? configure = null) =>
        new(s => s.AddConfigurationScoped<TestOptions, VendorClient>(configure));

    private static VendorClient Instance(TestHost host)
    {
        using var scope = host.Factory<VendorClient>().Create();
        return scope.Service;
    }

    [Fact]
    public async Task A_wrapper_is_registered_for_a_disposable_class_without_opting_out_of_direct_injection()
    {
        await using var host = CreateHost();
        using var scope = host.Provider.CreateScope();

        var client = scope.ServiceProvider.GetRequiredService<ScopedVendorClient>();
        Assert.Same(client, scope.ServiceProvider.GetRequiredService<ScopedVendorClient>());
        Assert.Equal(1, client.Version);

        // The class itself is disposable, so it is not injectable directly
        Assert.Null(scope.ServiceProvider.GetService<VendorClient>());
    }

    [Fact]
    public async Task Public_members_of_the_class_and_its_base_classes_are_forwarded()
    {
        await using var host = CreateHost();
        using var scope = host.Provider.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<ScopedVendorClient>();
        var instance = Instance(host);

        // Defaults and params carry over, and overloads are kept apart
        Assert.Equal("msg:hi:3::1", client.Send("hi"));
        Assert.Equal("x:hi:1:a|b:1", client.Send("hi", 1, "x", "a", "b"));
        Assert.Equal("code 7", client.Send(7));
        Assert.Equal(42, client.Echo(42));

        // Properties, a field (as a property), and members of the base class
        Assert.Equal("vendor 1", client.Name);
        client.Limit = 9;
        Assert.Equal(9, instance.Limit);
        client.Region = "us";
        Assert.Equal("vendor 1 in us", client.Describe());

        var sent = 0;
        client.Sent += (_, _) => sent++;
        client.Send("event");
        Assert.Equal(1, sent);

        Assert.Equal("msg:async:3::1", await client.SendAsync("async"));
        Assert.Equal("HELLO", client.Shout("hello").Split(':')[1]);
        Assert.Equal(5, instance.Calls);
    }

    [Fact]
    public async Task Extensions_in_scope_on_the_class_or_its_base_classes_are_forwarded()
    {
        await using var host = CreateHost();
        using var scope = host.Provider.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<ScopedVendorClient>();

        // Classic extension methods, with defaults, on the base class, and with a type parameter of their own
        Assert.Equal("hello you from 1", client.Greet());
        Assert.Equal("hello sam from 1", client.Greet("sam"));
        Assert.Equal("tag eu", client.Tag());
        Assert.Equal("v1", client.Convert(v => $"v{v}"));
        Assert.Equal("hello async from 1", await client.GreetAsync("async", CancellationToken.None));

        // C# 14 extension members
        client.Send("one");
        Assert.Equal("vendor 1 (1 calls)", client.Summary);
        Assert.Equal("first", client.Pick("first", "second"));

        // Extensions on an interface or a type parameter are left out
        Assert.Null(typeof(ScopedVendorClient).GetMethod("IsDisposable"));
        Assert.Null(typeof(ScopedVendorClient).GetMethod("Identity"));
    }

    [Fact]
    public async Task Forwarded_async_extensions_wait_for_the_first_build_and_honor_the_token()
    {
        var gate = new TaskCompletionSource();
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, VendorClient>(b => b.UseAsyncFactory(async (_, o, ct) =>
        {
            await gate.Task.WaitAsync(ct);
            return new VendorClient(o);
        })));
        using var scope = host.Provider.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<ScopedVendorClient>();

        using var cancel = new CancellationTokenSource();
        var cancelled = client.GreetAsync("late", cancel.Token);
        var waiting = client.GreetAsync("early", CancellationToken.None);
        Assert.False(waiting.IsCompleted);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

        gate.SetResult();
        Assert.Equal("hello early from 1", await waiting.WaitAsync(TestHost.HangGuard));
    }

    [Fact]
    public async Task Ending_a_scope_ends_its_use_of_the_instance_without_disposing_it()
    {
        await using var host = CreateHost();
        var instance = Instance(host);

        ScopedVendorClient client;
        using (var scope = host.Provider.CreateScope())
        {
            client = scope.ServiceProvider.GetRequiredService<ScopedVendorClient>();
            _ = client.Name;
        }

        await host.IdleAsync<VendorClient>();
        Assert.False(instance.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => client.Name);

        await host.SetAndSettleAsync<VendorClient>(2);
        Assert.True(instance.IsDisposed);
    }

    [Fact]
    public async Task The_wrapper_keeps_its_instance_for_the_whole_scope()
    {
        await using var host = CreateHost();
        using var scope = host.Provider.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<ScopedVendorClient>();
        Assert.Equal(1, client.Version);

        await host.SetAndSettleAsync<VendorClient>(2);

        Assert.Equal(1, client.Version);
        using var next = host.Provider.CreateScope();
        Assert.Equal(2, next.ServiceProvider.GetRequiredService<ScopedVendorClient>().Version);
    }

    [Fact]
    public async Task Async_members_wait_for_the_first_build_without_blocking()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = CreateHost(b => b.UseAsyncFactory(async (_, o, ct) =>
        {
            await gate.Task.WaitAsync(ct);
            return new VendorClient(o);
        }));

        using var scope = host.Provider.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<ScopedVendorClient>();

        var send = client.SendAsync("waited");
        Assert.False(send.IsCompleted);

        gate.SetResult();
        Assert.Equal("msg:waited:3::1", await send.WaitAsync(TestHost.HangGuard));
    }

    [Fact]
    public async Task Keyed_registrations_register_a_keyed_wrapper()
    {
        await using var host = new TestHost(s => s.AddKeyedConfigurationScoped<TestOptions, VendorClient>("eu"));
        using var scope = host.Provider.CreateScope();

        Assert.Equal(1, scope.ServiceProvider.GetRequiredKeyedService<ScopedVendorClient>("eu").Version);
        Assert.Null(scope.ServiceProvider.GetService<ScopedVendorClient>());
    }

    [Fact]
    public async Task A_wrapper_for_an_interface_is_injected_as_the_interface()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, IVendorApi, VendorApi>());
        using var scope = host.Provider.CreateScope();

        var api = scope.ServiceProvider.GetRequiredService<IVendorApi>();
        Assert.IsType<ScopedVendorApi>(api);
        Assert.Equal("a@1", await api.FetchAsync("a", CancellationToken.None));
    }

    [Fact]
    public async Task A_non_disposable_class_is_injectable_both_directly_and_through_its_wrapper()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, VendorSettings>());
        using var scope = host.Provider.CreateScope();

        Assert.Equal(1, scope.ServiceProvider.GetRequiredService<VendorSettings>().Version);
        Assert.Equal(1, scope.ServiceProvider.GetRequiredService<ScopedVendorSettings>().Version);
    }
}
