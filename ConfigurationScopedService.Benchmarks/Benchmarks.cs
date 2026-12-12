using BenchmarkDotNet.Attributes;
using MBL.ConfigurationScopedService;
using MBL.ConfigurationScopedService.Advanced;
using MBL.ConfigurationScopedService.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ConfigurationScopedService.Benchmarks;

internal static class Setup
{
    public static ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.Configure<BenchOptions>(_ => { });
        services.AddSingleton<Dependency>();
        services.AddConfigurationScoped<BenchOptions, ICalculator, Calculator>();
        services.AddConfigurationScoped<BenchOptions, Counter>((_, _) => new Counter());
        services.AddScoped(sp => new HandWrittenCalculator(sp.GetRequiredService<IConfigurationScoped<ICalculator>>()));
        return services.BuildServiceProvider();
    }
}

[MemoryDiagnoser]
public class ProxyCallBenchmarks
{
    private readonly ServiceProvider _provider;
    private readonly IServiceScope _scope;
    private readonly ICalculator _direct;
    private readonly ICalculator _minimal;
    private readonly ICalculator _handWritten;
    private readonly ICalculator _generated;

    public ProxyCallBenchmarks()
    {
        _provider = Setup.Provider();
        _scope = _provider.CreateScope();
        _generated = _scope.ServiceProvider.GetRequiredService<ICalculator>();
        _handWritten = _scope.ServiceProvider.GetRequiredService<HandWrittenCalculator>();
        _minimal = new MinimalCalculator(_scope.ServiceProvider.GetRequiredService<IConfigurationScoped<ICalculator>>());
        _direct = _scope.ServiceProvider.GetRequiredService<IConfigurationScoped<ICalculator>>().Service;
        _generated.Add(0, 0);
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        _scope.Dispose();
        _provider.Dispose();
    }

    [Benchmark(Baseline = true)]
    public int Direct() => _direct.Add(1, 2);

    [Benchmark]
    public int Minimal() => _minimal.Add(1, 2);

    [Benchmark]
    public int HandWritten() => _handWritten.Add(1, 2);

    [Benchmark]
    public int Generated() => _generated.Add(1, 2);

    [Benchmark]
    public ValueTask<int> DirectAsync() => _direct.AddAsync(1, 2);

    [Benchmark]
    public ValueTask<int> MinimalAsync() => _minimal.AddAsync(1, 2);

    [Benchmark]
    public ValueTask<int> HandWrittenAsync() => _handWritten.AddAsync(1, 2);

    [Benchmark]
    public ValueTask<int> GeneratedAsync() => _generated.AddAsync(1, 2);
}

[MemoryDiagnoser]
public class WrapperCallBenchmarks
{
    private readonly ServiceProvider _provider;
    private readonly IServiceScope _scope;
    private readonly Counter _direct;
    private readonly HandWrittenCounter _handWritten;
    private readonly ScopedCounter _generated;

    public WrapperCallBenchmarks()
    {
        _provider = Setup.Provider();
        _scope = _provider.CreateScope();
        _generated = _scope.ServiceProvider.GetRequiredService<ScopedCounter>();
        _direct = _scope.ServiceProvider.GetRequiredService<IConfigurationScoped<Counter>>().Service;
        _handWritten = new HandWrittenCounter(_scope.ServiceProvider.GetRequiredService<IConfigurationScoped<Counter>>());
        _generated.Increment();
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        _scope.Dispose();
        _provider.Dispose();
    }

    [Benchmark(Baseline = true)]
    public int Direct() => _direct.Increment();

    [Benchmark]
    public int HandWritten() => _handWritten.Increment();

    [Benchmark]
    public int Generated() => _generated.Increment();
}

[MemoryDiagnoser]
public class ConstructionBenchmarks
{
    private readonly ServiceProvider _provider;
    private readonly BenchOptions _options;
    private readonly Func<IServiceProvider, object?, BenchOptions, Calculator> _constructor;
    private readonly Func<IServiceProvider, object?, BenchOptions, Calculator> _handWritten =
        static (sp, _, options) => new Calculator(options, sp.GetRequiredService<Dependency>());

    public ConstructionBenchmarks()
    {
        _provider = Setup.Provider();
        _options = _provider.GetRequiredService<IOptions<BenchOptions>>().Value;
        _constructor = ConfigurationScopedProxies.RequireConstructor<Func<IServiceProvider, object?, BenchOptions, Calculator>>(typeof(ICalculator), typeof(Calculator), [typeof(BenchOptions)]);
    }

    [GlobalCleanup]
    public void GlobalCleanup() => _provider.Dispose();

    [Benchmark(Baseline = true)]
    public object HandWritten() => _handWritten(_provider, null, _options);

    [Benchmark]
    public object Generated() => _constructor(_provider, null, _options);

    [Benchmark]
    public object ActivatorUtilitiesReflection() => ActivatorUtilities.CreateInstance<Calculator>(_provider, _options);
}

[MemoryDiagnoser]
public class ScopeBenchmarks
{
    private readonly ServiceProvider _provider;

    public ScopeBenchmarks()
    {
        _provider = Setup.Provider();
        using var scope = _provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<ICalculator>().Add(0, 0);
    }

    [GlobalCleanup]
    public void GlobalCleanup() => _provider.Dispose();

    [Benchmark(Baseline = true)]
    public int Accessor()
    {
        using var scope = _provider.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IConfigurationScoped<ICalculator>>().Service.Add(1, 2);
    }

    [Benchmark]
    public int HandWritten()
    {
        using var scope = _provider.CreateScope();
        return scope.ServiceProvider.GetRequiredService<HandWrittenCalculator>().Add(1, 2);
    }

    [Benchmark]
    public int Generated()
    {
        using var scope = _provider.CreateScope();
        return scope.ServiceProvider.GetRequiredService<ICalculator>().Add(1, 2);
    }
}
