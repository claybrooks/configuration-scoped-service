using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace MBL.ConfigurationScopedService.Generators;

// Runs only in compilations that reference the library, with the proxies they can see
public abstract class ConfigurationScopedAnalyzer : DiagnosticAnalyzer
{
    private protected ConfigurationScopedAnalyzer(params DiagnosticDescriptor[] rules) => SupportedDiagnostics = ImmutableArray.Create(rules);

    public sealed override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; }

    public sealed override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (ProxyIndex.Create(start.Compilation) is { } index)
            {
                Start(start, index);
            }
        });
    }

    private protected abstract void Start(CompilationStartAnalysisContext start, ProxyIndex index);

    private protected static Location NameLocation(IInvocationOperation invocation) =>
        invocation.Syntax is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax member } ? member.Name.GetLocation() : invocation.Syntax.GetLocation();
}

// CSS001 - CSS005
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ProxyAnalyzer() : ConfigurationScopedAnalyzer(
    Diagnostics.UnsupportedMember, Diagnostics.UnsupportedInterface, Diagnostics.UnsupportedMarker, Diagnostics.MemberNotForwarded, Diagnostics.DuplicateProxy)
{
    private protected override void Start(CompilationStartAnalysisContext start, ProxyIndex index)
    {
        var attribute = start.Compilation.GetTypeByMetadataName(Names.ProxyAttribute);
        var marker_attribute = start.Compilation.GetTypeByMetadataName(Names.MarkerAttribute);
        var proxies = new ConcurrentDictionary<ITypeSymbol, ConcurrentBag<INamedTypeSymbol>>(SymbolEqualityComparer.Default);

        start.RegisterSymbolAction(ctx =>
        {
            var type = (INamedTypeSymbol)ctx.Symbol;

            foreach (var data in type.GetAttributes())
            {
                if (type.TypeKind == TypeKind.Interface && SymbolEqualityComparer.Default.Equals(data.AttributeClass, attribute))
                {
                    proxies.GetOrAdd(type, _ => new()).Add(type);
                    foreach (var (member, reason) in ProxyShape.GetProblems(type))
                    {
                        ctx.ReportDiagnostic(member is null
                            ? Diagnostic.Create(Diagnostics.UnsupportedInterface, type.Locations.FirstOrDefault(), type.Name, reason)
                            : Diagnostic.Create(Diagnostics.UnsupportedMember, member.Locations.FirstOrDefault(l => l.IsInSource) ?? type.Locations.FirstOrDefault(),
                                member.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), type.Name, reason));
                    }
                }
                else if (data.AttributeClass is { } attribute_class && SymbolEqualityComparer.Default.Equals(attribute_class.OriginalDefinition, marker_attribute) &&
                         attribute_class.TypeArguments.FirstOrDefault() is { } target)
                {
                    proxies.GetOrAdd(target, _ => new()).Add(type);
                    DoReportMarker(ctx, type, target, data.ApplicationSyntaxReference?.GetSyntax(ctx.CancellationToken).GetLocation() ?? type.Locations.FirstOrDefault());
                }
            }
        }, SymbolKind.NamedType);

        start.RegisterCompilationEndAction(end =>
        {
            foreach (var pair in proxies)
            {
                var declared = pair.Value.OrderBy(t => t.ToDisplayString()).ToList();
                foreach (var extra in declared.Skip(1))
                {
                    end.ReportDiagnostic(Diagnostic.Create(Diagnostics.DuplicateProxy, extra.Locations.FirstOrDefault(), pair.Key.ToDisplayString(), declared[0].ToDisplayString()));
                }
            }
        });
    }

    private static void DoReportMarker(SymbolAnalysisContext ctx, INamedTypeSymbol marker, ITypeSymbol target, Location? location)
    {
        foreach (var (member, reason) in ProxyShape.GetMarkerProblems(marker, target))
        {
            ctx.ReportDiagnostic(member is null
                ? Diagnostic.Create(Diagnostics.UnsupportedMarker, marker.Locations.FirstOrDefault(), marker.Name, reason)
                : Diagnostic.Create(Diagnostics.UnsupportedMember, location, member.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), target.Name, reason));
        }

        if (target is INamedTypeSymbol { TypeKind: TypeKind.Class } named)
        {
            var skipped = new List<(ISymbol? Member, string Reason)>();
            ProxyShape.GetClassMembers(named, marker.Name, skipped);
            foreach (var (member, reason) in skipped)
            {
                ctx.ReportDiagnostic(Diagnostic.Create(Diagnostics.MemberNotForwarded, location, member?.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), marker.Name, reason));
            }
        }
    }
}

