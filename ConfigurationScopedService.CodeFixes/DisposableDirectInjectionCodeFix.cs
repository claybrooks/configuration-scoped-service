using System.Collections.Generic;
using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Simplification;
using MBL.ConfigurationScopedService.Generators;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace MBL.ConfigurationScopedService.CodeFixes;

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(DisposableDirectInjectionCodeFix)), Shared]
public sealed class DisposableDirectInjectionCodeFix : CodeFixProvider
{
    private const string ScopeFactoryOnly = "ScopeFactoryOnly";

    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create("CSS010");

    public override FixAllProvider? GetFixAllProvider() => null;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        var model = await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
        if (root is null || model is null)
        {
            return;
        }

        var invocation = root.FindNode(context.Span, getInnermostNodeForTie: true).FirstAncestorOrSelf<InvocationExpressionSyntax>();
        if (invocation is null || model.GetSymbolInfo(invocation, context.CancellationToken).Symbol is not IMethodSymbol method)
        {
            return;
        }

        var service = Symbols.TypeArgument(method, "TService") as INamedTypeSymbol;
        var diagnostic = context.Diagnostics[0];

        if (service is { TypeKind: TypeKind.Interface } && DeclarationInSolution(context.Document.Project.Solution, service) is { } declaration)
        {
            context.RegisterCodeFix(
                CodeAction.Create(
                    $"Mark '{service.Name}' with [ConfigurationScopedProxy]",
                    ct => MarkInterfaceAsync(context.Document.Project.Solution, declaration, ct),
                    equivalenceKey: "MarkInterface"),
                diagnostic);
        }

        if (service is not null && !Symbols.ContainsTypeParameters(service))
        {
            context.RegisterCodeFix(
                CodeAction.Create(
                    $"Generate a wrapper for '{service.Name}' with [ConfigurationScopedProxy<{service.Name}>]",
                    ct => GenerateWrapperAsync(context.Document, model, invocation, service, ct),
                    equivalenceKey: "GenerateWrapper"),
                diagnostic);
        }

