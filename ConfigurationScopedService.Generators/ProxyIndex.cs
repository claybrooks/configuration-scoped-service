using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace MBL.ConfigurationScopedService.Generators;

// Every type with a proxy or wrapper visible to a compilation: its own, and those of the assemblies it references
internal sealed class ProxyIndex
{
    private readonly INamedTypeSymbol _proxyAttribute;
    private readonly Dictionary<ITypeSymbol, (ITypeSymbol Injectable, IAssemblySymbol Assembly)> _proxied = new(SymbolEqualityComparer.Default);
    private readonly HashSet<ITypeSymbol> _wrappers = new(SymbolEqualityComparer.Default);

    private ProxyIndex(INamedTypeSymbol proxyAttribute) => _proxyAttribute = proxyAttribute;

    public static ProxyIndex? Create(Compilation compilation)
    {
        if (compilation.GetTypeByMetadataName(Names.ProxyAttribute) is not { } proxy_attribute)
        {
            return null;
        }

        var index = new ProxyIndex(proxy_attribute);
        var proxy_type_attribute = compilation.GetTypeByMetadataName(Names.ProxyTypeAttribute);

        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols)
        {
            foreach (var data in assembly.GetAttributes())
            {
                if (SymbolEqualityComparer.Default.Equals(data.AttributeClass, proxy_type_attribute) && data.ConstructorArguments.Length == 2 &&
                    data.ConstructorArguments[0].Value is ITypeSymbol service && data.ConstructorArguments[1].Value is ITypeSymbol proxy)
                {
                    index.DoAdd(service, proxy, assembly);
                }
            }
        }

        if (compilation.GetTypeByMetadataName(Names.MarkerAttribute) is { } marker_attribute)
        {
            index.DoCollectMarkers(compilation.Assembly.GlobalNamespace, marker_attribute);
        }

        return index;
    }

    // The type to inject instead of the given one: the interface itself, or its wrapper
    public ITypeSymbol? GetInjectable(ITypeSymbol type)
    {
        if (_proxied.TryGetValue(type, out var proxied) || _proxied.TryGetValue(type.OriginalDefinition, out proxied))
        {
            return type.TypeKind == TypeKind.Interface ? type : proxied.Injectable;
        }

        return type.TypeKind == TypeKind.Interface &&
               type.OriginalDefinition.GetAttributes().Any(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, _proxyAttribute))
            ? type
            : null;
    }

    public bool IsGenericInterfaceProxy(ITypeSymbol type) =>
        type is INamedTypeSymbol { IsGenericType: true, TypeKind: TypeKind.Interface } && !_proxied.ContainsKey(type) && GetInjectable(type) is not null;

    public IAssemblySymbol? GetProxyAssembly(ITypeSymbol type) =>
        _proxied.TryGetValue(type, out var proxied) || _proxied.TryGetValue(type.OriginalDefinition, out proxied)
            ? proxied.Assembly
            : GetInjectable(type) is not null ? type.OriginalDefinition.ContainingAssembly : null;

    public bool IsProxyType(ITypeSymbol type) =>
        _wrappers.Contains(type) || (type.TypeKind == TypeKind.Interface && SymbolEqualityComparer.Default.Equals(GetInjectable(type), type));

    private void DoAdd(ITypeSymbol service, ITypeSymbol proxy, IAssemblySymbol assembly)
    {
        var is_interface = service.TypeKind == TypeKind.Interface;
        _proxied[service] = (is_interface ? service : proxy, assembly);
        if (!is_interface)
        {
            _wrappers.Add(proxy);
        }
    }

    private void DoCollectMarkers(INamespaceSymbol ns, INamedTypeSymbol markerAttribute)
    {
        foreach (var member in ns.GetMembers())
        {
            if (member is INamespaceSymbol child)
            {
                DoCollectMarkers(child, markerAttribute);
            }
            else if (member is INamedTypeSymbol { TypeKind: TypeKind.Class } type)
            {
                foreach (var data in type.GetAttributes())
                {
                    if (data.AttributeClass is { } attribute_class && SymbolEqualityComparer.Default.Equals(attribute_class.OriginalDefinition, markerAttribute) &&
                        attribute_class.TypeArguments.FirstOrDefault() is { } target)
                    {
                        DoAdd(target, type, type.ContainingAssembly);
                    }
                }
            }
        }
    }
}