// CSS010, CSS012, CSS014
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RegistrationAnalyzer() : ConfigurationScopedAnalyzer(
    Diagnostics.DisposableDirectInjection, Diagnostics.NoOptionsConstructor, Diagnostics.ConstructorNotGenerated)
{
    private protected override void Start(CompilationStartAnalysisContext start, ProxyIndex index) =>
        start.RegisterOperationAction(ctx =>
        {
            var invocation = (IInvocationOperation)ctx.Operation;
            if (RegistrationSite.Read(invocation) is not { } site)
            {
                return;
            }

            if (site is { NeedsConstructor: true, Implementation: { } implementation, Options: { Count: > 0 } options })
            {
                DoCheckConstructor(ctx, invocation, implementation, options, site.MultiOptions);
            }

            var service = site.Service;
            var implementation_type = Symbols.TypeArgument(invocation.TargetMethod, "TImplementation");
            var offender = Symbols.IsDisposable(service) ? service : implementation_type is not null && Symbols.IsDisposable(implementation_type) ? implementation_type : null;
            if (offender is not null && service is not ITypeParameterSymbol && index.GetInjectable(service) is null && !site.ScopeFactoryOnly)
            {
                ctx.ReportDiagnostic(Diagnostic.Create(Diagnostics.DisposableDirectInjection, NameLocation(invocation), offender.Name, service.Name));
            }
        }, OperationKind.Invocation);

    private static void DoCheckConstructor(OperationAnalysisContext ctx, IInvocationOperation invocation, ITypeSymbol implementation, List<ITypeSymbol> options, bool multiOptions)
    {
        var outcome = ConstructorEmitter.Emit(implementation, options, multiOptions, ctx.Compilation, out _, out var problem);

        if (outcome == ConstructorEmitter.Outcome.CannotGenerate)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(Diagnostics.ConstructorNotGenerated, NameLocation(invocation), implementation.Name, problem));
        }
        else if (outcome == ConstructorEmitter.Outcome.NoConstructor && implementation is INamedTypeSymbol named &&
                 options.Distinct(SymbolEqualityComparer.Default).Count() == options.Count)
        {
            var names = string.Join(" and ", options.Select(o => o.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
            problem = named.TypeKind == TypeKind.Interface || named.IsAbstract
                ? $"it is {(named.TypeKind == TypeKind.Interface ? "an interface" : "abstract")} and has no factory; register an implementation type or call UseFactory"
                : $"it has no public constructor taking {names}, which is how a service without a factory receives its options; add {(options.Count == 1 ? "a parameter" : "parameters")} for {names}, or call UseFactory";
            ctx.ReportDiagnostic(Diagnostic.Create(Diagnostics.NoOptionsConstructor, NameLocation(invocation), named.Name, problem));
        }
    }
}

// CSS011
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class AccessorAnalyzer() : ConfigurationScopedAnalyzer(Diagnostics.AccessorInjected)
{
    private protected override void Start(CompilationStartAnalysisContext start, ProxyIndex index)
    {
        var accessor = start.Compilation.GetTypeByMetadataName(Names.AccessorMetadata);

        start.RegisterSyntaxNodeAction(ctx =>
        {
            var syntax = (ParameterSyntax)ctx.Node;
            if (syntax.Type is not null && accessor is not null &&
                ctx.SemanticModel.GetDeclaredSymbol(syntax, ctx.CancellationToken)?.Type is INamedTypeSymbol type &&
                SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, accessor) &&
                type.TypeArguments[0] is var service && index.GetInjectable(service) is { } injectable)
            {
                ctx.ReportDiagnostic(Diagnostic.Create(Diagnostics.AccessorInjected, syntax.Type.GetLocation(),
                    service.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), injectable.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
            }
        }, SyntaxKind.Parameter);
    }
}

// CSS013
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class DisposalAnalyzer() : ConfigurationScopedAnalyzer(Diagnostics.ProxyDisposed)
{
    private protected override void Start(CompilationStartAnalysisContext start, ProxyIndex index)
    {
        void Check(OperationAnalysisContext ctx, IOperation? value)
        {
            while (value is IConversionOperation conversion)
            {
                value = conversion.Operand;
            }

            // The shared instance itself, from a scope or the accessor, is never the caller's to dispose, proxied or not
            var shared = value is IPropertyReferenceOperation { Property: { Name: "Service", ContainingType: { Name: "IServiceScope" or "IConfigurationScoped" } scope } } &&
                         scope.ContainingNamespace?.ToDisplayString() is Names.Namespace or Names.Namespace + ".Advanced";

            if (value?.Type is { } type && (shared || (IsFromContainer(value) && index.IsProxyType(type))))
            {
                ctx.ReportDiagnostic(Diagnostic.Create(Diagnostics.ProxyDisposed, value.Syntax.GetLocation(), value.Syntax.ToString()));
            }
        }

        start.RegisterOperationAction(ctx =>
        {
            var resources = ctx.Operation switch
            {
                IUsingOperation @using => @using.Resources,
                IUsingDeclarationOperation declaration => declaration.DeclarationGroup,
                _ => null,
            };

            if (resources is not IVariableDeclarationGroupOperation group)
            {
                Check(ctx, resources);
                return;
            }

            foreach (var declaration in group.Declarations)
            {
                foreach (var declarator in declaration.Declarators)
                {
                    Check(ctx, declarator.Initializer?.Value ?? declaration.Initializer?.Value);
                }
            }
        }, OperationKind.Using, OperationKind.UsingDeclaration);

        start.RegisterOperationAction(ctx =>
        {
            if (ctx.Operation is IInvocationOperation { TargetMethod: { Name: "Dispose" or "DisposeAsync", Parameters.Length: 0, IsStatic: false } } invocation)
            {
                Check(ctx, invocation.Instance);
            }
        }, OperationKind.Invocation);
    }

    private static bool IsFromContainer(IOperation value) => value is
        IParameterReferenceOperation or
        IFieldReferenceOperation or
        IPropertyReferenceOperation { Property.IsIndexer: false } or
        IInvocationOperation { TargetMethod.Name: "GetService" or "GetRequiredService" or "GetKeyedService" or "GetRequiredKeyedService" };
}
