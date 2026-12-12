using System.Collections.Immutable;
using MBL.ConfigurationScopedService.CodeFixes;
using MBL.ConfigurationScopedService.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace ConfigurationScopedService.Tests;

public class CodeFixTests
{
    private const string Usings = """
        using System;
        using MBL.ConfigurationScopedService;
        using Microsoft.Extensions.DependencyInjection;

        """;

    private const string Options = "public sealed class Opt { }\n";

    private static async Task<(Project Project, ImmutableArray<string> Titles)> FixAsync(string source, string? apply, string? otherFile = null)
    {
        using var workspace = new AdhocWorkspace();
        var project = workspace.AddProject(ProjectInfo.Create(
            ProjectId.CreateNewId(),
            VersionStamp.Default,
            "Consumer",
            "Consumer",
            LanguageNames.CSharp,
            compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable),
            parseOptions: new CSharpParseOptions(LanguageVersion.Latest),
            metadataReferences: GeneratorTests.References).WithDefaultNamespace("Consumer"));

        var document = workspace.AddDocument(project.Id, "Registration.cs", SourceText.From(Usings + source));
        if (otherFile is not null)
        {
            workspace.AddDocument(project.Id, "Other.cs", SourceText.From(Usings + otherFile));
        }

        project = workspace.CurrentSolution.GetProject(project.Id) ?? throw new InvalidOperationException("The project was not added.");
        var diagnostic = Assert.Single(await DiagnosticsAsync(project), d => d.Id == "CSS010");

        var actions = new List<CodeAction>();
        var fix = new DisposableDirectInjectionCodeFix();
        var context = new CodeFixContext(project.GetDocument(document.Id) ?? throw new InvalidOperationException("The document was not added."), diagnostic, (a, _) => actions.Add(a), CancellationToken.None);
        await fix.RegisterCodeFixesAsync(context);

        var titles = actions.Select(a => a.Title).ToImmutableArray();
        if (apply is null)
        {
            return (project, titles);
        }

