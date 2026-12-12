using MBL.ConfigurationScopedService;
using Xunit;

namespace ConfigurationScopedService.Tests;

[CollectionDefinition(nameof(ConcurrencyTests), DisableParallelization = true)]
public sealed class ConcurrencyCollection;

[Collection(nameof(ConcurrencyTests))]
public class ConcurrencyTests
{
    [Fact]
    public async Task Creating_scopes_during_swaps_never_throws_or_sees_a_disposed_instance()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, DisposableTestService>(b => b.UseFactory((_, o) => new DisposableTestService(o)).ScopeFactoryOnly()));

        var factory = host.Factory<DisposableTestService>();
        _ = host.Current<DisposableTestService>();

        var done = 0;
        var failures = new List<Exception>();

        // Dedicated threads rather than thread pool work items: these loops block, and the library's own background work
        // runs on the thread pool
        var workers = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
        {
            try
            {
                while (Volatile.Read(ref done) == 0)
                {
                    using var scope = factory.Create();
                    Assert.False(scope.Service.IsDisposed);
                }
            }
            catch (Exception ex)
            {
                lock (failures) failures.Add(ex);
            }
        })).ToList();

        workers.ForEach(w => w.Start());

        // A fixed number of swaps rather than a time window
        for (var i = 2; i <= 200; i++)
        {
            host.Set(i);
            if (i % 10 == 0)
            {
                await host.IdleAsync<DisposableTestService>();
            }
        }

        Volatile.Write(ref done, 1);
        Assert.All(workers, w => Assert.True(w.Join(TestHost.HangGuard)));
        lock (failures) Assert.Empty(failures);

        await host.IdleAsync<DisposableTestService>();
        Assert.Equal(200, host.Current<DisposableTestService>());
        Assert.Equal(1, host.Status<DisposableTestService>().LiveInstances);
    }
}
