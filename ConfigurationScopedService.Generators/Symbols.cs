using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Operations;

namespace MBL.ConfigurationScopedService.Generators;

internal static class Names
{
    public const string Namespace = "MBL.ConfigurationScopedService";
    public const string GeneratedNamespace = Namespace + ".Generated";
    public const string ProxyAttribute = Namespace + ".ConfigurationScopedProxyAttribute";
    public const string MarkerAttribute = Namespace + ".ConfigurationScopedProxyAttribute`1";
    public const string ProxyTypeAttribute = Namespace + ".ConfigurationScopedProxyTypeAttribute";
    public const string AccessorMetadata = Namespace + ".Advanced.IConfigurationScoped`1";
    public const string Accessor = "global::" + Namespace + ".Advanced.IConfigurationScoped";
    public const string Proxies = "global::" + Namespace + ".ConfigurationScopedProxies";
    public const string GeneratedCode = "[global::System.CodeDom.Compiler.GeneratedCode(\"MBL.ConfigurationScopedService.Generators\", \"2.0.0\")]";
    public const string Hidden = "[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]";

    public static string ProxyModule(IAssemblySymbol assembly) => "ConfigurationScopedProxies_" + Sanitize(assembly.Name);

    public static string FullProxyModule(IAssemblySymbol assembly) => $"global::{GeneratedNamespace}.{ProxyModule(assembly)}";

    public static string GenericProxyFactory(INamedTypeSymbol type)
    {
        var name = type.OriginalDefinition.MetadataName;
        for (var outer = type.ContainingType; outer is not null; outer = outer.ContainingType)
        {
            name = outer.MetadataName + "." + name;
        }

        return "Create_" + Sanitize(type.ContainingNamespace.IsGlobalNamespace ? name : type.ContainingNamespace.ToDisplayString() + "." + name);
    }

    private static string Sanitize(string text) => new(text.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
}

internal static class Symbols
{
    public static string Display(this ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    public static bool IsDisposeInterface(ITypeSymbol type) =>
        type is INamedTypeSymbol { Name: "IDisposable" or "IAsyncDisposable", Arity: 0, ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } };

    public static bool IsDisposable(ITypeSymbol type) => IsDisposeInterface(type) || type.AllInterfaces.Any(IsDisposeInterface);

    public static bool ContainsTypeParameters(ITypeSymbol type) => type switch
    {
        ITypeParameterSymbol => true,
        IArrayTypeSymbol array => ContainsTypeParameters(array.ElementType),
        INamedTypeSymbol named => named.TypeArguments.Any(ContainsTypeParameters) || (named.ContainingType is { } outer && ContainsTypeParameters(outer)),
        _ => false,
    };

    public static ITypeSymbol? TypeArgument(IMethodSymbol method, string name)
    {
        for (var i = 0; i < method.TypeParameters.Length; i++)
        {
            if (method.TypeParameters[i].Name == name)
            {
                return method.TypeArguments[i];
            }
        }

        return null;
    }

    public static bool IsRegistration(IMethodSymbol method)
    {
        if (method.Name is not ("AddConfigurationScoped" or "AddKeyedConfigurationScoped"))
        {
            return false;
        }

        for (var type = method.ContainingType; type is not null; type = type.ContainingType)
        {
            if (type.Name == "ConfigurationScopedServiceExtensions" && type.ContainingNamespace?.ToDisplayString() == Names.Namespace)
            {
                return true;
            }
        }

        return false;
    }

    public static IOperation Unwrap(IOperation value)
    {
        while (value is IConversionOperation or IDelegateCreationOperation)
        {
            value = value is IConversionOperation conversion ? conversion.Operand : ((IDelegateCreationOperation)value).Target;
        }

        return value;
    }

    public static bool IsObsoleteError(ISymbol member) =>
        member.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.ObsoleteAttribute" &&
                                        a.ConstructorArguments.Length == 2 && a.ConstructorArguments[1].Value is true);

    // A constant expression of the given type: a parameter's default value, or an attribute argument
    public static string Constant(ITypeSymbol type, object? value)
    {
        if (value is null)
        {
            return $"default({type.Display()})";
        }

        var cast = $"({(type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable ? nullable.TypeArguments[0] : type).Display()})";
        return value switch
        {
            double d when double.IsNaN(d) || double.IsInfinity(d) => $"{cast}global::System.Double.{(double.IsNaN(d) ? "NaN" : d > 0 ? "PositiveInfinity" : "NegativeInfinity")}",
            float f when float.IsNaN(f) || float.IsInfinity(f) => $"{cast}global::System.Single.{(float.IsNaN(f) ? "NaN" : f > 0 ? "PositiveInfinity" : "NegativeInfinity")}",
            decimal m => $"{cast}({m.ToString(CultureInfo.InvariantCulture)}m)",
            _ => $"{cast}({SymbolDisplay.FormatPrimitive(value, quoteStrings: true, useHexadecimalNumbers: false)})",
        };
    }
}