        var action = actions.Single(a => a.Title.StartsWith(apply, StringComparison.Ordinal));
        var operations = await action.GetOperationsAsync(CancellationToken.None);
        var changed = operations.OfType<ApplyChangesOperation>().Single().ChangedSolution;
        return (changed.GetProject(project.Id) ?? throw new InvalidOperationException("The fix removed the project."), titles);
    }

    private static async Task<ImmutableArray<Diagnostic>> DiagnosticsAsync(Project project)
    {
        var compilation = await project.GetCompilationAsync() ?? throw new InvalidOperationException("The project has no compilation.");
        CSharpGeneratorDriver.Create(new ProxyGenerator()).RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        var analyzers = ImmutableArray.Create<DiagnosticAnalyzer>(new ProxyAnalyzer(), new RegistrationAnalyzer());
        return (await output.WithAnalyzers(analyzers).GetAllDiagnosticsAsync())
            .Where(d => d.Severity >= DiagnosticSeverity.Warning)
            .ToImmutableArray();
    }

    private static async Task AssertCleanAsync(Project project)
    {
        var diagnostics = await DiagnosticsAsync(project);
        Assert.True(diagnostics.IsEmpty, string.Join(Environment.NewLine, diagnostics));
    }

    private static async Task<string> TextAsync(Project project, string name) =>
        (await project.Documents.Single(d => d.Name == name).GetTextAsync()).ToString();

    [Fact]
    public async Task Offers_all_three_fixes_for_an_interface_declared_in_the_solution()
    {
        var (_, titles) = await FixAsync(Options + """
            public interface IClient : IDisposable { }
            public sealed class Client : IClient { public Client(Opt o) { } public void Dispose() { } }
            public static class Setup
            {
                public static void Register(IServiceCollection s) => s.AddConfigurationScoped<Opt, IClient, Client>();
            }
            """, apply: null);

        Assert.Equal(
            ["Mark 'IClient' with [ConfigurationScopedProxy]", "Generate a wrapper for 'IClient' with [ConfigurationScopedProxy<IClient>]", "Call ScopeFactoryOnly() and create instances explicitly"],
            titles.ToArray());
    }

    [Fact]
    public async Task Marking_the_interface_adds_the_attribute_to_its_declaration_in_another_file()
    {
        var (project, _) = await FixAsync("""
            namespace App;
            public static class Setup
            {
                public static void Register(IServiceCollection s) => s.AddConfigurationScoped<Opt, IClient, Client>();
            }
            """, "Mark", otherFile: """
            namespace App;
            public sealed class Opt { }
            /// <summary>A client.</summary>
            public interface IClient : IDisposable { void Send(); }
            public sealed class Client : IClient { public Client(Opt o) { } public void Send() { } public void Dispose() { } }
            """);

        var other = await TextAsync(project, "Other.cs");
        Assert.Contains("/// <summary>A client.</summary>\n[ConfigurationScopedProxy]\npublic interface IClient", other.Replace("\r\n", "\n"));
        await AssertCleanAsync(project);
    }

    [Fact]
    public async Task Generating_a_wrapper_adds_a_partial_class_next_to_the_registration()
    {
        var (project, titles) = await FixAsync(Options + """
            namespace App.Setup
            {
                public static class Registration
                {
                    public static void Register(IServiceCollection s) =>
                        s.AddConfigurationScoped<Opt, System.Net.Http.HttpClient>((_, o) => new System.Net.Http.HttpClient());
                }
            }
            """, "Generate");

        // A class from another library can't be marked
        Assert.DoesNotContain(titles, t => t.StartsWith("Mark", StringComparison.Ordinal));

        var wrapper = (await TextAsync(project, "ScopedHttpClient.cs")).Replace("\r\n", "\n");
        Assert.Contains("using System.Net.Http;", wrapper);
        Assert.Contains("namespace App.Setup;", wrapper);
        Assert.Contains("[ConfigurationScopedProxy<HttpClient>]\npublic partial class ScopedHttpClient;", wrapper);
        await AssertCleanAsync(project);
    }

    [Fact]
    public async Task A_generated_wrapper_gets_a_name_that_is_not_taken()
    {
        var (project, _) = await FixAsync("""
            namespace App;
            public sealed class Opt { }
            public sealed class ScopedHttpClient { }
            public static class Registration
            {
                public static void Register(IServiceCollection s) =>
                    s.AddConfigurationScoped<Opt, System.Net.Http.HttpClient>((_, o) => new System.Net.Http.HttpClient());
            }
            """, "Generate");

        Assert.Contains("public partial class ScopedHttpClient2;", await TextAsync(project, "ScopedHttpClient2.cs"));
        await AssertCleanAsync(project);
    }

    [Theory]
    [InlineData(
        "s.AddConfigurationScoped<Opt, Res>()",
        "s.AddConfigurationScoped<Opt, Res>(b => b.ScopeFactoryOnly())")]
    [InlineData(
        "s.AddConfigurationScoped<Opt, Res>(b => b.DebounceChanges(TimeSpan.FromSeconds(1)))",
        "s.AddConfigurationScoped<Opt, Res>(b => b.DebounceChanges(TimeSpan.FromSeconds(1)).ScopeFactoryOnly())")]
    [InlineData(
        "s.AddConfigurationScoped<Opt, Res>((_, o) => new Res())",
        "s.AddConfigurationScoped<Opt, Res>(b => b.UseFactory((_, o) => new Res()).ScopeFactoryOnly())")]
    [InlineData(
        "s.AddKeyedConfigurationScoped<Opt, Res>(\"k\")",
        "s.AddKeyedConfigurationScoped<Opt, Res>(\"k\", b => b.ScopeFactoryOnly())")]
    public async Task ScopeFactoryOnly_is_added_to_the_registration(string before, string after)
    {
        var (project, _) = await FixAsync(Options + $$"""
            public sealed class Res : IDisposable { public Res() { } public Res(Opt o) { } public void Dispose() { } }
            public static class Registration
            {
                public static void Register(IServiceCollection s) => {{before}};
            }
            """, "Call");

        Assert.Contains(after, await TextAsync(project, "Registration.cs"));
        await AssertCleanAsync(project);
    }

    [Fact]
    public async Task ScopeFactoryOnly_is_appended_to_a_block_bodied_configure_delegate()
    {
        var (project, _) = await FixAsync(Options + """
            public sealed class Res : IDisposable { public Res(Opt o) { } public void Dispose() { } }
            public static class Registration
            {
                public static void Register(IServiceCollection s)
                {
                    s.AddConfigurationScoped<Opt, Res>(builder =>
                    {
                        builder.DebounceChanges(TimeSpan.FromSeconds(1));
                    });
                }
            }
            """, "Call");

        Assert.Contains("builder.ScopeFactoryOnly();", await TextAsync(project, "Registration.cs"));
        await AssertCleanAsync(project);
    }
}
