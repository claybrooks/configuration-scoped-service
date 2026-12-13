using MBL.ConfigurationScopedService;
using MBL.ConfigurationScopedService.Advanced;

namespace ConfigurationScopedService.Benchmarks;

public sealed record BenchOptions
{
    public int Offset { get; set; } = 1;
}

public sealed class Dependency;

[ConfigurationScopedProxy]
public interface ICalculator : IDisposable
{
    int Add(int a, int b);

    ValueTask<int> AddAsync(int a, int b, CancellationToken cancellationToken = default);
}

public sealed class Calculator(BenchOptions options, Dependency dependency) : ICalculator
{
    private readonly Dependency _dependency = dependency;

    public int Add(int a, int b) => a + b + options.Offset;

    public ValueTask<int> AddAsync(int a, int b, CancellationToken cancellationToken = default) => new(a + b + options.Offset);

    public void Dispose()
    {
    }
}

public sealed class HandWrittenCalculator(IConfigurationScoped<ICalculator> scoped) : ICalculator
{
    private int _disposed;

    private ICalculator Target
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(HandWrittenCalculator));
            }

            return scoped.Service;
        }
    }

    public int Add(int a, int b) => Target.Add(a, b);

    public ValueTask<int> AddAsync(int a, int b, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(HandWrittenCalculator));
        }

        var pending = scoped.GetServiceAsync(cancellationToken);
        return pending.IsCompletedSuccessfully ? pending.Result.AddAsync(a, b, cancellationToken) : Slow(pending, a, b, cancellationToken);

        static async ValueTask<int> Slow(ValueTask<ICalculator> pending, int a, int b, CancellationToken cancellationToken) =>
            await (await pending.ConfigureAwait(false)).AddAsync(a, b, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
}

public sealed class MinimalCalculator(IConfigurationScoped<ICalculator> scoped) : ICalculator
{
    public int Add(int a, int b) => scoped.Service.Add(a, b);

    public ValueTask<int> AddAsync(int a, int b, CancellationToken cancellationToken = default)
    {
        var pending = scoped.GetServiceAsync(cancellationToken);
        return pending.IsCompletedSuccessfully ? pending.Result.AddAsync(a, b, cancellationToken) : Slow(pending, a, b, cancellationToken);

        static async ValueTask<int> Slow(ValueTask<ICalculator> pending, int a, int b, CancellationToken cancellationToken) =>
            await (await pending.ConfigureAwait(false)).AddAsync(a, b, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
    }
}

public sealed class HandWrittenCounter(IConfigurationScoped<Counter> scoped)
{
    public int Increment() => scoped.Service.Increment();
}

public class Counter
{
    private int _count;

    public int Increment() => ++_count;
}

[ConfigurationScopedProxy<Counter>]
public partial class ScopedCounter;
