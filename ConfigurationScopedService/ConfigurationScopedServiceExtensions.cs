using System.Diagnostics.CodeAnalysis;
using MBL.ConfigurationScopedService.Advanced;
using MBL.ConfigurationScopedService.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MBL.ConfigurationScopedService;

public static class ConfigurationScopedServiceExtensions
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddConfigurationScoped<[DynamicallyAccessedMembers(Trimming.Options)] TOptions, TService>(Action<ConfigurationScopedServiceBuilder<TOptions, TService>>? configure = null)
            where TOptions : class
            where TService : class
            => services.AddConfigurationScoped<TOptions, TService, TService>(configure);

        public IServiceCollection AddConfigurationScoped<[DynamicallyAccessedMembers(Trimming.Options)] TOptions, TService, TImplementation>(Action<ConfigurationScopedServiceBuilder<TOptions, TImplementation>>? configure = null)
            where TOptions : class
            where TService : class
            where TImplementation : class, TService
            => services.DoAddSingleOptions<TOptions, TService, TImplementation>(isKeyed: false, serviceKey: null, configure);

        public IServiceCollection AddConfigurationScoped<[DynamicallyAccessedMembers(Trimming.Options)] TOptions, TService>(Func<IServiceProvider, TOptions, TService> factory)
            where TOptions : class
            where TService : class
            => services.AddConfigurationScoped<TOptions, TService>(b => b.UseFactory(factory));

        public IServiceCollection AddKeyedConfigurationScoped<[DynamicallyAccessedMembers(Trimming.Options)] TOptions, TService>(object serviceKey, Action<ConfigurationScopedServiceBuilder<TOptions, TService>>? configure = null)
            where TOptions : class
            where TService : class
            => services.AddKeyedConfigurationScoped<TOptions, TService, TService>(serviceKey, configure);

        public IServiceCollection AddKeyedConfigurationScoped<[DynamicallyAccessedMembers(Trimming.Options)] TOptions, TService, TImplementation>(object serviceKey, Action<ConfigurationScopedServiceBuilder<TOptions, TImplementation>>? configure = null)
            where TOptions : class
            where TService : class
            where TImplementation : class, TService
            => services.DoAddSingleOptions<TOptions, TService, TImplementation>(isKeyed: true, serviceKey, configure);

        public IServiceCollection AddKeyedConfigurationScoped<[DynamicallyAccessedMembers(Trimming.Options)] TOptions, TService>(object serviceKey, Func<IServiceProvider, object?, TOptions, TService> factory)
            where TOptions : class
            where TService : class
            => services.AddKeyedConfigurationScoped<TOptions, TService>(serviceKey, b => b.UseFactory(factory));

        public IServiceCollection AddConfigurationScoped<TService>(Action<MultiOptionsConfigurationScopedServiceBuilder<TService>> configure)
            where TService : class
            => services.DoAddMultiOptions(isKeyed: false, serviceKey: null, configure);

        public IServiceCollection AddKeyedConfigurationScoped<TService>(object serviceKey, Action<MultiOptionsConfigurationScopedServiceBuilder<TService>> configure)
            where TService : class
            => services.DoAddMultiOptions(isKeyed: true, serviceKey, configure);

        private IServiceCollection DoAddSingleOptions<[DynamicallyAccessedMembers(Trimming.Options)] TOptions, TService, TImplementation>(bool isKeyed, object? serviceKey, Action<ConfigurationScopedServiceBuilder<TOptions, TImplementation>>? configure)
            where TOptions : class
            where TService : class
            where TImplementation : class, TService
        {
            var builder = new ConfigurationScopedServiceBuilder<TOptions, TImplementation>();
            configure?.Invoke(builder);

            Func<IServiceProvider, object?, TOptions, CancellationToken, ValueTask<TService>> create;
            if (builder.Factory is { } factory)
            {
                create = async (sp, key, options, ct) => await factory(sp, key, options, ct).ConfigureAwait(false);
            }
            else
            {
                var constructor = ConfigurationScopedProxies.RequireConstructor<Func<IServiceProvider, object?, TOptions, TImplementation>>(typeof(TService), typeof(TImplementation), [typeof(TOptions)]);
                create = (sp, key, options, _) => new ValueTask<TService>(constructor(sp, key, options));
            }

            return services.DoRegister(isKeyed, serviceKey, builder.Settings, typeof(TImplementation), [new OptionsSource<TOptions>(builder.OptionsName)], values => (TOptions)values[0], create);
        }

        private IServiceCollection DoAddMultiOptions<TService>(bool isKeyed, object? serviceKey, Action<MultiOptionsConfigurationScopedServiceBuilder<TService>> configure)
            where TService : class
        {
            if (configure is null) throw new ArgumentNullException(nameof(configure));

            var builder = new MultiOptionsConfigurationScopedServiceBuilder<TService>();
            configure(builder);
            var create = builder.Build();
            var sources = builder.Sources.ToArray();

            return services.DoRegister(isKeyed, serviceKey, builder.Settings, builder.ImplementationType, sources, values => new OptionsSet(sources, values), create);
        }

        private IServiceCollection DoRegister<TOptions, TService>(
            bool isKeyed,
            object? serviceKey,
            ConfigurationScopeSettings settings,
            Type implementationType,
            OptionsSource[] sources,
            Func<object[], TOptions> compose,
            Func<IServiceProvider, object?, TOptions, CancellationToken, ValueTask<TService>> create)
            where TOptions : class
            where TService : class
        {
            if (isKeyed && serviceKey is null)
            {
                throw new ArgumentNullException(nameof(serviceKey), "A keyed configuration scoped service needs a non-null key. Use AddConfigurationScoped for an unkeyed registration.");
            }

            if (settings.DrainTimeout is not null && settings.MaxLiveInstances is not null)
            {
                throw new InvalidOperationException($"{typeof(TService).Name}: MaxLiveInstances has no effect with DrainBeforeSwap, which never has more than one instance alive. Use one or the other.");
            }

            var name = isKeyed ? $"{typeof(TService).Name} ['{serviceKey}']" : typeof(TService).Name;
            var direct = settings.DirectInjection;

            // A proxy for an interface implements it and is injected as the service; a wrapper for a class is injected as
            // itself, and the class too unless it is disposable
            var proxy = direct ? ConfigurationScopedProxies.GetProxy(typeof(TService)) : null;
            var wrapper = proxy?.Wrapper;
            var create_proxy = proxy?.Create as Func<IConfigurationScoped<TService>, object>;
            var disposable = new[] { typeof(TService), implementationType }.FirstOrDefault(t => typeof(IDisposable).IsAssignableFrom(t) || typeof(IAsyncDisposable).IsAssignableFrom(t));
            var register_service = direct && ((proxy is not null && wrapper is null) || disposable is null);

            // The container disposes whatever a scoped registration returns, so a disposable service is only injected
            // directly through its generated proxy (the analyzer reports this at compile time as CSS010)
            if (direct && proxy is null && disposable is not null)
            {
                throw new InvalidOperationException(
                    $"{disposable.Name} is disposable, so configuration scoped {name} cannot be injected directly: the container would dispose the shared " +
                    "instance when the first scope using it ends. Register it under an interface marked [ConfigurationScopedProxy] " +
                    $"(AddConfigurationScoped<TOptions, IYourInterface, {implementationType.Name}>()), declare a wrapper with " +
                    $"[ConfigurationScopedProxy<{typeof(TService).Name}>] on a partial class, or call ScopeFactoryOnly() and create instances " +
                    $"explicitly with IServiceScopeFactory<{typeof(TService).Name}>.");
            }

            bool Matches(ServiceDescriptor d, Type type) =>
                d.ServiceType == type && d.IsKeyedService == isKeyed && (!isKeyed || Equals(d.ServiceKey, serviceKey));

            if (services.Any(d => Matches(d, typeof(IServiceScopeFactory<TService>))))
            {
                throw new InvalidOperationException(isKeyed
                    ? $"A configuration scoped {typeof(TService).Name} is already registered with key '{serviceKey}'."
                    : $"A configuration scoped {typeof(TService).Name} is already registered. If multiple registrations are required, use AddKeyedConfigurationScoped.");
            }

            // Another registration of the service would either be ignored or silently take over, leaving consumers with an
            // instance that never reloads.  Those added after this one are checked when the manager is created.
            var owned = new List<Type> { typeof(IConfigurationScoped<TService>) };
            if (register_service) owned.Add(typeof(TService));
            if (wrapper is not null) owned.Add(wrapper);

            void ThrowIfConflicting(int allowed)
            {
                foreach (var type in owned)
                {
                    if (services.Where(d => Matches(d, type)).Skip(allowed).FirstOrDefault() is { } existing)
                    {
                        throw new InvalidOperationException(
                            $"{existing.ServiceType.Name} is already registered as {existing.Lifetime.ToString().ToLowerInvariant()}, so configuration scoped {name} " +
                            "would either be ignored or replaced by it, and consumers would get an instance that never reloads. Remove the other registration.");
                    }
                }
            }

            ThrowIfConflicting(allowed: 0);

            T Get<T>(IServiceProvider sp) where T : notnull => isKeyed ? sp.GetRequiredKeyedService<T>(serviceKey) : sp.GetRequiredService<T>();
            void Add(Type type, ServiceLifetime lifetime, Func<IServiceProvider, object> factory) =>
                services.Add(isKeyed ? new ServiceDescriptor(type, serviceKey, (sp, _) => factory(sp), lifetime) : new ServiceDescriptor(type, factory, lifetime));

            services.TryAddSingleton(sp => new ConfigurationScopedServiceDiagnostics(sp, sp.GetServices<ConfigurationScopedRegistration>()));
            services.TryAddSingleton<IConfigurationScopedServiceDiagnostics>(sp => sp.GetRequiredService<ConfigurationScopedServiceDiagnostics>());

            // The manager is registered under the scope factory interface only, so the container tracks (and disposes) it exactly once
            Add(typeof(IServiceScopeFactory<TService>), ServiceLifetime.Singleton, root =>
            {
                ThrowIfConflicting(allowed: 1);
                var logger = root.GetService<ILoggerFactory>()?.CreateLogger($"MBL.ConfigurationScopedService.{typeof(TService).Name}") ?? NullLogger.Instance;
                var factory_services = new FactoryServiceProvider(root, services, name);

                return new ConfigurationScopedServiceManager<TOptions, TService>(
                    string.Join(", ", sources.Select(s => s.Describe())),
                    serviceKey,
                    settings,
                    OptionsSource.Feed(sources, root, logger, compose),
                    (options, ct) => create(factory_services, serviceKey, options, ct),
                    factory_services,
                    root.GetService<TimeProvider>() ?? TimeProvider.System,
                    logger);
            });

            // The accessor takes its reference lazily, on first use, and the container disposes it (releasing that
            // reference) when the scope ends.  The container never sees the shared service as something it owns.
            Add(typeof(IConfigurationScoped<TService>), ServiceLifetime.Scoped, sp =>
            {
                // A scoped service resolved from the root (directly, or because a singleton depends on it) receives the
                // root provider.  The container only refuses this when scope validation is on, usually in Development only.
                if (ReferenceEquals(sp, sp.GetRequiredService<ConfigurationScopedServiceDiagnostics>().Root))
                {
                    throw new InvalidOperationException(
                        $"Configuration scoped {name} was resolved from the root service provider, either directly (e.g. app.Services.GetService) " +
                        "or by injecting it into a singleton or hosted service. It would hold one instance for the life of the application and never " +
                        $"see a configuration change. Inject IServiceScopeFactory<{typeof(TService).Name}> into singletons and create a " +
                        "scope per unit of work, or resolve the service from a scope (IServiceProvider.CreateScope()).");
                }

                return new ConfigurationScopeServiceAccessor<TService>(Get<IServiceScopeFactory<TService>>(sp));
            });

            // Direct injection hands the container either the proxy, whose disposal only ends its use in the scope, or the
            // shared instance itself, which must not be disposable
            if (register_service)
            {
                Add(typeof(TService), ServiceLifetime.Scoped, wrapper is null && create_proxy is not null
                    ? sp => create_proxy(Get<IConfigurationScoped<TService>>(sp))
                    : sp => EnsureNotDisposable(Get<IConfigurationScoped<TService>>(sp).Service));
            }

            if (wrapper is not null && create_proxy is not null)
            {
                Add(wrapper, ServiceLifetime.Scoped, sp => create_proxy(Get<IConfigurationScoped<TService>>(sp)));
            }

            services.AddSingleton(new ConfigurationScopedRegistration(settings.ValidateOnStart, sp => (IConfigurationScopedManager)Get<IServiceScopeFactory<TService>>(sp)));

            if (settings.ValidateOnStart)
            {
                services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, ConfigurationScopedStartupValidator>(sp =>
                    new ConfigurationScopedStartupValidator(sp, sp.GetServices<ConfigurationScopedRegistration>())));
            }

            return services;
        }
    }

    // Registration refuses disposable types, but a factory can still return a disposable subclass.  The container disposes
    // any disposable instance returned by a scoped factory when the scope ends, which would dispose it for every other consumer.
    private static TService EnsureNotDisposable<TService>(TService service) where TService : class =>
        service is not (IDisposable or IAsyncDisposable) ? service : throw new InvalidOperationException(
            $"The factory for {typeof(TService).Name} returned a {service.GetType().Name}, which is disposable and shared across scopes, so it cannot be " +
            $"injected directly: the container would dispose it at the end of the scope. Mark {typeof(TService).Name} [ConfigurationScopedProxy] if it is " +
            $"an interface, declare a wrapper with [ConfigurationScopedProxy<{typeof(TService).Name}>] on a partial class, or call ScopeFactoryOnly() " +
            $"and create instances explicitly with IServiceScopeFactory<{typeof(TService).Name}>.");
}
