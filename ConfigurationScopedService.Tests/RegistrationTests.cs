using MBL.ConfigurationScopedService;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using MBL.ConfigurationScopedService.Advanced;

namespace ConfigurationScopedService.Tests;

public class RegistrationTests
{
    [Fact]
    public async Task Registration_without_a_factory_passes_the_options_to_the_constructor()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>(), initialValue: 42);

        Assert.Equal(42, host.Current<TestService>());
    }

    [Fact]
    public async Task Interface_registration_resolves_the_implementation()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, ITestService, TestService>(), initialValue: 7);

        using var scope = host.Provider.CreateScope();
        Assert.Equal(7, scope.ServiceProvider.GetRequiredService<ITestService>().Value);
    }

    [Fact]
    public async Task Keyed_builder_binds_each_key_to_its_named_options_and_passes_the_key_to_the_factory()
    {
        object? seen_key = null;
        await using var host = new TestHost(s =>
        {
            s.AddKeyedConfigurationScoped<TestOptions, TestService>("default");
            s.AddKeyedConfigurationScoped<TestOptions, TestService>("named", b => b
                .WithOptionsName("Named")
                .UseFactory((_, key, o) => { seen_key = key; return new TestService(o); }));
        });

        using var scope = host.Provider.CreateScope();
        Assert.Equal(1, scope.ServiceProvider.GetRequiredKeyedService<TestService>("default").Value);
        Assert.Equal(10, scope.ServiceProvider.GetRequiredKeyedService<TestService>("named").Value);
        Assert.Equal("named", seen_key);
    }

    [Fact]
    public void Registering_the_same_service_twice_throws()
    {
        var services = new ServiceCollection();
        services.AddConfigurationScoped<TestOptions, TestService>();
        Assert.Throws<InvalidOperationException>(() => services.AddConfigurationScoped<TestOptions, TestService>());
    }

    public sealed class NoOptionsConstructor
    {
        public NoOptionsConstructor() { }
    }

    public sealed class OneOfTwoOptions(TestOptions options)
    {
        public int Value { get; } = options.Value;
    }

    public sealed record OtherOptions;

#pragma warning disable CSS012 // These register services that can't be built, to test the check at registration
    [Fact]
    public void A_service_whose_constructor_does_not_take_its_options_is_refused_at_registration()
    {
        var services = new ServiceCollection();

        var ex = Assert.Throws<InvalidOperationException>(() => services.AddConfigurationScoped<TestOptions, NoOptionsConstructor>());
        Assert.Contains("No generated constructor was found for NoOptionsConstructor taking TestOptions", ex.Message);
        Assert.Contains("UseFactory", ex.Message);

        // A factory doesn't need the constructor
        services.AddConfigurationScoped<TestOptions, NoOptionsConstructor>((_, _) => new NoOptionsConstructor());
    }

    [Fact]
    public void A_multi_options_service_needs_a_constructor_parameter_for_each_options_type()
    {
        var services = new ServiceCollection();

        var ex = Assert.Throws<InvalidOperationException>(() => services.AddConfigurationScoped<OneOfTwoOptions>(b => b
            .WithOptions<TestOptions>()
            .WithOptions<OtherOptions>()));
        Assert.Contains("No generated constructor was found for OneOfTwoOptions taking TestOptions and OtherOptions", ex.Message);
    }

    [Fact]
    public void An_interface_registered_without_an_implementation_or_factory_is_refused()
    {
        var services = new ServiceCollection();

        var ex = Assert.Throws<InvalidOperationException>(() => services.AddConfigurationScoped<TestOptions, ITestService>());
        Assert.Contains("No generated constructor was found for ITestService taking TestOptions", ex.Message);
    }

