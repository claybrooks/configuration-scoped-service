using MBL.ConfigurationScopedService;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using MBL.ConfigurationScopedService.Advanced;

namespace ConfigurationScopedService.Tests;

public class LifetimeTests
{
    private static readonly TimeSpan Guard = TestHost.HangGuard;

    // ---- Overlap (default) ----

    [Fact]
    public async Task A_change_is_applied_and_a_scope_keeps_its_pinned_instance()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>());

        using var scope = host.Provider.CreateScope();
        var accessor = scope.ServiceProvider.GetRequiredService<IConfigurationScoped<TestService>>();
        var pinned = await accessor.GetServiceAsync();

        await host.SetAndSettleAsync<TestService>(2);

        Assert.Equal(2, host.Current<TestService>());
        Assert.Same(pinned, accessor.Service);
        Assert.Same(pinned, scope.ServiceProvider.GetRequiredService<TestService>());
    }

    [Fact]
    public async Task Concurrent_first_use_on_one_scope_pins_a_single_instance_and_holds_one_reference()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, DisposableTestService>(b => b.UseFactory((_, o) => new DisposableTestService(o)).ScopeFactoryOnly()));

        DisposableTestService[] seen;
        using (var scope = host.Provider.CreateScope())
        {
            var accessor = scope.ServiceProvider.GetRequiredService<IConfigurationScoped<DisposableTestService>>();
            seen = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => accessor.GetServiceAsync().AsTask())));
            Assert.All(seen, s => Assert.Same(seen[0], s));
        }

        // Once the scope ends nothing references the old instance, so a change disposes it straight away
        await host.SetAndSettleAsync<DisposableTestService>(2);
        Assert.True(seen[0].IsDisposed);
        Assert.Equal(1, host.Status<DisposableTestService>().LiveInstances);
    }

    [Fact]
    public async Task Phased_out_service_is_disposed_once_its_last_scope_ends()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, DisposableTestService>(b => b.UseFactory((_, o) => new DisposableTestService(o)).ScopeFactoryOnly()));

        var held = await host.Factory<DisposableTestService>().CreateAsync();
        var old = held.Service;

        await host.SetAndSettleAsync<DisposableTestService>(2);
        Assert.Equal(2, host.Current<DisposableTestService>());
        Assert.False(old.IsDisposed);
        Assert.Equal(2, host.Status<DisposableTestService>().LiveInstances);

        held.Dispose();
        await host.IdleAsync<DisposableTestService>();
        Assert.True(old.IsDisposed);
        Assert.Equal(1, host.Status<DisposableTestService>().LiveInstances);
    }

    [Fact]
    public async Task A_slow_dispose_does_not_hold_up_later_changes()
    {
        using var release_dispose = new ManualResetEventSlim();
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, DisposableTestService>(b => b
            .ScopeFactoryOnly()
            .UseFactory((_, o) => new DisposableTestService(o, onDispose: o.Value == 1 ? () => release_dispose.Wait(Guard) : null))));

        Assert.Equal(1, host.Current<DisposableTestService>());

        // v1 is unreferenced, so this change starts disposing it, and that disposal blocks
        host.Set(2);
        await WaitUntilAsync(() => host.Current<DisposableTestService>() == 2);

        try
        {
            // Changes keep being applied while v1 is still disposing.  v2's own disposal runs in the background too, so
            // wait for it rather than assuming it has finished: v3, and v1 still disposing
            host.Set(3);
            await WaitUntilAsync(() => host.Current<DisposableTestService>() == 3);
            await WaitUntilAsync(() => host.Status<DisposableTestService>().LiveInstances == 2);
        }
        finally
        {
            // Unblock v1 even if an assertion failed, so disposing the host doesn't wait out the guard
            release_dispose.Set();
        }

        await host.IdleAsync<DisposableTestService>();
        Assert.Equal(1, host.Status<DisposableTestService>().LiveInstances);
    }

    [Fact]
    public async Task Unnamed_service_ignores_changes_to_named_options()
    {
        var builds = 0;
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>((_, o) =>
        {
            Interlocked.Increment(ref builds);
            return new TestService(o);
        }));

        Assert.Equal(1, host.Current<TestService>());

        host.Set(20, section: "Named");
        await host.IdleAsync<TestService>();
        Assert.Equal(1, host.Current<TestService>());
        Assert.Equal(1, builds);

        await host.SetAndSettleAsync<TestService>(2);
        Assert.Equal(2, host.Current<TestService>());
    }

    // ---- Phase out warning ----

    [Fact]
    public async Task A_phased_out_instance_held_too_long_is_warned_about_once()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(b => b.WarnWhenPhaseOutExceeds(TimeSpan.FromSeconds(30))));

        using var held = await host.Factory<TestService>().CreateAsync();
        await host.SetAndSettleAsync<TestService>(2);

        await host.AdvanceAsync<TestService>(TimeSpan.FromSeconds(29));
        Assert.DoesNotContain(host.Logs.At(Microsoft.Extensions.Logging.LogLevel.Warning), m => m.Contains("phased out"));

        await host.AdvanceAsync<TestService>(TimeSpan.FromSeconds(1));
        await host.AdvanceAsync<TestService>(TimeSpan.FromMinutes(5));
        Assert.Single(host.Logs.At(Microsoft.Extensions.Logging.LogLevel.Warning), m => m.Contains("phased out"));
    }

    // ---- DrainBeforeSwap ----

    [Fact]
    public async Task Drain_mode_swaps_after_open_scopes_end_and_never_overlaps()
    {
        var alive = 0;
        var max_alive = 0;
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, DisposableTestService>(b => b
            .ScopeFactoryOnly()
            .DrainBeforeSwap(TimeSpan.FromSeconds(30))
            .UseFactory((_, o) =>
            {
                var now = Interlocked.Increment(ref alive);
                InterlockedMax(ref max_alive, now);
                return new DisposableTestService(o, () => Interlocked.Decrement(ref alive));
            })));

        var factory = host.Factory<DisposableTestService>();
        var held = await factory.CreateAsync();

        await host.SetAndSettleAsync<DisposableTestService>(2);
        Assert.Equal(ConfigurationScopedServiceState.Draining, host.Status<DisposableTestService>().State);

        var waiting = factory.CreateAsync();
        await host.IdleAsync<DisposableTestService>();
        Assert.False(waiting.IsCompleted);

        held.Dispose();
        using var next = await waiting.WaitAsync(Guard);

        Assert.Equal(2, next.Service.Value);
        Assert.Equal(1, max_alive);
    }

    [Fact]
    public async Task Drain_timeout_puts_the_old_instance_back_and_retries_after_another_timeout()
    {
        var timeout = TimeSpan.FromSeconds(20);
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(b => b.DrainBeforeSwap(timeout)));

        var factory = host.Factory<TestService>();

        // A flow that holds a scope and then asks for another one during the swap: without the timeout it waits forever
        var held = await factory.CreateAsync();
        await host.SetAndSettleAsync<TestService>(2);

        var nested = factory.CreateAsync();
        await host.AdvanceAsync<TestService>(timeout - TimeSpan.FromSeconds(1));
        Assert.False(nested.IsCompleted);

        await host.AdvanceAsync<TestService>(TimeSpan.FromSeconds(1));
        using (var scope = await nested.WaitAsync(Guard))
        {
            Assert.Same(held.Service, scope.Service);
        }

        var status = host.Status<TestService>();
        Assert.Equal(ConfigurationScopedServiceState.Degraded, status.State);
        Assert.True(status.ChangePending);

        // Released before the retry: the retry drains immediately
        held.Dispose();
        await host.AdvanceAsync<TestService>(timeout);

        Assert.Equal(2, host.Current<TestService>());
        Assert.Equal(ConfigurationScopedServiceState.Healthy, host.Status<TestService>().State);
    }

    [Fact]
    public async Task An_unused_accessor_does_not_hold_up_a_drain()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(b => b.DrainBeforeSwap(TimeSpan.FromSeconds(30))));
        _ = host.Current<TestService>();

        using var idle_request = host.Provider.CreateScope();
        _ = idle_request.ServiceProvider.GetRequiredService<IConfigurationScoped<TestService>>();

        await host.SetAndSettleAsync<TestService>(2);
        Assert.Equal(2, host.Current<TestService>());
    }

    [Fact]
    public async Task Drain_with_debounce_applies_only_the_settled_configuration()
    {
        var built = new List<int>();
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(b => b
            .DrainBeforeSwap(TimeSpan.FromSeconds(30))
            .DebounceChanges(TimeSpan.FromSeconds(1))
            .UseFactory((_, o) => { lock (built) built.Add(o.Value); return new TestService(o); })));

        _ = host.Current<TestService>();

        for (var value = 2; value <= 4; value++)
        {
            host.Set(value);
            await host.AdvanceAsync<TestService>(TimeSpan.FromMilliseconds(500));
            Assert.Equal(ConfigurationScopedServiceState.Healthy, host.Status<TestService>().State);
        }

        await host.AdvanceAsync<TestService>(TimeSpan.FromSeconds(1));

        Assert.Equal(4, host.Current<TestService>());
        lock (built) Assert.Equal([1, 4], built);
    }

    [Fact]
    public async Task A_caller_waiting_on_a_drain_can_cancel()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(b => b.DrainBeforeSwap(TimeSpan.FromSeconds(30))));

        var factory = host.Factory<TestService>();
        using var held = await factory.CreateAsync();
        await host.SetAndSettleAsync<TestService>(2);

        using var cts = new CancellationTokenSource();
        var waiting = factory.CreateAsync(cts.Token);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Guard));
    }

    // ---- Container disposal ----

    [Fact]
    public async Task Instance_released_after_the_container_is_disposed_is_still_disposed()
    {
        var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, DisposableTestService>(b => b.UseFactory((_, o) => new DisposableTestService(o)).ScopeFactoryOnly()));

        var held = await host.Factory<DisposableTestService>().CreateAsync();
        var service = held.Service;

        await host.DisposeAsync();
        Assert.False(service.IsDisposed);

        held.Dispose();
        await WaitUntilAsync(() => service.IsDisposed);
    }

    [Fact]
    public async Task Disposing_the_container_during_a_drain_fails_waiting_callers_and_disposes_the_held_instance_on_release()
    {
        var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, DisposableTestService>(b => b
            .ScopeFactoryOnly()
            .DrainBeforeSwap(TimeSpan.FromSeconds(30))
            .UseFactory((_, o) => new DisposableTestService(o))));

        var factory = host.Factory<DisposableTestService>();
        var held = await factory.CreateAsync();
        await host.SetAndSettleAsync<DisposableTestService>(2);

        var waiting = factory.CreateAsync();
        await host.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => waiting.WaitAsync(Guard));

        var old = held.Service;
        held.Dispose();
        await WaitUntilAsync(() => old.IsDisposed);
    }

    [Fact]
    public void Provider_can_be_disposed_synchronously_and_disposes_the_current_service()
    {
        DisposableTestService service;
        var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, DisposableTestService>(b => b.UseFactory((_, o) => new DisposableTestService(o)).ScopeFactoryOnly()));
        using (host.Provider)
        {
            using var scope = host.Factory<DisposableTestService>().Create();
            service = scope.Service;
        }

        Assert.True(service.IsDisposed);
    }

    public sealed class ContextCapturingAsyncService(TestOptions options) : IAsyncDisposable
    {
        public int Value { get; } = options.Value;
        public bool IsDisposed { get; private set; }

        public async ValueTask DisposeAsync()
        {
            // Deliberately no ConfigureAwait(false): resumes on whatever context is current
            await Task.Yield();
            IsDisposed = true;
        }
    }

    [Fact]
    public async Task Synchronous_dispose_does_not_deadlock_on_a_blocked_synchronization_context()
    {
        var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, ContextCapturingAsyncService>(b => b.UseFactory((_, o) => new ContextCapturingAsyncService(o)).ScopeFactoryOnly()));
        var service = await GetAsync(host);

        // A context that never runs what is posted to it, like a UI thread blocked in Dispose()
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new NeverRunsContext());
            host.Provider.Dispose();
        });

        thread.Start();
        Assert.True(thread.Join(Guard), "Dispose deadlocked");
        Assert.True(service.IsDisposed);

        static async Task<ContextCapturingAsyncService> GetAsync(TestHost host)
        {
            using var scope = await host.Factory<ContextCapturingAsyncService>().CreateAsync();
            return scope.Service;
        }
    }

    private sealed class NeverRunsContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }
    }

    // ---- helpers ----

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Guard;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition was not met");
            }

            await Task.Yield();
        }
    }
}
