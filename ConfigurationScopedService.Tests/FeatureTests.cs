using System.Diagnostics.Metrics;
using MBL.ConfigurationScopedService;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Xunit;

namespace ConfigurationScopedService.Tests;

public class FeatureTests
{
    private static readonly TimeSpan Guard = TestHost.HangGuard;

    // ---- Async factories ----

    [Fact]
    public async Task Callers_wait_for_the_first_async_build_but_never_for_a_rebuild()
    {
        var gates = new Dictionary<int, TaskCompletionSource>
        {
            [1] = new(TaskCreationOptions.RunContinuationsAsynchronously),
            [2] = new(TaskCreationOptions.RunContinuationsAsynchronously),
        };

        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(b => b
            .UseAsyncFactory(async (_, o, ct) =>
            {
                await gates[o.Value].Task.WaitAsync(ct);
                return new TestService(o);
            })));

        var factory = host.Factory<TestService>();
        Assert.Equal(ConfigurationScopedServiceState.Starting, host.Status<TestService>().State);

        var first = factory.CreateAsync();
        Assert.False(first.IsCompleted);

        gates[1].SetResult();
        using (var scope = await first.WaitAsync(Guard))
        {
            Assert.Equal(1, scope.Service.Value);
        }

        // While v2 is being built, v1 keeps serving without waiting
        host.Set(2);
        using (var scope = await factory.CreateAsync().WaitAsync(Guard))
        {
            Assert.Equal(1, scope.Service.Value);
        }

