using MBL.ConfigurationScopedService.Internal;

namespace MBL.ConfigurationScopedService;

public sealed class MultiOptionsConfigurationScopedServiceBuilder<TService>
    : ConfigurationScopedServiceBuilderBase<MultiOptionsConfigurationScopedServiceBuilder<TService>, OptionsSet, TService>
    where TService : class
{
    private readonly List<OptionsSource> _sources = [];

    internal IReadOnlyList<OptionsSource> Sources => _sources;
    internal Type ImplementationType { get; private set; } = typeof(TService);

    internal MultiOptionsConfigurationScopedServiceBuilder()
    {
    }

    public MultiOptionsConfigurationScopedServiceBuilder<TService> WithOptions<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(Internal.Trimming.Options)] TOptions>(string? name = null) where TOptions : class
    {
        var source = new OptionsSource<TOptions>(name);
        if (_sources.Any(s => s.OptionsType == source.OptionsType && s.Name == source.Name))
        {
            throw new InvalidOperationException($"{source.Describe()} has already been added.");
        }

        _sources.Add(source);
        return this;
    }

    public MultiOptionsConfigurationScopedServiceBuilder<TService> UseImplementation<TImplementation>() where TImplementation : class, TService
    {
        ImplementationType = typeof(TImplementation);
        return this;
    }

    internal Func<IServiceProvider, object?, OptionsSet, CancellationToken, ValueTask<TService>> Build()
    {
        if (_sources.Count == 0)
        {
            throw new InvalidOperationException($"The configuration scoped {typeof(TService).Name} does not depend on any options. Add at least one with WithOptions<TOptions>().");
        }

        if (Factory is not null)
        {
            return Factory;
        }

        // Options are matched to constructor parameters by type, so two instances of the same options type can't be told apart
        if (_sources.GroupBy(s => s.OptionsType).FirstOrDefault(g => g.Count() > 1) is { } duplicate)
        {
            throw new InvalidOperationException(
                $"The configuration scoped {typeof(TService).Name} depends on more than one {duplicate.Key.Name}, so they cannot be matched to constructor parameters by type. " +
                $"Use UseFactory and read each one with options.Get<{duplicate.Key.Name}>(name).");
        }

        var constructor = ConfigurationScopedProxies.RequireConstructor<Func<IServiceProvider, object?, OptionsSet, TService>>(typeof(TService), ImplementationType, _sources.Select(s => s.OptionsType).ToArray());
        return (sp, key, options, _) => new ValueTask<TService>(constructor(sp, key, options));
    }
}
