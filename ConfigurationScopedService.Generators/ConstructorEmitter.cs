using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace MBL.ConfigurationScopedService.Generators;

// Writes the code constructing a service without a factory, choosing the constructor as ActivatorUtilities would
internal static class ConstructorEmitter
{
    private const string DI = "global::Microsoft.Extensions.DependencyInjection.";

    public enum Outcome
    {
        Generated,
        NoConstructor,      // CSS012
        CannotGenerate,     // CSS014
    }

    public static Outcome Emit(ITypeSymbol implementation, IReadOnlyList<ITypeSymbol> options, bool multiOptions, Compilation compilation, out string code, out string problem)
    {
        code = problem = "";

        if (Symbols.ContainsTypeParameters(implementation) || options.Any(Symbols.ContainsTypeParameters))
        {
            problem = "the types are type parameters here, so the code constructing it can't be written; register it with concrete types, or call UseFactory";
            return Outcome.CannotGenerate;
        }

        // Several of one options type are refused at registration with their own message
        if (implementation is not INamedTypeSymbol { TypeKind: not TypeKind.Interface, IsAbstract: false, IsStatic: false } named ||
            options.Distinct(SymbolEqualityComparer.Default).Count() != options.Count)
        {
            return Outcome.NoConstructor;
        }

        var candidates = named.InstanceConstructors
            .Where(c => c.DeclaredAccessibility == Accessibility.Public)
            .Select(c => (Constructor: c, Map: Match(c, options, compilation)))
            .Where(c => c.Map is not null)
            .ToList();

        if (candidates.Count == 0)
        {
            return Outcome.NoConstructor;
        }

        if (candidates.Any(c => HasDIAttribute(c.Constructor, "ActivatorUtilitiesConstructorAttribute")))
        {
            candidates = candidates.Where(c => HasDIAttribute(c.Constructor, "ActivatorUtilitiesConstructorAttribute")).ToList();
        }

        var assembly = compilation.Assembly;
        if (!compilation.IsSymbolAccessibleWithin(named, assembly) || options.Any(o => !compilation.IsSymbolAccessibleWithin(o, assembly)))
        {
            problem = $"'{named.Name}' isn't accessible from code generated in this project; make it internal or public, or call UseFactory";
            return Outcome.CannotGenerate;
        }

        var written = new List<(string Create, List<string> Conditions)>();
        foreach (var (constructor, map) in candidates.OrderByDescending(c => c.Constructor.Parameters.Length))
        {
            var arguments = new List<string>();
            var conditions = new List<string>();
            string? unsupported = null;

            foreach (var parameter in constructor.Parameters)
            {
                unsupported = DoWriteArgument(parameter, map![parameter.Ordinal], options, multiOptions, $"__c{written.Count}p{parameter.Ordinal}", compilation, arguments, conditions);
                if (unsupported is not null)
                {
                    break;
                }
            }

            if (unsupported is not null)
            {
                problem = problem.Length == 0 ? unsupported : problem;
                continue;
            }

            written.Add(($"new {named.Display()}({string.Join(", ", arguments)})", conditions));
            if (conditions.Count == 0)
            {
                break;   // always usable: shorter constructors would never be chosen
            }
        }

        if (written.Count == 0)
        {
            return Outcome.CannotGenerate;
        }

        // One options type is passed as itself; several as the OptionsSet, each read by its type (they are all different)
        var sb = new StringBuilder(multiOptions
            ? $"{Names.Proxies}.RegisterConstructor<{named.Display()}>(new global::System.Type[] {{ {string.Join(", ", options.Select(o => $"typeof({o.Display()})"))} }}, static (sp, key, o) =>\n{{\n"
            : $"{Names.Proxies}.RegisterConstructor<{named.Display()}, {options[0].Display()}>(static (sp, key, o) =>\n{{\n");

        // The last one is the fallback, whose missing services then fail with the container's own message.  Only a choice
        // between constructors needs to ask which services are registered.
        if (written.Count > 1)
        {
            sb.Append($"    var services = sp.GetService(typeof({DI}IServiceProviderIsService)) as {DI}IServiceProviderIsService;\n");
        }

        foreach (var (create, conditions) in written.Take(written.Count - 1))
        {
            sb.Append($"    if (services is null || ({string.Join(" && ", conditions)}))\n    {{\n        return {create};\n    }}\n\n");
        }

        code = sb.Append($"    return {written[written.Count - 1].Create};\n}});").ToString();
        problem = "";
        return Outcome.Generated;
    }

