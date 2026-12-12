using MBL.ConfigurationScopedService;
using MBL.ConfigurationScopedService.Internal;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ConfigurationScopedService.Tests;

public sealed record DbOptions
{
    public string Connection { get; set; } = "";
}

public sealed record CacheOptions
{
    public int Size { get; set; }
}

public sealed class SomeDependency;

public sealed class OptionsProbe;

public interface ILegacyService
{
    DbOptions Db { get; }
    CacheOptions Cache { get; }
}

public sealed class LegacyService : ILegacyService
{
    public LegacyService(DbOptions db, SomeDependency dependency, CacheOptions cache)
    {
        Db = db;
        Cache = cache;
        Dependency = dependency;
    }

    public DbOptions Db { get; }
    public CacheOptions Cache { get; }
    public SomeDependency Dependency { get; }
}

public class MultiOptionsTests
{
    private static IConfigurationRoot BuildConfig() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Db:Connection"] = "db-1",
        ["Cache:Size"] = "1",
        ["CacheB:Size"] = "100",
    }).Build();

    private static ServiceProvider BuildProvider(IConfiguration config, Action<IServiceCollection> configure, TimeProvider? time = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (time is not null) services.AddSingleton(time);
        services.AddSingleton<SomeDependency>();
        services.Configure<DbOptions>(config.GetSection("Db"));
        services.Configure<CacheOptions>(config.GetSection("Cache"));
        services.Configure<CacheOptions>("B", config.GetSection("CacheB"));
        configure(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    private static T Current<T>(IServiceProvider sp)
    {
        using var scope = sp.GetRequiredService<IServiceScopeFactory<T>>().Create(CancellationToken.None);
        return scope.Service;
    }

    private static Task IdleAsync<T>(IServiceProvider sp) =>
        ((IConfigurationScopedManager)sp.GetRequiredService<IServiceScopeFactory<T>>()).WhenIdleAsync().WaitAsync(TestHost.HangGuard);

    [Fact]
    public async Task Without_a_factory_each_options_value_goes_to_the_matching_constructor_parameter()
    {
        var config = BuildConfig();
        await using var sp = BuildProvider(config, s => s.AddConfigurationScoped<LegacyService>(b => b
            .WithOptions<DbOptions>()
            .WithOptions<CacheOptions>()));

        using var scope = sp.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<LegacyService>();

        Assert.Equal("db-1", service.Db.Connection);
        Assert.Equal(1, service.Cache.Size);
        Assert.Same(sp.GetRequiredService<SomeDependency>(), service.Dependency);
    }

    [Fact]
    public async Task A_change_to_any_section_rebuilds_with_the_current_values_of_all_sections()
    {
        var config = BuildConfig();
        await using var sp = BuildProvider(config, s => s.AddConfigurationScoped<LegacyService>(b => b
            .WithOptions<DbOptions>()
            .WithOptions<CacheOptions>()));

        config["Cache:Size"] = "2";
        config.Reload();
        await IdleAsync<LegacyService>(sp);
        Assert.Equal(2, Current<LegacyService>(sp).Cache.Size);
        Assert.Equal("db-1", Current<LegacyService>(sp).Db.Connection);

        config["Db:Connection"] = "db-2";
        config.Reload();
        await IdleAsync<LegacyService>(sp);
        Assert.Equal("db-2", Current<LegacyService>(sp).Db.Connection);
        Assert.Equal(2, Current<LegacyService>(sp).Cache.Size);
    }

    [Fact]
    public async Task One_reload_that_changes_several_sections_ends_with_all_of_them_applied()
    {
        var config = BuildConfig();
        await using var sp = BuildProvider(config, s => s.AddConfigurationScoped<LegacyService>(b => b
            .WithOptions<DbOptions>()
            .WithOptions<CacheOptions>()));

        config["Db:Connection"] = "db-2";
        config["Cache:Size"] = "2";
        config.Reload();
        await IdleAsync<LegacyService>(sp);

        var service = Current<LegacyService>(sp);
        Assert.Equal("db-2", service.Db.Connection);
        Assert.Equal(2, service.Cache.Size);
    }

    [Fact]
    public async Task Unrelated_sections_do_not_trigger_a_rebuild()
    {
        var config = BuildConfig();
        var builds = 0;
        await using var sp = BuildProvider(config, s => s.AddConfigurationScoped<LegacyService>(b => b
            .WithOptions<DbOptions>()
            .WithOptions<CacheOptions>()
            .UseFactory((p, o) =>
            {
                Interlocked.Increment(ref builds);
                return new LegacyService(o.Get<DbOptions>(), p.GetRequiredService<SomeDependency>(), o.Get<CacheOptions>());
            })));

        _ = Current<LegacyService>(sp);

        // Named "B" is not one of this service's sections, and records compare by value, so nothing changes
        config["CacheB:Size"] = "200";
        config.Reload();
        await IdleAsync<LegacyService>(sp);

        Assert.Equal(1, builds);
    }

    [Fact]
    public async Task Factory_can_read_several_named_instances_of_the_same_type()
    {
        var config = BuildConfig();
        await using var sp = BuildProvider(config, s => s.AddConfigurationScoped<ILegacyService>(b => b
            .WithOptions<DbOptions>()
            .WithOptions<CacheOptions>()
            .WithOptions<CacheOptions>("B")
            .UseFactory((p, o) => new LegacyService(
                o.Get<DbOptions>(),
                p.GetRequiredService<SomeDependency>(),
                new CacheOptions { Size = o.Get<CacheOptions>().Size + o.Get<CacheOptions>("B").Size }))));

        Assert.Equal(101, Current<ILegacyService>(sp).Cache.Size);

        config["CacheB:Size"] = "200";
        config.Reload();
        await IdleAsync<ILegacyService>(sp);
        Assert.Equal(201, Current<ILegacyService>(sp).Cache.Size);
    }

    [Fact]
    public async Task UseImplementation_registers_against_an_interface()
    {
        var config = BuildConfig();
        await using var sp = BuildProvider(config, s => s.AddKeyedConfigurationScoped<ILegacyService>("legacy", b => b
            .WithOptions<DbOptions>()
            .WithOptions<CacheOptions>()
            .UseImplementation<LegacyService>()));

        using var scope = sp.CreateScope();
        Assert.IsType<LegacyService>(scope.ServiceProvider.GetRequiredKeyedService<ILegacyService>("legacy"));
    }

    [Fact]
    public void Registration_is_validated_up_front()
    {
        var services = new ServiceCollection();

        var none = Assert.Throws<InvalidOperationException>(() => services.AddConfigurationScoped<LegacyService>(_ => { }));
        Assert.Contains("WithOptions", none.Message);

        var ambiguous = Assert.Throws<InvalidOperationException>(() => services.AddConfigurationScoped<LegacyService>(b => b
            .WithOptions<CacheOptions>()
            .WithOptions<CacheOptions>("B")));
        Assert.Contains("UseFactory", ambiguous.Message);

        Assert.Throws<InvalidOperationException>(() => services.AddConfigurationScoped<LegacyService>(b => b
            .WithOptions<CacheOptions>()
            .WithOptions<CacheOptions>()));
    }

    [Fact]
    public async Task OptionsSet_get_explains_missing_and_ambiguous_sections()
    {
        var config = BuildConfig();
        OptionsSet? captured = null;
        await using var sp = BuildProvider(config, s => s.AddConfigurationScoped<OptionsProbe>(b => b
            .WithOptions<CacheOptions>("B")
            .UseFactory((_, o) => { captured = o; return new OptionsProbe(); })));

        _ = Current<OptionsProbe>(sp);

        // The only CacheOptions is named "B", so the unnamed lookup finds it
        Assert.NotNull(captured);
        Assert.Equal(100, captured.Get<CacheOptions>().Size);
        Assert.Throws<InvalidOperationException>(() => captured.Get<DbOptions>());
        Assert.Throws<InvalidOperationException>(() => captured.Get<CacheOptions>("missing"));
    }

    [Fact]
    public async Task Debounce_applies_only_the_settled_configuration()
    {
        var config = BuildConfig();
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var seen = new List<int>();
        await using var sp = BuildProvider(config, s => s.AddConfigurationScoped<LegacyService>(b => b
            .WithOptions<DbOptions>()
            .WithOptions<CacheOptions>()
            .DebounceChanges(TimeSpan.FromMilliseconds(500))
            .UseFactory((p, o) =>
            {
                lock (seen) seen.Add(o.Get<CacheOptions>().Size);
                return new LegacyService(o.Get<DbOptions>(), p.GetRequiredService<SomeDependency>(), o.Get<CacheOptions>());
            })), time);

        _ = Current<LegacyService>(sp);

        // A burst of changes closer together than the quiet period
        for (var size = 2; size <= 5; size++)
        {
            config["Cache:Size"] = size.ToString();
            config.Reload();

            // Only move the clock once the manager has finished reacting to the reload
            await IdleAsync<LegacyService>(sp);
            time.Advance(TimeSpan.FromMilliseconds(100));
            await IdleAsync<LegacyService>(sp);
            Assert.Equal(1, Current<LegacyService>(sp).Cache.Size);
        }

        time.Advance(TimeSpan.FromMilliseconds(400));
        await IdleAsync<LegacyService>(sp);

        Assert.Equal(5, Current<LegacyService>(sp).Cache.Size);
        lock (seen)
        {
            Assert.Equal([1, 5], seen);
        }
    }
}