        gates[2].SetResult();
        await host.IdleAsync<TestService>();
        Assert.Equal(2, host.Current<TestService>());
    }

    [Fact]
    public async Task Disposing_the_container_cancels_an_async_build_in_progress()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(b => b
            .UseAsyncFactory(async (_, o, ct) =>
            {
                using var registration = ct.Register(() => cancelled.TrySetResult());
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return new TestService(o);
            })));

        var waiting = host.Factory<TestService>().CreateAsync();

        // Dispose only once the build is actually running, otherwise there is nothing to cancel
        await started.Task.WaitAsync(Guard);
        await host.DisposeAsync();

        await cancelled.Task.WaitAsync(Guard);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => waiting.WaitAsync(Guard));
    }

    // ---- Instance limit ----

    [Fact]
    public async Task MaxLiveInstances_holds_a_change_until_an_older_instance_is_released()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(b => b.MaxLiveInstances(2)));

        var factory = host.Factory<TestService>();
        var holds_v1 = await factory.CreateAsync();

        // v1 held, v2 current: two alive, at the limit
        await host.SetAndSettleAsync<TestService>(2);
        Assert.Equal(2, host.Current<TestService>());

        await host.SetAndSettleAsync<TestService>(3);
        Assert.Equal(2, host.Current<TestService>());

        var status = host.Status<TestService>();
        Assert.True(status.ChangePending);
        Assert.Contains("limit is 2", status.Detail);

        holds_v1.Dispose();
        await host.IdleAsync<TestService>();
        Assert.Equal(3, host.Current<TestService>());
        Assert.False(host.Status<TestService>().ChangePending);
    }

    [Fact]
    public async Task MaxLiveInstances_of_zero_means_no_limit()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(b => b.MaxLiveInstances(0)));

        var factory = host.Factory<TestService>();
        var held = new List<IServiceScope<TestService>>();

        for (var value = 2; value <= 6; value++)
        {
            held.Add(await factory.CreateAsync());
            await host.SetAndSettleAsync<TestService>(value);
        }

        Assert.Equal(6, host.Current<TestService>());
        Assert.Equal(6, host.Status<TestService>().LiveInstances);
        held.ForEach(h => h.Dispose());
    }

    // ---- OnSwapped ----

    [Fact]
    public async Task OnSwapped_reports_each_instance_with_the_options_it_was_built_from()
    {
        var swaps = new List<(int Options, int Service)>();
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(b => b
            .OnSwapped((_, options, service) => { lock (swaps) swaps.Add((options.Value, service.Value)); })));

        _ = host.Current<TestService>();
        await host.SetAndSettleAsync<TestService>(2);

        lock (swaps) Assert.Equal([(1, 1), (2, 2)], swaps);
    }

    // ---- Diagnostics and health ----

    [Fact]
    public async Task Diagnostics_report_every_registration_and_the_health_check_reflects_the_worst()
    {
        await using var host = new TestHost(s =>
        {
            s.AddConfigurationScoped<TestOptions, TestService>((_, o) => o.Value == 2 ? throw new InvalidOperationException("bad") : new TestService(o));
            s.AddKeyedConfigurationScoped<TestOptions, TestService>("named", b => b.WithOptionsName("Named"));
        });

        var diagnostics = host.Provider.GetRequiredService<IConfigurationScopedServiceDiagnostics>();
        var check = ActivatorUtilities.CreateInstance<ConfigurationScopedServicesHealthCheck>(host.Provider);

        _ = host.Current<TestService>();
        using (var scope = await host.Factory<TestService>("named").CreateAsync())
        {
            Assert.Equal(10, scope.Service.Value);
        }

        var statuses = diagnostics.GetStatuses();
        Assert.Equal(2, statuses.Count);
        Assert.All(statuses, s => Assert.Equal(ConfigurationScopedServiceState.Healthy, s.State));
        Assert.Contains(statuses, s => Equals(s.ServiceKey, "named") && s.Options == "TestOptions ('Named')");
        Assert.Equal(HealthStatus.Healthy, (await check.CheckHealthAsync(new HealthCheckContext())).Status);

        await host.SetAndSettleAsync<TestService>(2);

        var result = await check.CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Equal("bad", result.Exception?.Message);
        Assert.Equal("Degraded", result.Data["TestService"]);
        Assert.Equal("Healthy", result.Data["TestService[named]"]);
    }

    [Fact]
    public async Task WhenIdleAsync_completes_once_a_configuration_change_has_been_applied()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(b => b
            .UseAsyncFactory(async (_, o, ct) =>
            {
                if (o.Value == 2)
                {
                    await gate.Task.WaitAsync(ct);
                }

                return new TestService(o);
            })));

        var diagnostics = host.Provider.GetRequiredService<IConfigurationScopedServiceDiagnostics>();
        await diagnostics.WhenIdleAsync().WaitAsync(TestHost.HangGuard);
        Assert.Equal(1, host.Current<TestService>());

        host.Set(2);
        var idle = diagnostics.WhenIdleAsync();
        Assert.False(idle.IsCompleted);

        gate.SetResult();
        await idle.WaitAsync(TestHost.HangGuard);
        Assert.Equal(2, host.Current<TestService>());
    }

    [Fact]
    public async Task A_synchronous_resolve_that_blocks_for_long_is_logged_once()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(b => b
            .UseAsyncFactory(async (_, o, ct) =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(700), ct);
                return new TestService(o);
            })));

        // Synchronous on purpose: the warning is about blocking a thread, which CreateAsync never does
        ResolveSynchronously(host.Factory<TestService>());
        ResolveSynchronously(host.Factory<TestService>());

        var warning = Assert.Single(host.Logs.At(LogLevel.Warning), m => m.Contains("synchronously blocked a thread"));
        Assert.Contains("while the first instance was being built", warning);
        Assert.Contains("CreateAsync", warning);
    }

    private static void ResolveSynchronously(IServiceScopeFactory<TestService> factory)
    {
        using (factory.Create())
        {
        }
    }

    [Fact]
    public async Task WhenIdleAsync_honors_its_token()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(b => b
            .UseAsyncFactory(async (_, o, ct) =>
            {
                await gate.Task.WaitAsync(ct);
                return new TestService(o);
            })));

        using var cts = new CancellationTokenSource();
        var idle = host.Provider.GetRequiredService<IConfigurationScopedServiceDiagnostics>().WhenIdleAsync(cts.Token);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => idle.WaitAsync(TestHost.HangGuard));
        gate.SetResult();
    }

    [Fact]
    public async Task Health_check_is_unhealthy_when_a_service_is_unavailable()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>((_, _) => throw new InvalidOperationException("down")));

        await host.IdleAsync<TestService>();
        var check = ActivatorUtilities.CreateInstance<ConfigurationScopedServicesHealthCheck>(host.Provider);

        Assert.Equal(HealthStatus.Unhealthy, (await check.CheckHealthAsync(new HealthCheckContext())).Status);
    }

    // ---- Metrics ----

    [Fact]
    public async Task Metrics_count_builds_and_report_live_instances()
    {
        var builds = new List<(long Value, string? Result)>();
        var live = new List<int>();

        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == ConfigurationScopedServiceMetrics.MeterName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };

        // Measurements from other tests' services running in parallel share the static meter, so filter on a type only this test uses
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (instrument.Name == ConfigurationScopedServiceMetrics.Builds && HasType(tags, nameof(MetricsService)))
            {
                lock (builds) builds.Add((value, Tag(tags, "result")));
            }
        });
        listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) =>
        {
            if (instrument.Name == ConfigurationScopedServiceMetrics.LiveInstances && HasType(tags, nameof(MetricsService)))
            {
                lock (live) live.Add(value);
            }
        });
        listener.Start();

        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, MetricsService>((_, o) =>
            o.Value == 3 ? throw new InvalidOperationException("bad") : new MetricsService()));

        using (await host.Factory<MetricsService>().CreateAsync())
        {
            await host.SetAndSettleAsync<MetricsService>(2);
            await host.SetAndSettleAsync<MetricsService>(3);

            listener.RecordObservableInstruments();
            lock (live) Assert.Equal(2, live.Last());
        }

        await host.IdleAsync<MetricsService>();
        listener.RecordObservableInstruments();

        lock (live) Assert.Equal(1, live.Last());
        lock (builds) Assert.Equal([(1L, "success"), (1L, "success"), (1L, "failure")], builds);

        static string? Tag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string key)
        {
            foreach (var tag in tags)
            {
                if (tag.Key == key) return tag.Value?.ToString();
            }
            return null;
        }

        static bool HasType(ReadOnlySpan<KeyValuePair<string, object?>> tags, string type) => Tag(tags, "service.type") == type;
    }

    public sealed class MetricsService;
}