    private static string? DoWriteArgument(IParameterSymbol parameter, int? option, IReadOnlyList<ITypeSymbol> options, bool multiOptions, string local, Compilation compilation, List<string> arguments, List<string> conditions)
    {
        var type = parameter.Type.Display();

        // A type pattern can't name a nullable value type; matching its underlying type gives the same result
        var pattern = parameter.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable ? nullable.TypeArguments[0].Display() : type;
        var fallback = Symbols.Constant(parameter.Type, parameter.HasExplicitDefaultValue ? parameter.ExplicitDefaultValue : null);

        if (parameter.RefKind != RefKind.None || parameter.Type.IsRefLikeType || parameter.Type is IPointerTypeSymbol or IFunctionPointerTypeSymbol)
        {
            return $"parameter '{parameter.Name}' can't be passed by generated code";
        }

        if (!compilation.IsSymbolAccessibleWithin(parameter.Type, compilation.Assembly))
        {
            return $"the type of parameter '{parameter.Name}' isn't accessible from code generated in this project";
        }

        if (option is { } index)
        {
            arguments.Add(multiOptions ? $"o.Get<{options[index].Display()}>()" : "o");
        }
        else if (HasDIAttribute(parameter, "ServiceKeyAttribute"))
        {
            arguments.Add($"key is {pattern} {local} ? {local} : default({type})");
        }
        else if (parameter.GetAttributes().FirstOrDefault(a => IsDIAttribute(a, "FromKeyedServicesAttribute")) is { } keyed)
        {
            if ((keyed.ConstructorArguments.Length == 0 ? "key" : Literal(keyed.ConstructorArguments[0])) is not { } service_key)
            {
                return $"the key of parameter '{parameter.Name}' can't be written as a constant";
            }

            if (parameter.HasExplicitDefaultValue)
            {
                arguments.Add($"(sp as {DI}IKeyedServiceProvider)?.GetKeyedService(typeof({type}), {service_key}) is {pattern} {local} ? {local} : {fallback}");
            }
            else
            {
                arguments.Add($"{DI}ServiceProviderKeyedServiceExtensions.GetRequiredKeyedService<{type}>(sp, {service_key})");
                conditions.Add($"((services as {DI}IServiceProviderIsKeyedService)?.IsKeyedService(typeof({type}), {service_key}) ?? true)");
            }
        }
        else if (parameter.HasExplicitDefaultValue)
        {
            arguments.Add($"sp.GetService(typeof({type})) is {pattern} {local} ? {local} : {fallback}");
        }
        else
        {
            arguments.Add($"{DI}ServiceProviderServiceExtensions.GetRequiredService<{type}>(sp)");
            conditions.Add($"services.IsService(typeof({type}))");
        }

        return null;
    }

    // Which parameter each options value goes to, or null when one has nowhere to go
    private static int?[]? Match(IMethodSymbol constructor, IReadOnlyList<ITypeSymbol> options, Compilation compilation)
    {
        var map = new int?[constructor.Parameters.Length];
        for (var o = 0; o < options.Count; o++)
        {
            var index = constructor.Parameters.FirstOrDefault(p => map[p.Ordinal] is null &&
                compilation.ClassifyCommonConversion(options[o], p.Type) is { IsIdentity: true } or { IsReference: true, IsImplicit: true })?.Ordinal;
            if (index is null)
            {
                return null;
            }

            map[index.Value] = o;
        }

        return map;
    }

    private static bool HasDIAttribute(ISymbol symbol, string name) => symbol.GetAttributes().Any(a => IsDIAttribute(a, name));

    private static bool IsDIAttribute(AttributeData attribute, string name) =>
        attribute.AttributeClass?.Name == name && attribute.AttributeClass.ContainingNamespace?.ToDisplayString() == "Microsoft.Extensions.DependencyInjection";

    private static string? Literal(TypedConstant constant) => constant switch
    {
        { IsNull: true } => "null",
        { Kind: TypedConstantKind.Primitive, Value: { } value } => SymbolDisplay.FormatPrimitive(value, quoteStrings: true, useHexadecimalNumbers: false),
        { Kind: TypedConstantKind.Enum, Type: { } type, Value: { } value } => Symbols.Constant(type, value),
        { Kind: TypedConstantKind.Type, Value: ITypeSymbol type } => $"typeof({type.Display()})",
        _ => null,
    };
}
