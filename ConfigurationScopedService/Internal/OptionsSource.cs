using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MBL.ConfigurationScopedService.Internal;

internal abstract class OptionsSource(Type optionsType, string name)
{
    public Type OptionsType { get; } = optionsType;

    public string Name { get; } = name;

    public string Describe() => Name == Options.DefaultName ? OptionsType.Name : $"{OptionsType.Name} ('{Name}')";

    protected abstract bool IsEquatable(object value);

    protected abstract object GetCurrent(IServiceProvider serviceProvider);

    protected abstract IDisposable? Subscribe(IServiceProvider serviceProvider, Action<object> onChange);

    // Subscribes to every source, then delivers the current values: a change between the two is delivered twice and
    // ignored as a duplicate.  Only the section that changed is replaced, rather than re-reading the others, whose
    // monitors may not have refreshed yet during a multi-section reload.
    public static Func<Action<T>, Action> Feed<T>(IReadOnlyList<OptionsSource> sources, IServiceProvider serviceProvider, ILogger logger, Func<object[], T> compose)
    {
        foreach (var source in sources.GroupBy(s => s.OptionsType).Select(g => g.First()))
        {
            if (!source.IsEquatable(source.GetCurrent(serviceProvider)))
            {
                logger.LogWarning("{OptionsType} does not implement IEquatable<{OptionsTypeName}>. It is highly recommended to implement IEquatable<{OptionsTypeName}> on {OptionsTypeName} (or make it a record) to combat duplicate and unnecessary IOptionsMonitor change notifications.",
                    source.OptionsType, source.OptionsType.Name, source.OptionsType.Name, source.OptionsType.Name);
            }
        }

        return onChange =>
        {
            var gate = new object();
            var values = new object[sources.Count];
            var subscriptions = new List<IDisposable?>();

            lock (gate)
            {
                for (var i = 0; i < sources.Count; i++)
                {
                    var index = i;
                    subscriptions.Add(sources[i].Subscribe(serviceProvider, value =>
                    {
                        lock (gate)
                        {
                            values = (object[])values.Clone();
                            values[index] = value;
                            onChange(compose(values));
                        }
                    }));
                }

                values = sources.Select(s => s.GetCurrent(serviceProvider)).ToArray();
                onChange(compose(values));
            }

            return () => subscriptions.ForEach(s => s?.Dispose());
        };
    }
}

internal sealed class OptionsSource<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(Internal.Trimming.Options)] TOptions>(string? name)
    : OptionsSource(typeof(TOptions), name ?? Options.DefaultName) where TOptions : class
{
    protected override bool IsEquatable(object value) => value is IEquatable<TOptions>;

    protected override object GetCurrent(IServiceProvider serviceProvider) =>
        serviceProvider.GetRequiredService<IOptionsMonitor<TOptions>>().Get(Name);

    // IOptionsMonitor raises OnChange for every named instance of TOptions, so filter down to ours
    protected override IDisposable? Subscribe(IServiceProvider serviceProvider, Action<object> onChange) =>
        serviceProvider.GetRequiredService<IOptionsMonitor<TOptions>>().OnChange((value, name) =>
        {
            if (string.Equals(name ?? Options.DefaultName, Name, StringComparison.Ordinal))
            {
                onChange(value);
            }
        });
}
