using MBL.ConfigurationScopedService;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ConfigurationScopedService.Tests;

public class ConstructorTests
{
    public interface IDependency;

    public sealed class Dependency : IDependency;

    public sealed class Flexible
    {
        public Flexible(TestOptions options) => Value = options.Value;

        public Flexible(TestOptions options, IDependency dependency)
        {
            Value = options.Value;
            Dependency = dependency;
        }

        public int Value { get; }
        public IDependency? Dependency { get; }
    }

    public sealed class Marked
    {
        public Marked(TestOptions options, IDependency dependency) => Dependency = dependency;

        [ActivatorUtilitiesConstructor]
        public Marked(TestOptions options) { }

        public IDependency? Dependency { get; }
    }

    public sealed class Keyed(TestOptions options, [ServiceKey] string key, [FromKeyedServices("special")] IDependency special, int retries = 7)
    {
        public int Value { get; } = options.Value;
        public string Key { get; } = key;
        public IDependency Special { get; } = special;
        public int Retries { get; } = retries;
    }

    private static ServiceCollection Services()
    {
        var services = new ServiceCollection();
        services.Configure<TestOptions>(o => o.Value = 5);
        return services;
    }

    [Fact]
    public void The_longest_constructor_whose_services_are_registered_is_used()
    {
        var without = Services();
        without.AddConfigurationScoped<TestOptions, Flexible>();
        using (var provider = without.BuildServiceProvider())
        using (var scope = provider.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<Flexible>();
            Assert.Equal(5, service.Value);
            Assert.Null(service.Dependency);
        }

        var with = Services();
        with.AddSingleton<IDependency, Dependency>();
        with.AddConfigurationScoped<TestOptions, Flexible>();
        using (var provider = with.BuildServiceProvider())
        using (var scope = provider.CreateScope())
        {
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<Flexible>().Dependency);
        }
    }

    [Fact]
    public void A_constructor_marked_ActivatorUtilitiesConstructor_is_preferred()
    {
        var services = Services();
        services.AddSingleton<IDependency, Dependency>();
        services.AddConfigurationScoped<TestOptions, Marked>();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.Null(scope.ServiceProvider.GetRequiredService<Marked>().Dependency);
    }

    [Fact]
    public void Keyed_services_the_service_key_and_default_values_are_passed()
    {
        var special = new Dependency();
        var services = Services();
        services.AddKeyedSingleton<IDependency>("special", special);
        services.AddKeyedConfigurationScoped<TestOptions, Keyed>("mine");
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var service = scope.ServiceProvider.GetRequiredKeyedService<Keyed>("mine");
        Assert.Equal(5, service.Value);
        Assert.Equal("mine", service.Key);
        Assert.Same(special, service.Special);
        Assert.Equal(7, service.Retries);
    }
}
