using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace MBL.ConfigurationScopedService.Generators;

// What an AddConfigurationScoped call registers, as far as can be told from the call itself and its configure lambda
internal sealed class RegistrationSite
{
    private RegistrationSite(ITypeSymbol service, ITypeSymbol? implementation, List<ITypeSymbol>? options, bool multiOptions, bool hasFactory, bool opaque, bool scopeFactoryOnly)
    {
        Service = service;
        Implementation = implementation;
        Options = options;
        MultiOptions = multiOptions;
        NeedsConstructor = !hasFactory && !opaque;
        ScopeFactoryOnly = scopeFactoryOnly;
    }

    public ITypeSymbol Service { get; }

    public ITypeSymbol? Implementation { get; }

    public List<ITypeSymbol>? Options { get; }

    public bool MultiOptions { get; }

    public bool NeedsConstructor { get; }

    // Opted out of direct injection, or configured by a delegate defined elsewhere, which can't be inspected
    public bool ScopeFactoryOnly { get; }

    public static RegistrationSite? Read(IInvocationOperation invocation)
    {
        var method = invocation.TargetMethod;
        if (!Symbols.IsRegistration(method) || Symbols.TypeArgument(method, "TService") is not { } service)
        {
            return null;
        }

        IAnonymousFunctionOperation? configure = null;
        bool has_factory = false, uninspectable = false;

        foreach (var argument in invocation.Arguments.Where(a => !a.IsImplicit && a.Value is not (ILiteralOperation or IDefaultValueOperation)))
        {
            switch (argument.Parameter?.Type)
            {
                case INamedTypeSymbol { Name: "Func" }:
                    has_factory = true;
                    break;
                case INamedTypeSymbol { Name: "Action" }:
                    configure = Symbols.Unwrap(argument.Value) as IAnonymousFunctionOperation;
                    uninspectable = configure is null;
                    break;
            }
        }

        var calls = configure?.Body.Descendants().OfType<IInvocationOperation>().Select(c => c.TargetMethod).ToList() ?? new List<IMethodSymbol>();
        has_factory |= calls.Any(c => c.Name is "UseFactory" or "UseAsyncFactory");
        var scope_factory_only = uninspectable || calls.Any(c => c.Name == "ScopeFactoryOnly");

        if (Symbols.TypeArgument(method, "TOptions") is { } single)
        {
            var implementation = Symbols.TypeArgument(method, "TImplementation") ?? service;
            return new RegistrationSite(service, implementation, new List<ITypeSymbol> { single }, false, has_factory, uninspectable && !has_factory, scope_factory_only);
        }

        // AddConfigurationScoped<TService>(b => b.WithOptions<A>().WithOptions<B>().UseImplementation<C>())
        var chosen = calls.LastOrDefault(c => c is { Name: "UseImplementation", TypeArguments.Length: 1 })?.TypeArguments[0];
        var options = configure?.Body.Descendants().OfType<IInvocationOperation>()
            .Where(c => c.TargetMethod is { Name: "WithOptions", TypeArguments.Length: 1 })
            .OrderBy(c => c.Syntax.Span.End)   // chained calls share their start: the innermost ends first
            .Select(c => c.TargetMethod.TypeArguments[0])
            .ToList();

        return new RegistrationSite(service, configure is null ? null : chosen ?? service, options, true, has_factory, configure is null, scope_factory_only);
    }
}
