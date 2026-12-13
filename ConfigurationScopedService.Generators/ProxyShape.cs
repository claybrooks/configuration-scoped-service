using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MBL.ConfigurationScopedService.Generators;

// The members a proxy or wrapper forwards, and what keeps one from being generated
internal static class ProxyShape
{
    public sealed class Extension(ISymbol symbol, INamedTypeSymbol container, bool isPublic)
    {
        public ISymbol Symbol { get; } = symbol;
        public INamedTypeSymbol Container { get; } = container;
        public bool IsPublic { get; } = isPublic;
        public bool IsClassic => Symbol is IMethodSymbol { ReducedFrom: not null };
    }

    private static readonly HashSet<string> ObjectMembers = new() { "Equals", "GetHashCode", "ToString", "GetType", "Finalize", "MemberwiseClone" };

    // ---- interfaces ----

    public static List<(INamedTypeSymbol Declaring, ISymbol Symbol)> GetMembers(INamedTypeSymbol root, List<(ISymbol? Member, string Reason)>? problems)
    {
        var members = new List<(INamedTypeSymbol, ISymbol)>();

        foreach (var declaring in new[] { root }.Concat(root.AllInterfaces).Where(i => !Symbols.IsDisposeInterface(i)))
        {
            foreach (var symbol in declaring.GetMembers())
            {
                if (symbol is not (IMethodSymbol { MethodKind: MethodKind.Ordinary } or IPropertySymbol or IEventSymbol))
                {
                    continue;
                }

                if (symbol.IsStatic || symbol.DeclaredAccessibility != Accessibility.Public)
                {
                    // Other static members, static virtual ones with a default body included, need nothing from the proxy
                    if (symbol.IsAbstract)
                    {
                        problems?.Add((symbol, symbol.IsStatic
                            ? "static abstract members belong to the implementing type, not to an instance the proxy can forward to"
                            : "non-public abstract members cannot be implemented by the generated proxy"));
                    }
                }
                else if (symbol is IPropertySymbol { SetMethod.IsInitOnly: true })
                {
                    problems?.Add((symbol, "init accessors can only be called during object initialization, so the proxy cannot forward them"));
                }
                else
                {
                    members.Add((declaring, symbol));
                }
            }
        }

        return members;
    }

    public static List<(ISymbol? Member, string Reason)> GetProblems(INamedTypeSymbol root)
    {
        var problems = new List<(ISymbol?, string)>();

        for (var outer = root.ContainingType; outer is not null; outer = outer.ContainingType)
        {
            if (outer.IsGenericType)
            {
                problems.Add((null, $"it is nested in generic type '{outer.Name}'; declare it outside the generic type"));
            }
        }

        for (var type = root; type is not null; type = type.ContainingType)
        {
            if (type.DeclaredAccessibility is Accessibility.Private or Accessibility.Protected or Accessibility.ProtectedAndInternal)
            {
                problems.Add((null, "it must be public or internal so the generated proxy can implement it"));
                break;
            }
        }

        GetMembers(root, problems);
        return problems;
    }

    // ---- wrappers ([ConfigurationScopedProxy<T>]) ----

    public static List<(ISymbol? Member, string Reason)> GetMarkerProblems(INamedTypeSymbol marker, ITypeSymbol target)
    {
        var problems = new List<(ISymbol?, string)>();

        if (marker.IsStatic || marker.IsAbstract || marker.IsRecord || marker.IsGenericType || marker.ContainingType is not null)
        {
            problems.Add((null, "the class must not be static, abstract, a record, generic or nested"));
        }

        if (marker.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is ClassDeclarationSyntax c && !c.Modifiers.Any(m => m.Text == "partial")))
        {
            problems.Add((null, "the class must be declared partial"));
        }

