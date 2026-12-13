using MBL.ConfigurationScopedService;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace ConfigurationScopedService.Tests;

public class FailureTests
{
    private static readonly TimeSpan Guard = TestHost.HangGuard;

    private static Func<IServiceProvider, TestOptions, TestService> FailOn(params int[] badValues) =>
        (_, o) => badValues.Contains(o.Value) ? throw new InvalidOperationException($"bad config {o.Value}") : new TestService(o);

    [Fact]
    public async Task A_failed_rebuild_keeps_the_previous_service_and_waits_for_the_next_change()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(FailOn(2)));

        Assert.Equal(1, host.Current<TestService>());

        await host.SetAndSettleAsync<TestService>(2);
        Assert.Equal(1, host.Current<TestService>());

        var status = host.Status<TestService>();
        Assert.Equal(ConfigurationScopedServiceState.Degraded, status.State);
        Assert.Equal("bad config 2", status.LastError?.Message);
        Assert.False(status.ChangePending);

        // Not retried without RetryFailedRebuilds
        await host.AdvanceAsync<TestService>(TimeSpan.FromHours(1));
        Assert.Single(host.Logs.At(Microsoft.Extensions.Logging.LogLevel.Error));

        await host.SetAndSettleAsync<TestService>(3);
        Assert.Equal(3, host.Current<TestService>());
        Assert.Equal(ConfigurationScopedServiceState.Healthy, host.Status<TestService>().State);
    }

    [Fact]
    public async Task Reverting_to_the_live_configuration_clears_a_failed_rebuild()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(FailOn(2)));
        _ = host.Current<TestService>();

        await host.SetAndSettleAsync<TestService>(2);
        await host.SetAndSettleAsync<TestService>(1);

        Assert.Equal(ConfigurationScopedServiceState.Healthy, host.Status<TestService>().State);
    }

    [Fact]
    public async Task RetryFailedRebuilds_retries_with_backoff_until_the_build_succeeds()
    {
        var failing = true;
        var attempts = 0;
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(b => b
            .RetryFailedRebuilds(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4))
            .UseFactory((_, o) =>
            {
                if (o.Value == 1) return new TestService(o);
                Interlocked.Increment(ref attempts);
                return Volatile.Read(ref failing) ? throw new InvalidOperationException("dependency down") : new TestService(o);
            })));

        _ = host.Current<TestService>();
        await host.SetAndSettleAsync<TestService>(2);
        Assert.Equal(1, attempts);
        Assert.True(host.Status<TestService>().ChangePending);

        // 1s, 2s, 4s, 4s (capped)
        foreach (var (delay, expected) in new[] { (1, 2), (2, 3), (4, 4), (4, 5) })
        {
            await host.AdvanceAsync<TestService>(TimeSpan.FromSeconds(delay) - TimeSpan.FromMilliseconds(1));
            Assert.Equal(expected - 1, attempts);
            await host.AdvanceAsync<TestService>(TimeSpan.FromMilliseconds(1));
            Assert.Equal(expected, attempts);
        }

        Assert.Equal(1, host.Current<TestService>());

        Volatile.Write(ref failing, false);
        await host.AdvanceAsync<TestService>(TimeSpan.FromSeconds(4));
        Assert.Equal(2, host.Current<TestService>());
        Assert.Equal(ConfigurationScopedServiceState.Healthy, host.Status<TestService>().State);
    }

    [Fact]
    public async Task A_new_change_during_retry_backoff_is_tried_straight_away()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(b => b
            .RetryFailedRebuilds(TimeSpan.FromMinutes(10))
            .UseFactory(FailOn(2))));

        _ = host.Current<TestService>();
        await host.SetAndSettleAsync<TestService>(2);
        await host.SetAndSettleAsync<TestService>(3);

        Assert.Equal(3, host.Current<TestService>());
    }

    [Fact]
    public async Task A_change_that_arrives_while_a_failing_build_runs_is_tried_without_waiting_for_the_backoff()
    {
        var building_bad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish_bad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(b => b
            .RetryFailedRebuilds(TimeSpan.FromMinutes(10))
            .UseAsyncFactory(async (_, o, _) =>
            {
                if (o.Value == 2)
                {
                    building_bad.TrySetResult();
                    await finish_bad.Task;
                    throw new InvalidOperationException("bad config");
                }

                return new TestService(o);
            })));

        _ = host.Current<TestService>();

        host.Set(2);
        await building_bad.Task.WaitAsync(Guard);

        // The fix lands while the bad build is still running
        host.Set(3);
        finish_bad.SetResult();
        await host.IdleAsync<TestService>();

        Assert.Equal(3, host.Current<TestService>());
        Assert.Equal(ConfigurationScopedServiceState.Healthy, host.Status<TestService>().State);
    }

    [Fact]
    public async Task Drain_mode_falls_back_to_the_last_good_options_when_the_new_ones_fail()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(b => b
            .DrainBeforeSwap(TimeSpan.FromSeconds(5))
            .UseFactory(FailOn(2))));

        _ = host.Current<TestService>();
        await host.SetAndSettleAsync<TestService>(2);

        using var scope = await host.Factory<TestService>().CreateAsync().WaitAsync(Guard);
        Assert.Equal(1, scope.Service.Value);
        Assert.Equal(ConfigurationScopedServiceState.Degraded, host.Status<TestService>().State);
    }

    [Fact]
    public async Task Drain_mode_with_every_build_failing_fails_callers_fast_and_recovers_in_the_background()
    {
        var broken = false;
        var attempts = 0;
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(b => b
            .DrainBeforeSwap(TimeSpan.FromSeconds(5))
            .UseFactory((_, o) =>
            {
                Interlocked.Increment(ref attempts);
                return Volatile.Read(ref broken) ? throw new InvalidOperationException("dependency down") : new TestService(o);
            })));

        _ = host.Current<TestService>();

        // The dependency goes down, then the configuration changes: the old instance is drained and nothing can be built
        Volatile.Write(ref broken, true);
        await host.SetAndSettleAsync<TestService>(2);

        var ex = Assert.Throws<ConfigurationScopedServiceUnavailableException>(() => host.Factory<TestService>().Create());
        Assert.Equal("dependency down", ex.InnerException?.Message);
        await Assert.ThrowsAsync<ConfigurationScopedServiceUnavailableException>(() => host.Factory<TestService>().CreateAsync());
        Assert.Equal(ConfigurationScopedServiceState.Unavailable, host.Status<TestService>().State);

        // Retried with backoff (new config, then last good config, per attempt), not in a tight loop
        var after_first = attempts;
        await host.IdleAsync<TestService>();
        Assert.Equal(after_first, attempts);

        await host.AdvanceAsync<TestService>(TimeSpan.FromSeconds(1));
        Assert.Equal(after_first + 2, attempts);

        Volatile.Write(ref broken, false);
        await host.AdvanceAsync<TestService>(TimeSpan.FromSeconds(2));
        Assert.Equal(2, host.Current<TestService>());
        Assert.Equal(ConfigurationScopedServiceState.Healthy, host.Status<TestService>().State);
    }

    [Fact]
    public async Task A_failed_first_build_makes_the_service_unavailable_until_a_retry_or_new_configuration_succeeds()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(FailOn(1)));

        Assert.Throws<ConfigurationScopedServiceUnavailableException>(() => host.Factory<TestService>().Create());

        // Fixing the configuration is tried straight away, without waiting for the backoff
        await host.SetAndSettleAsync<TestService>(2);
        Assert.Equal(2, host.Current<TestService>());
    }

    [Fact]
    public async Task ValidateOnStart_fails_host_startup_when_the_first_build_fails()
    {
        await using var bad = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(b => b.ValidateOnStart().UseFactory(FailOn(1))));
        var ex = await Assert.ThrowsAsync<ConfigurationScopedServiceUnavailableException>(() => StartHostedServicesAsync(bad.Provider));
        Assert.Equal("bad config 1", ex.InnerException?.Message);

        await using var good = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(b => b.ValidateOnStart()));
        await StartHostedServicesAsync(good.Provider);
        Assert.Equal(ConfigurationScopedServiceState.Healthy, good.Status<TestService>().State);
    }

    [Fact]
    public async Task OnSwapped_failures_are_logged_and_do_not_affect_the_swap()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(b => b
            .OnSwapped((_, _, _) => throw new InvalidOperationException("callback broke"))));

        _ = host.Current<TestService>();
        await host.SetAndSettleAsync<TestService>(2);

        Assert.Equal(2, host.Current<TestService>());
        Assert.Contains(host.Logs.At(Microsoft.Extensions.Logging.LogLevel.Error), m => m.Contains("OnSwapped"));
    }

    private static async Task StartHostedServicesAsync(IServiceProvider sp)
    {
        foreach (var hosted in sp.GetServices<IHostedService>())
        {
            await hosted.StartAsync(CancellationToken.None).WaitAsync(Guard);
        }
    }
}