        if (OptOut(invocation, method, model) is { } rewritten)
        {
            context.RegisterCodeFix(
                CodeAction.Create(
                    $"Call {ScopeFactoryOnly}() and create instances explicitly",
                    ct => ReplaceAsync(context.Document, invocation, rewritten, ct),
                    equivalenceKey: "ScopeFactoryOnly"),
                diagnostic);
        }
    }

    // ---- mark the interface ----

    private static (Document Document, InterfaceDeclarationSyntax Syntax)? DeclarationInSolution(Solution solution, INamedTypeSymbol service)
    {
        foreach (var reference in service.OriginalDefinition.DeclaringSyntaxReferences)
        {
            if (solution.GetDocument(reference.SyntaxTree) is { } document && reference.GetSyntax() is InterfaceDeclarationSyntax syntax)
            {
                return (document, syntax);
            }
        }

        return null;
    }

    private static async Task<Solution> MarkInterfaceAsync(Solution solution, (Document Document, InterfaceDeclarationSyntax Syntax) declaration, CancellationToken cancellationToken)
    {
        if (await declaration.Document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not { } root)
        {
            return solution;
        }

        var syntax = root.GetCurrentNode(declaration.Syntax) ?? declaration.Syntax;

        var attribute = AttributeList(SingletonSeparatedList(Attribute(ParseName($"global::{Names.Namespace}.ConfigurationScopedProxy")
            .WithAdditionalAnnotations(Simplifier.Annotation, Simplifier.AddImportsAnnotation))));

        // Keep the declaration's leading trivia (doc comments, indentation) in front of the new attribute
        var leading = syntax.GetLeadingTrivia();
        var updated = syntax.WithoutLeadingTrivia()
            .WithAttributeLists(syntax.AttributeLists.Insert(0, attribute.WithTrailingTrivia(ElasticCarriageReturnLineFeed)))
            .WithLeadingTrivia(leading)
            .WithAdditionalAnnotations(Formatter.Annotation);

        var document = declaration.Document.WithSyntaxRoot(root.ReplaceNode(syntax, updated));
        document = await TidyAsync(document, cancellationToken).ConfigureAwait(false);
        return document.Project.Solution;
    }

    // ---- generate a wrapper ----

    private static async Task<Solution> GenerateWrapperAsync(Document document, SemanticModel model, InvocationExpressionSyntax invocation, INamedTypeSymbol service, CancellationToken cancellationToken)
    {
        // The wrapper goes next to the registration, in its namespace
        var enclosing = model.GetEnclosingSymbol(invocation.SpanStart, cancellationToken)?.ContainingNamespace;
        var ns = enclosing is null || enclosing.IsGlobalNamespace
            ? document.Project.DefaultNamespace
            : enclosing.ToDisplayString();

        var base_name = "Scoped" + (service.TypeKind == TypeKind.Interface && service.Name.Length > 1 && service.Name[0] == 'I' && char.IsUpper(service.Name[1])
            ? service.Name.Substring(1)
            : service.Name);

        var name = base_name;
        for (var i = 2; model.Compilation.GetTypeByMetadataName(string.IsNullOrEmpty(ns) ? name : ns + "." + name) is not null ||
                        document.Project.Documents.Any(d => d.Name == name + ".cs" && d.Folders.SequenceEqual(document.Folders)); i++)
        {
            name = base_name + i;
        }

        var target = service.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var body = document.Project.ParseOptions is CSharpParseOptions { LanguageVersion: < LanguageVersion.CSharp12 } ? "\r\n{\r\n}" : ";";
        var namespace_line = string.IsNullOrEmpty(ns) ? "" : $"namespace {ns};\r\n\r\n";
        var text = $"{namespace_line}[global::{Names.Namespace}.ConfigurationScopedProxy<{target}>]\r\npublic partial class {name}{body}\r\n";

        var tree = CSharpSyntaxTree.ParseText(text, (CSharpParseOptions?)document.Project.ParseOptions, cancellationToken: cancellationToken);
        var root = (await tree.GetRootAsync(cancellationToken).ConfigureAwait(false));
        var annotated = root.ReplaceNodes(
            root.DescendantNodes().OfType<NameSyntax>().Where(n => n is QualifiedNameSyntax or AliasQualifiedNameSyntax && n.Parent is not NameSyntax && n.Parent is not NamespaceDeclarationSyntax and not FileScopedNamespaceDeclarationSyntax),
            (_, n) => n.WithAdditionalAnnotations(Simplifier.Annotation, Simplifier.AddImportsAnnotation));

        // File scoped namespaces need C# 10
        if (!string.IsNullOrEmpty(ns) && document.Project.ParseOptions is CSharpParseOptions { LanguageVersion: < LanguageVersion.CSharp10 } options)
        {
            annotated = await CSharpSyntaxTree.ParseText(
                    $"namespace {ns}\r\n{{\r\n{text.Substring(namespace_line.Length)}}}\r\n",
                    options,
                    cancellationToken: cancellationToken)
                .GetRootAsync(cancellationToken);
        }

        var wrapper = document.Project.AddDocument(name + ".cs", annotated, document.Folders);
        wrapper = await TidyAsync(wrapper, cancellationToken).ConfigureAwait(false);
        return wrapper.Project.Solution;
    }

    // ---- ScopeFactoryOnly() ----

    private static InvocationExpressionSyntax? OptOut(InvocationExpressionSyntax invocation, IMethodSymbol method, SemanticModel model)
    {
        var parameters = method.Parameters;
        var arguments = invocation.ArgumentList.Arguments;

        IParameterSymbol? ParameterOf(ArgumentSyntax argument)
        {
            if (argument.NameColon is { } name_colon)
            {
                return parameters.FirstOrDefault(p => p.Name == name_colon.Name.Identifier.ValueText);
            }

            var index = arguments.IndexOf(argument);
            return index < parameters.Length ? parameters[index] : null;
        }

        foreach (var argument in arguments)
        {
            var parameter = ParameterOf(argument);
            if (parameter?.Type is not INamedTypeSymbol { Name: "Action" or "Func" } delegate_type)
            {
                continue;
            }

            if (delegate_type.Name == "Action")
            {
                var lambda = argument.Expression switch
                {
                    SimpleLambdaExpressionSyntax simple => (LambdaExpressionSyntax)simple,
                    ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters.Count: 1 } parenthesized => parenthesized,
                    _ => null,
                };

                if (lambda is null)
                {
                    return null;
                }

                var updated = AddOptOut(lambda, model);
                return updated is null ? null : invocation.ReplaceNode(lambda, updated);
            }

            // The factory shortcut: AddConfigurationScoped<O, T>(factory) becomes AddConfigurationScoped<O, T>(b => b.UseFactory(factory).ScopeFactoryOnly())
            var used = new HashSet<string>(argument.Expression.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken)).Select(t => t.ValueText));
            var builder = new[] { "b", "builder", "configure" }.First(n => !used.Contains(n));
            var configure = SimpleLambdaExpression(
                Parameter(Identifier(builder)),
                Chain(InvocationExpression(
                    MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, IdentifierName(builder), IdentifierName("UseFactory")),
                    ArgumentList(SingletonSeparatedList(Argument(argument.Expression.WithoutTrivia()))))));

            return invocation.ReplaceNode(argument, argument.WithExpression(configure.WithTriviaFrom(argument.Expression)));
        }

        // The configure delegate was omitted: pass one
        if (parameters.Any(p => p.IsOptional && p.Type is INamedTypeSymbol { Name: "Action" }))
        {
            var configure = SimpleLambdaExpression(Parameter(Identifier("b")), Chain(IdentifierName("b")));
            return invocation.WithArgumentList(invocation.ArgumentList.AddArguments(Argument(configure)));
        }

        return null;
    }

    private static LambdaExpressionSyntax? AddOptOut(LambdaExpressionSyntax lambda, SemanticModel model)
    {
        var parameter = lambda switch
        {
            SimpleLambdaExpressionSyntax simple => simple.Parameter,
            ParenthesizedLambdaExpressionSyntax parenthesized => parenthesized.ParameterList.Parameters[0],
            _ => null,
        };

        if (parameter is null || parameter.Identifier.ValueText is "_" or "")
        {
            return null;
        }

        var name = parameter.Identifier.ValueText;
        var statement = ExpressionStatement(Chain(IdentifierName(name)));

        if (lambda.ExpressionBody is { } body)
        {
            // b => b.UseX() chains; any other expression becomes the first statement of a block
            var type = model.GetTypeInfo(body).Type;
            var parameter_type = model.GetDeclaredSymbol(parameter) is IParameterSymbol p ? p.Type : null;
            if (type is not null && parameter_type is not null && SymbolEqualityComparer.Default.Equals(type, parameter_type))
            {
                return lambda.WithExpressionBody(Chain(body.WithoutTrailingTrivia()).WithTriviaFrom(body));
            }

            return lambda
                .WithExpressionBody(null)
                .WithBlock(Block(ExpressionStatement(body.WithoutTrivia()), statement))
                .WithAdditionalAnnotations(Formatter.Annotation);
        }

        if (lambda.Block is { } block)
        {
            return lambda.WithBlock(block.AddStatements(statement.WithAdditionalAnnotations(Formatter.Annotation)));
        }

        return null;
    }

    private static InvocationExpressionSyntax Chain(ExpressionSyntax builder) =>
        InvocationExpression(MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, builder, IdentifierName(ScopeFactoryOnly)));

    private static async Task<Document> ReplaceAsync(Document document, SyntaxNode original, SyntaxNode replacement, CancellationToken cancellationToken)
    {
        if (await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not { } root)
        {
            return document;
        }

        return await TidyAsync(document.WithSyntaxRoot(root.ReplaceNode(original, replacement.WithAdditionalAnnotations(Formatter.Annotation))), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<Document> TidyAsync(Document document, CancellationToken cancellationToken)
    {
        document = await ImportAdder.AddImportsAsync(document, Simplifier.AddImportsAnnotation, cancellationToken: cancellationToken).ConfigureAwait(false);
        document = await Simplifier.ReduceAsync(document, Simplifier.Annotation, cancellationToken: cancellationToken).ConfigureAwait(false);
        return await Formatter.FormatAsync(document, Formatter.Annotation, cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