        if (target is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Interface, IsStatic: false } named)
        {
            problems.Add((null, $"'{target.ToDisplayString()}' must be a class or an interface"));
            return problems;
        }

        if (named.IsUnboundGenericType || named.TypeArguments.Any(a => a.TypeKind == TypeKind.TypeParameter))
        {
            problems.Add((null, $"'{target.ToDisplayString()}' must be a closed type"));
        }

        if (named.TypeKind == TypeKind.Interface)
        {
            GetMembers(named, problems);
        }

        return problems;
    }

    public static List<ISymbol> GetClassMembers(INamedTypeSymbol target, string hostName, List<(ISymbol? Member, string Reason)>? problems)
    {
        var members = new List<ISymbol>();
        var seen = new HashSet<string>();

        for (var type = target; type is not null && type.SpecialType != SpecialType.System_Object; type = type.BaseType)
        {
            foreach (var member in type.GetMembers())
            {
                if (member.IsStatic || member.DeclaredAccessibility != Accessibility.Public || member.IsImplicitlyDeclared ||
                    member is not (IMethodSymbol { MethodKind: MethodKind.Ordinary } or IPropertySymbol or IFieldSymbol { IsConst: false, IsFixedSizeBuffer: false } or IEventSymbol) ||
                    IsNeverForwarded(member) || !seen.Add(Key(member)) || Symbols.IsObsoleteError(member))
                {
                    continue;
                }

                if (member.Name == hostName)
                {
                    problems?.Add((member, $"a member cannot have the same name as the wrapper class '{hostName}'"));
                }
                else if (UsesPointers(member))
                {
                    problems?.Add((member, "members with pointer types are not forwarded"));
                }
                else
                {
                    members.Add(member);
                }
            }
        }

        return members;
    }

    public static (bool Getter, bool Setter) GetForwardedAccessors(IPropertySymbol property)
    {
        bool getter = false, setter = false;

        for (var p = property; p is not null; p = p.OverriddenProperty)
        {
            getter |= p.GetMethod is { DeclaredAccessibility: Accessibility.Public };
            setter |= p.SetMethod is { DeclaredAccessibility: Accessibility.Public, IsInitOnly: false };
        }

        return (getter, setter);
    }

    // Extensions callable on the wrapped class where the wrapper is declared, on that class or a base class only: those on
    // interfaces or type parameters apply to far more than the wrapped type
    public static List<Extension> GetExtensions(SemanticModel model, int position, INamedTypeSymbol target, INamedTypeSymbol marker, IEnumerable<ISymbol> forwarded)
    {
        var result = new List<Extension>();
        var keys = new HashSet<string>();
        var names = new HashSet<string>();   // property, field and event names: no method may share them
        var all_names = new HashSet<string>();

        foreach (var member in forwarded.Concat(marker.GetMembers().Where(m => !m.IsImplicitlyDeclared)))
        {
            keys.Add(Key(member));
            all_names.Add(member.Name);
            if (member is not IMethodSymbol)
            {
                names.Add(member.Name);
            }
        }

        foreach (var symbol in model.LookupSymbols(position, target, includeReducedExtensionMethods: true))
        {
            IParameterSymbol? receiver;
            INamedTypeSymbol? container;

            if (symbol is IMethodSymbol { MethodKind: MethodKind.ReducedExtension, ReducedFrom: { } reduced_from })
            {
                receiver = reduced_from.Parameters.FirstOrDefault();
                container = reduced_from.ContainingType;
            }
            else if (!RoslynFeatures.TryGetExtensionBlockMember(symbol, out receiver, out container))
            {
                continue;
            }

            // Instance members win, as they do in C#.  Two extensions with the same signature would be ambiguous at the
            // call site; the first found is kept.
            if (receiver is not { RefKind: RefKind.None, Type: INamedTypeSymbol { TypeKind: TypeKind.Class, SpecialType: not SpecialType.System_Object } } || container is null ||
                IsNeverForwarded(symbol) || symbol.Name == marker.Name || UsesPointers(symbol) || Symbols.IsObsoleteError(symbol) ||
                (symbol is IMethodSymbol ? names : all_names).Contains(symbol.Name) || !keys.Add(Key(symbol)))
            {
                continue;
            }

            all_names.Add(symbol.Name);
            if (symbol is IPropertySymbol)
            {
                names.Add(symbol.Name);
            }

            result.Add(new Extension(symbol, container, IsEffectivelyPublic(symbol) && IsEffectivelyPublic(container)));
        }

        return result;
    }

    // The wrapper's own disposal only ends its use in the scope; it must never dispose the shared instance
    private static bool IsNeverForwarded(ISymbol member) =>
        member is IMethodSymbol { Name: "Dispose" or "DisposeAsync", Parameters.Length: 0 } || ObjectMembers.Contains(member.Name);

    private static string Key(ISymbol member) => member switch
    {
        IMethodSymbol method => $"M:{method.Name}`{method.Arity}({string.Join(",", method.Parameters.Select(p => p.RefKind + " " + p.Type.ToDisplayString()))})",
        IPropertySymbol { IsIndexer: true } indexer => $"I:({string.Join(",", indexer.Parameters.Select(p => p.Type.ToDisplayString()))})",
        _ => "N:" + member.Name,
    };

    private static bool UsesPointers(ISymbol member)
    {
        static bool IsPointer(ITypeSymbol type) => type.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer;

        return member switch
        {
            IMethodSymbol method => IsPointer(method.ReturnType) || method.Parameters.Any(p => IsPointer(p.Type)),
            IPropertySymbol property => IsPointer(property.Type) || property.Parameters.Any(p => IsPointer(p.Type)),
            IFieldSymbol field => IsPointer(field.Type),
            _ => false,
        };
    }

    private static bool IsEffectivelyPublic(ISymbol symbol)
    {
        for (var s = symbol; s is not null and not INamespaceSymbol; s = s.ContainingSymbol)
        {
            if (!RoslynFeatures.IsExtensionBlock(s) && s.DeclaredAccessibility != Accessibility.Public)
            {
                return false;
            }
        }

        return true;
    }
}
