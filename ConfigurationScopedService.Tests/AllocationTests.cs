using MBL.ConfigurationScopedService;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ConfigurationScopedService.Tests;

public class Tally
{
    public int Count { get; private set; }

    public int Increment() => ++Count;
}

[ConfigurationScopedProxy<Tally>]
public partial class ScopedTally;

public class AllocationTests
{
    [ConfigurationScopedProxy]
    public interface IAdder : IDisposable
    {
        int Add(int a, int b);

        int Total { get; set; }

        ValueTask<int> AddAsync(int a, int b, CancellationToken cancellationToken = default);

        Task<int> AddTaskAsync(int a, int b);
    }

    public sealed class Adder(TestOptions options) : IAdder
    {
        private static readonly Task<int> Cached = Task.FromResult(3);

        public int Total { get; set; } = options.Value;

        public int Add(int a, int b) => a + b;

        public ValueTask<int> AddAsync(int a, int b, CancellationToken cancellationToken = default) => new(a + b);

        public Task<int> AddTaskAsync(int a, int b) => Cached;

        public void Dispose()
        {
        }
    }

    private const int Calls = 1_000;

    private static long AllocatedBy(Action action)
    {
        action();   // warm up: pins the instance and compiles the code
        var before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.Configure<TestOptions>(o => o.Value = 1);
        services.AddConfigurationScoped<TestOptions, IAdder, Adder>();
        services.AddConfigurationScoped<TestOptions, Tally>((_, _) => new Tally());
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Calls_through_a_proxy_do_not_allocate()
    {
        using var provider = Provider();
        using var scope = provider.CreateScope();
        var adder = scope.ServiceProvider.GetRequiredService<IAdder>();

        var allocated = AllocatedBy(() =>
        {
            for (var i = 0; i < Calls; i++)
            {
                adder.Add(i, 1);
                adder.Total = adder.Total + 1;
                _ = adder.AddAsync(i, 1).Result;
                _ = adder.AddTaskAsync(i, 1).Result;
            }
        });

        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Calls_through_a_wrapper_do_not_allocate()
    {
        using var provider = Provider();
        using var scope = provider.CreateScope();
        var tally = scope.ServiceProvider.GetRequiredService<ScopedTally>();

        var allocated = AllocatedBy(() =>
        {
            for (var i = 0; i < Calls; i++)
            {
                tally.Increment();
                _ = tally.Count;
            }
        });

        Assert.Equal(0, allocated);
    }
}