#pragma warning restore CSS012

    [Fact]
    public void An_existing_ordinary_registration_of_the_service_is_refused()
    {
        var services = new ServiceCollection();
        services.AddScoped<TestService>();

        var ex = Assert.Throws<InvalidOperationException>(() => services.AddConfigurationScoped<TestOptions, TestService>());
        Assert.Contains("already registered as scoped", ex.Message);
    }

    [Fact]
    public async Task An_ordinary_registration_added_afterwards_is_reported_when_the_service_starts()
    {
        await using var host = new TestHost(s =>
        {
            s.AddConfigurationScoped<TestOptions, TestService>();
            s.AddSingleton(new TestService(new TestOptions { Value = -1 }));
        }, validateScopes: false);

        var ex = Assert.Throws<InvalidOperationException>(() => host.Factory<TestService>());
        Assert.Contains("never reloads", ex.Message);
    }

    [Fact]
    public void A_null_service_key_is_refused()
    {
        var services = new ServiceCollection();
        // The guard exists for callers without nullable annotations, so call it from code without them
#nullable disable
        Assert.Throws<ArgumentNullException>(() => services.AddKeyedConfigurationScoped<TestOptions, TestService>(null));
#nullable restore
    }

    [Fact]
    public void Builder_arguments_are_validated()
    {
        var services = new ServiceCollection();

        Assert.Throws<ArgumentOutOfRangeException>(() => services.AddConfigurationScoped<TestOptions, TestService>(b => b.MaxLiveInstances(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => services.AddConfigurationScoped<TestOptions, TestService>(b => b.DrainBeforeSwap(TimeSpan.Zero)));
        Assert.Throws<InvalidOperationException>(() => services.AddConfigurationScoped<TestOptions, TestService>(b => b
            .DrainBeforeSwap(TimeSpan.FromSeconds(1))
            .MaxLiveInstances(3)));
    }

    // ---- Scoped dependencies in factories (the factory runs on the root provider) ----

    public sealed class ScopedDependency;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_factory_that_resolves_a_scoped_service_gets_a_clear_error_with_or_without_scope_validation(bool validateScopes)
    {
        await using var host = new TestHost(s =>
        {
            s.AddScoped<ScopedDependency>();
            s.AddConfigurationScoped<TestOptions, TestService>((sp, o) =>
            {
                _ = sp.GetRequiredService<ScopedDependency>();
                return new TestService(o);
            });
        }, validateScopes: validateScopes);

        var ex = Assert.Throws<ConfigurationScopedServiceUnavailableException>(() => host.Factory<TestService>().Create());
        Assert.Contains("registered as scoped", ex.InnerException?.Message);
    }

    [Fact]
    public async Task A_factory_can_resolve_singletons_and_create_its_own_scope()
    {
        await using var host = new TestHost(s =>
        {
            s.AddScoped<ScopedDependency>();
            s.AddConfigurationScoped<TestOptions, TestService>((sp, o) =>
            {
                using var scope = sp.GetRequiredService<IServiceScopeFactory>().CreateScope();
                _ = scope.ServiceProvider.GetRequiredService<ScopedDependency>();
                return new TestService(o);
            });
        });

        Assert.Equal(1, host.Current<TestService>());
    }

    // ---- Resolving from the root provider (what injecting into a singleton does) ----

    public sealed class SingletonConsumer(TestService service)
    {
        public TestService Service { get; } = service;
    }

    [Fact]
    public async Task Resolving_the_service_from_the_root_provider_is_refused_even_without_scope_validation()
    {
        await using var host = new TestHost(s =>
        {
            s.AddConfigurationScoped<TestOptions, TestService>();
            s.AddSingleton<SingletonConsumer>();
        }, validateScopes: false);

        var direct = Assert.Throws<InvalidOperationException>(() => host.Provider.GetRequiredService<TestService>());
        Assert.Contains("root service provider", direct.Message);

        var via_singleton = Assert.Throws<InvalidOperationException>(() => host.Provider.GetRequiredService<SingletonConsumer>());
        Assert.Contains("IServiceScopeFactory<TestService>", via_singleton.Message);

        // The scope factory is the supported way for singletons, and resolving from a scope still works
        Assert.Equal(1, host.Current<TestService>());
        using var scope = host.Provider.CreateScope();
        Assert.Equal(1, scope.ServiceProvider.GetRequiredService<TestService>().Value);
    }

    // ---- Disposable services ----

    [Fact]
    public void Registering_a_disposable_service_for_direct_injection_throws()
    {
        var services = new ServiceCollection();

        Action<ConfigurationScopedServiceBuilder<TestOptions, DisposableTestService>> configure = b => b.UseFactory((_, o) => new DisposableTestService(o));

        var ex = Assert.Throws<InvalidOperationException>(() => services.AddConfigurationScoped(configure));
        Assert.Contains("[ConfigurationScopedProxy]", ex.Message);
        Assert.Contains("ScopeFactoryOnly", ex.Message);
    }

    [Fact]
    public void Registering_a_disposable_implementation_under_an_unmarked_interface_throws()
    {
        var services = new ServiceCollection();
        Action<ConfigurationScopedServiceBuilder<TestOptions, DisposableTestService>> configure = b => b.UseFactory((_, o) => new DisposableTestService(o));

        var ex = Assert.Throws<InvalidOperationException>(() => services.AddConfigurationScoped<TestOptions, ITestService, DisposableTestService>(configure));
        Assert.Contains("DisposableTestService is disposable", ex.Message);
    }

    [Fact]
    public async Task Without_direct_injection_only_the_accessor_and_scope_factory_are_registered()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, DisposableTestService>(b => b
            .UseFactory((_, o) => new DisposableTestService(o))
            .ScopeFactoryOnly()));

        using var scope = host.Provider.CreateScope();
        Assert.Null(scope.ServiceProvider.GetService<DisposableTestService>());
        Assert.Equal(1, scope.ServiceProvider.GetRequiredService<IConfigurationScoped<DisposableTestService>>().Service.Value);
    }

    [Fact]
    public async Task A_factory_returning_a_disposable_subclass_is_refused_at_resolution()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, ITestService>(b => b
            .UseFactory((_, o) => new DisposableTestService(o))));

        using var scope = host.Provider.CreateScope();
        var ex = Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<ITestService>());
        Assert.Contains("returned a DisposableTestService", ex.Message);
    }

    [Fact]
    public async Task Non_disposable_service_can_still_be_injected_directly()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, TestService>((_, o) => new TestService(o)));

        using var scope = host.Provider.CreateScope();
        Assert.Equal(1, scope.ServiceProvider.GetRequiredService<TestService>().Value);
    }

    [Fact]
    public async Task Disposable_service_is_not_disposed_when_a_request_scope_ends()
    {
        await using var host = new TestHost(s => s.AddConfigurationScoped<TestOptions, DisposableTestService>(b => b.UseFactory((_, o) => new DisposableTestService(o)).ScopeFactoryOnly()));

        DisposableTestService first;
        using (var scope = host.Provider.CreateScope())
        {
            first = scope.ServiceProvider.GetRequiredService<IConfigurationScoped<DisposableTestService>>().Service;
        }

        await host.IdleAsync<DisposableTestService>();
        Assert.False(first.IsDisposed);

        using (var scope = host.Provider.CreateScope())
        {
            Assert.Same(first, await scope.ServiceProvider.GetRequiredService<IConfigurationScoped<DisposableTestService>>().GetServiceAsync());
        }
    }
}
