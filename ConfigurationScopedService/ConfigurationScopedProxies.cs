using System.Collections.Concurrent;
using System.ComponentModel;
using MBL.ConfigurationScopedService.Advanced;

namespace MBL.ConfigurationScopedService;

// Called by generated code from module initializers; the library looks up what was registered instead of using reflection
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ConfigurationScopedProxies
{
    private static readonly ConcurrentDictionary<Type, (Type? Wrapper, Delegate Create, Type? Conflict)> Proxies = new();
    private static readonly List<(Type Implementation, Type[] Options, Delegate Create)> Constructors = [];

    public static void RegisterProxy<TService>(Func<IConfigurationScoped<TService>, TService> create) where TService : class =>
        DoRegisterProxy(typeof(TService), null, create);

    public static void RegisterWrapper<TService, TWrapper>(Func<IConfigurationScoped<TService>, TWrapper> create)
        where TService : class
        where TWrapper : class =>
        DoRegisterProxy(typeof(TService), typeof(TWrapper), create);

    public static void RegisterConstructor<TImplementation, TOptions>(Func<IServiceProvider, object?, TOptions, TImplementation> create)
        where TImplementation : class =>
        DoRegisterConstructor(typeof(TImplementation), [typeof(TOptions)], create);

    public static void RegisterConstructor<TImplementation>(Type[] optionsTypes, Func<IServiceProvider, object?, OptionsSet, TImplementation> create)
        where TImplementation : class =>
        DoRegisterConstructor(typeof(TImplementation), (Type[])(optionsTypes ?? throw new ArgumentNullException(nameof(optionsTypes))).Clone(), create);

    internal static (Type? Wrapper, Delegate Create)? GetProxy(Type serviceType)
    {
        if (!Proxies.TryGetValue(serviceType, out var proxy))
        {
            return null;
        }

        if (proxy.Conflict is { } conflict)
        {
            throw new InvalidOperationException(
                $"{serviceType.Name} has two generated proxies, {(proxy.Wrapper ?? serviceType).Name} and {conflict.Name}. Keep one [ConfigurationScopedProxy] for each type.");
        }

        return (proxy.Wrapper, proxy.Create);
    }

    internal static TDelegate RequireConstructor<TDelegate>(Type serviceType, Type implementationType, Type[] optionsTypes) where TDelegate : Delegate
    {
        lock (Constructors)
        {
            foreach (var (implementation, options, create) in Constructors)
            {
                if (implementation == implementationType && create is TDelegate match &&
                    options.Length == optionsTypes.Length && optionsTypes.All(t => Array.IndexOf(options, t) >= 0))
                {
                    return match;
                }
            }
        }

        var subject = serviceType == implementationType ? implementationType.Name : $"{implementationType.Name} (registered as {serviceType.Name})";
        throw new InvalidOperationException(
            $"No generated constructor was found for {subject} taking {string.Join(" and ", optionsTypes.Select(t => t.Name))}. A service without a factory is constructed by code the " +
            "ConfigurationScopedService source generator writes where it is registered, so: give it a public constructor taking the options " +
            "(warning CSS012 points out the ones that can't), register it with concrete types rather than type parameters, in a project that " +
            "references the ConfigurationScopedService package (warning CSS014), and for several options pass the configure lambda at the " +
            "registration itself. Otherwise construct it yourself with UseFactory.");
    }

    // The same proxy is registered again by every assembly that uses it; two different wrappers are a conflict
    private static void DoRegisterProxy(Type serviceType, Type? wrapperType, Delegate create) =>
        Proxies.AddOrUpdate(
            serviceType ?? throw new ArgumentNullException(nameof(serviceType)),
            _ => (wrapperType, create ?? throw new ArgumentNullException(nameof(create)), null),
            (_, existing) => existing.Wrapper == wrapperType ? existing : existing with { Conflict = wrapperType ?? serviceType });

    private static void DoRegisterConstructor(Type implementationType, Type[] optionsTypes, Delegate create)
    {
        if (create is null) throw new ArgumentNullException(nameof(create));

        lock (Constructors)
        {
            Constructors.Add((implementationType, optionsTypes, create));
        }
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed class EventSubscriptions
    {
        private readonly object _gate = new();
        private List<(int EventId, Delegate Handler, Action Detach)>? _items = [];

        public void Add(int eventId, Delegate handler, Action detach)
        {
            lock (_gate)
            {
                if (_items is not null)
                {
                    _items.Add((eventId, handler, detach));
                    return;
                }
            }

            detach();
        }

        public void Remove(int eventId, Delegate handler)
        {
            lock (_gate)
            {
                var index = _items?.FindLastIndex(s => s.EventId == eventId && Equals(s.Handler, handler)) ?? -1;
                if (index >= 0)
                {
                    _items!.RemoveAt(index);
                }
            }
        }

        public void DetachAll()
        {
            List<(int, Delegate, Action Detach)>? items;
            lock (_gate)
            {
                (items, _items) = (_items, null);
            }

            List<Exception>? errors = null;
            for (var i = (items?.Count ?? 0) - 1; i >= 0; i--)
            {
                try
                {
                    items![i].Detach();
                }
                catch (Exception e)
                {
                    (errors ??= []).Add(e);
                }
            }

            if (errors is not null)
            {
                throw new AggregateException("Removing event handlers attached through a configuration scoped proxy failed.", errors);
            }
        }
    }
}
