using Microsoft.CodeAnalysis;

namespace MBL.ConfigurationScopedService.Generators;

// Everything that differs between the generator's builds.  The Roslyn 4.8 build (for SDKs before .NET 11) compiles the
// fallbacks; add a feature that needs a newer compiler here, so the rest of the code stays the same for both.
internal static class RoslynFeatures
{
    // A member of a C# 14 extension block, with the parameter it extends and the class declaring the block
    public static bool TryGetExtensionBlockMember(ISymbol symbol, out IParameterSymbol? receiver, out INamedTypeSymbol? container)
    {
#if ROSLYN5
        if (symbol is IMethodSymbol { MethodKind: MethodKind.Ordinary, IsStatic: false } or IPropertySymbol { IsIndexer: false, IsStatic: false } &&
            symbol.ContainingType is { IsExtension: true } block)
        {
            receiver = block.ExtensionParameter;
            container = block.ContainingType;
            return true;
        }
#endif
        receiver = null;
        container = null;
        return false;
    }

    public static bool IsExtensionBlock(ISymbol symbol) =>
#if ROSLYN5
        symbol is INamedTypeSymbol { IsExtension: true };
#else
        false;
#endif
}
