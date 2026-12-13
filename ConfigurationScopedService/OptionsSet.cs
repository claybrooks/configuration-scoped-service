using MBL.ConfigurationScopedService.Internal;
using Microsoft.Extensions.Options;

namespace MBL.ConfigurationScopedService;

public sealed class OptionsSet : IEquatable<OptionsSet>
{
    private readonly IReadOnlyList<OptionsSource> _sources;
    private readonly object[] _values;

    internal OptionsSet(IReadOnlyList<OptionsSource> sources, object[] values)
    {
        _sources = sources;
        _values = values;
    }

    public TOptions Get<TOptions>() where TOptions : class
    {
        var match = -1;
        var count = 0;

        for (var i = 0; i < _sources.Count; i++)
        {
            if (_sources[i].OptionsType != typeof(TOptions))
            {
                continue;
            }

            count++;
            if (count == 1 || _sources[i].Name == Options.DefaultName)
            {
                match = i;
            }
        }

        if (count == 0)
        {
            throw new InvalidOperationException($"This service does not depend on {typeof(TOptions).Name}. Add it with WithOptions<{typeof(TOptions).Name}>().");
        }

        if (count > 1 && _sources[match].Name != Options.DefaultName)
        {
            throw new InvalidOperationException($"This service depends on several named {typeof(TOptions).Name} instances. Use Get<{typeof(TOptions).Name}>(name).");
        }

        return (TOptions)_values[match];
    }

    public TOptions Get<TOptions>(string name) where TOptions : class
    {
        for (var i = 0; i < _sources.Count; i++)
        {
            if (_sources[i].OptionsType == typeof(TOptions) && _sources[i].Name == name)
            {
                return (TOptions)_values[i];
            }
        }

        throw new InvalidOperationException($"This service does not depend on {typeof(TOptions).Name} named '{name}'. Add it with WithOptions<{typeof(TOptions).Name}>(\"{name}\").");
    }

    public bool Equals(OptionsSet? other)
    {
        // object.Equals dispatches to the options type's own Equals (IEquatable / record equality when implemented)
        return other is not null && (ReferenceEquals(this, other) || (other._values.Length == _values.Length && _values.Zip(other._values, Equals).All(e => e)));
    }

    public override bool Equals(object? obj) => obj is OptionsSet other && Equals(other);

    public override int GetHashCode() => _values.Aggregate(17, (hash, value) => hash * 31 + (value?.GetHashCode() ?? 0));
}
