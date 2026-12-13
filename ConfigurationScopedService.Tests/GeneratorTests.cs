using System.Collections.Immutable;
using MBL.ConfigurationScopedService.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace ConfigurationScopedService.Tests;

public class GeneratorTests
{
    private const string Usings = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using MBL.ConfigurationScopedService;
        using Microsoft.Extensions.DependencyInjection;

        """;

    internal static readonly MetadataReference[] References = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? throw new InvalidOperationException("The runtime did not report its assemblies."))
        .Split(Path.PathSeparator)
        .Where(p => p.EndsWith(".dll") && !Path.GetFileName(p).StartsWith("ConfigurationScopedService.Tests"))
        .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
        .ToArray();

    private static (Compilation Output, ImmutableArray<Diagnostic> Diagnostics) Compile(
        string source, DiagnosticSeverity minimum = DiagnosticSeverity.Warning, string name = "Consumer", params MetadataReference[] references)
    {
        var compilation = CSharpCompilation.Create(
            name,
            [CSharpSyntaxTree.ParseText(Usings + source, new CSharpParseOptions(LanguageVersion.Latest))],
            References.Concat(references),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        CSharpGeneratorDriver.Create(new ProxyGenerator()).RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

        var analyzers = ImmutableArray.Create<DiagnosticAnalyzer>(new ProxyAnalyzer(), new RegistrationAnalyzer(), new AccessorAnalyzer(), new DisposalAnalyzer());
        var diagnostics = output.WithAnalyzers(analyzers).GetAllDiagnosticsAsync().Result
            .Where(d => d.Severity >= minimum)
            .ToImmutableArray();

        return (output, diagnostics);
    }

    private static void AssertClean(ImmutableArray<Diagnostic> diagnostics) =>
        Assert.True(diagnostics.IsEmpty, string.Join(Environment.NewLine, diagnostics));

    // ---- Generator ----

    [Fact]
    public void Generates_a_proxy_that_compiles_cleanly_for_a_varied_interface()
    {
        var (output, diagnostics) = Compile("""
            namespace Consumer;

            public interface IBase { int Id { get; } void Reset(); }
            public interface IOther { void Reset(); }

            [ConfigurationScopedProxy]
            public interface IClient : IBase, IOther, IAsyncDisposable, IDisposable
            {
                event EventHandler<string>? Message;
                string? this[string key] { get; set; }
                bool TryRead([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value);
                T? Get<T>(string key);
                TStruct Read<TStruct>(in TStruct seed) where TStruct : struct;
                Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);
                ValueTask<int> CountAsync();
                Task<T> MapAsync<T>(Func<int, T> map) where T : class;
                Span<byte> Buffer(Span<byte> source);
                int @event(int @class);
                [Obsolete] void Old();
            }

            internal static class Outer
            {
                [ConfigurationScopedProxy]
                internal interface INested { string Name { get; } }
            }

            [ConfigurationScopedProxy]
            public interface IStore<TKey, TValue> where TKey : notnull where TValue : class, new()
            {
                TValue Load(TKey key);
            }
            """);

        AssertClean(diagnostics);

        var proxies = output.SyntaxTrees.Select(t => Path.GetFileName(t.FilePath)).Where(p => p.EndsWith(".g.cs")).ToList();
        Assert.Contains("Consumer.IClientConfigurationScopedProxy.g.cs", proxies);
        Assert.Contains("Consumer.Outer_INestedConfigurationScopedProxy.g.cs", proxies);
        Assert.Contains("Consumer.IStoreConfigurationScopedProxy_2.g.cs", proxies);
    }

    [Fact]
    public void Interfaces_in_the_global_namespace_are_supported()
    {
        var (output, diagnostics) = Compile("""
            [ConfigurationScopedProxy]
            public interface IGlobal { void Run(); }
            """);

        AssertClean(diagnostics);
        Assert.Contains(output.SyntaxTrees, t => t.FilePath.EndsWith("IGlobalConfigurationScopedProxy.g.cs"));
    }

    // ---- CSS001 / CSS002 ----

    [Fact]
    public void Members_that_cannot_be_forwarded_are_reported_and_no_proxy_is_generated()
    {
        var (output, diagnostics) = Compile("""
            [ConfigurationScopedProxy]
            public interface IBad
            {
                static abstract IBad Create();
                string Name { get; init; }
            }
            """);

        Assert.Equal(["CSS001", "CSS001"], diagnostics.Select(d => d.Id));
        Assert.DoesNotContain(output.SyntaxTrees, t => t.FilePath.EndsWith(".g.cs"));
    }

    [Fact]
    public void Static_virtual_members_with_a_default_body_need_nothing_from_the_proxy()
    {
        var (output, diagnostics) = Compile("""
            [ConfigurationScopedProxy]
            public interface IKinded
            {
                static virtual string Kind => "default";
                string Name { get; }
            }
            """);

        AssertClean(diagnostics);
        Assert.Contains(output.SyntaxTrees, t => t.FilePath.EndsWith("IKindedConfigurationScopedProxy.g.cs"));
    }

    [Fact]
    public void A_proxy_for_an_interface_with_events_is_disposable_and_detaches_its_handlers()
    {
        var (output, diagnostics) = Compile("""
            [ConfigurationScopedProxy]
            public interface INotifying { event EventHandler? Changed; }
            """);

        AssertClean(diagnostics);
        var proxy = output.SyntaxTrees.Single(t => t.FilePath.EndsWith("INotifyingConfigurationScopedProxy.g.cs")).ToString();
        Assert.Contains("global::System.IDisposable", proxy);
        Assert.Contains("__events.DetachAll();", proxy);
    }

    [Fact]
    public void A_registration_of_a_type_wrapped_in_a_library_registers_that_library_s_proxies()
    {
        var (library, library_diagnostics) = Compile("""
            namespace Lib;
            [ConfigurationScopedProxy<System.Net.Http.HttpClient>] public partial class LibHttp;
            """, name: "Lib");
        AssertClean(library_diagnostics);
        Assert.Contains("public static class ConfigurationScopedProxies_Lib", Generated(library, "ConfigurationScopedProxies.g.cs"));

        var (app, diagnostics) = Compile("""
            public sealed class Opt { }
            public static class Registration
            {
                public static void Register(IServiceCollection s) =>
                    s.AddConfigurationScoped<Opt, System.Net.Http.HttpClient>((_, _) => new System.Net.Http.HttpClient());
            }
            """, name: "App", references: library.ToMetadataReference());

        AssertClean(diagnostics);
        var registrations = Generated(app, "ConfigurationScopedRegistrations.g.cs");
        Assert.Contains("global::MBL.ConfigurationScopedService.Generated.ConfigurationScopedProxies_Lib.Register();", registrations);
    }

    [Fact]
    public void A_generic_interface_proxy_from_a_library_is_closed_where_it_is_registered()
    {
        var (library, library_diagnostics) = Compile("""
            namespace Lib;
            [ConfigurationScopedProxy] public interface IRepo<T> : IDisposable where T : struct { T Get(); }
            """, name: "Lib");
        AssertClean(library_diagnostics);

        var (app, diagnostics) = Compile("""
            public sealed class Opt { }
            public sealed class Repo : Lib.IRepo<int>
            {
                public Repo(Opt options) { }
                public int Get() => 1;
                public void Dispose() { }
            }
            public static class Registration
            {
                public static void Register(IServiceCollection s) => s.AddConfigurationScoped<Opt, Lib.IRepo<int>, Repo>();
            }
            """, name: "App", references: library.ToMetadataReference());

        AssertClean(diagnostics);
        Assert.Contains(
            "RegisterProxy<global::Lib.IRepo<int>>(global::MBL.ConfigurationScopedService.Generated.ConfigurationScopedProxies_Lib.Create_Lib_IRepo_1<int>);",
            Generated(app, "ConfigurationScopedRegistrations.g.cs"));
    }

    [Fact]
    public void Constructors_are_generated_for_every_kind_of_parameter()
    {
        var (output, diagnostics) = Compile("""
            public sealed class Opt { }
            public sealed class Other { }
            public enum Mode { A, B }
            public interface IDep { }

            public sealed class Service
            {
                public Service(Opt options) { }

                public Service(Opt options, IDep dep, [FromKeyedServices("k")] IDep keyed, [FromKeyedServices(Mode.B)] IDep by_enum,
                    [ServiceKey] object? key, Mode mode = Mode.B, double ratio = double.NaN, string? name = null, int? count = 3,
                    decimal price = 1.5m, char letter = 'x', string quoted = "a\"b") { }
            }

            public sealed class Preferred
            {
                public Preferred(Opt options, IDep dep) { }

                [ActivatorUtilitiesConstructor]
                public Preferred(Opt options) { }
            }

            public sealed class Multi
            {
                public Multi(Other other, IDep dep, Opt options) { }
            }

            public static class Registration
            {
                public static void Register(IServiceCollection s)
                {
                    s.AddConfigurationScoped<Opt, Service>();
                    s.AddKeyedConfigurationScoped<Opt, Preferred>("p");
                    s.AddConfigurationScoped<Multi>(b => b.WithOptions<Opt>().WithOptions<Other>());
                }
            }
            """);

        AssertClean(diagnostics);
        var registrations = Generated(output, "ConfigurationScopedRegistrations.g.cs");
        Assert.Contains("RegisterConstructor<global::Service, global::Opt>", registrations);
        Assert.Contains("GetRequiredKeyedService<global::IDep>(sp, \"k\")", registrations);
        Assert.Contains("GetRequiredKeyedService<global::IDep>(sp, (global::Mode)(1))", registrations);
        Assert.Contains("key is object", registrations);
        Assert.Contains("(global::Mode)(1)", registrations);
        Assert.Contains("global::System.Double.NaN", registrations);
        Assert.Contains("return new global::Service(o);", registrations);
        Assert.Contains("return new global::Preferred(o);", registrations);
        Assert.DoesNotContain("new global::Preferred(o, ", registrations);
        Assert.Contains("new global::Multi(o.Get<global::Other>(), global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<global::IDep>(sp), o.Get<global::Opt>())", registrations);
    }

    // ---- CSS014 ----

    [Fact]
    public void A_registration_whose_constructor_can_t_be_generated_is_reported()
    {
        var (_, diagnostics) = Compile("""
            public sealed class Opt { }

            public static class Registration
            {
                private sealed class Hidden { public Hidden(Opt o) { } }

                public static void Generic<T>(IServiceCollection s) where T : class => s.AddConfigurationScoped<Opt, T>();   // CSS014
                public static void WithFactory<T>(IServiceCollection s) where T : class, new() => s.AddConfigurationScoped<Opt, T>((_, _) => new T());
                public static void Private(IServiceCollection s) => s.AddConfigurationScoped<Opt, Hidden>();                 // CSS014
            }
            """);

        Assert.Equal(["CSS014", "CSS014"], diagnostics.Select(d => d.Id).ToArray());
        Assert.Contains("type parameters", diagnostics[0].GetMessage());
        Assert.Contains("isn't accessible", diagnostics[1].GetMessage());
    }

    private static string Generated(Compilation compilation, string file) =>
        compilation.SyntaxTrees.Single(t => t.FilePath.EndsWith(file)).ToString();

    // ---- CSS012 ----

    [Fact]
    public void A_service_that_cannot_receive_its_options_is_reported()
    {
        var (_, diagnostics) = Compile("""
            public sealed class Opt { }
            public sealed class Other { }
            public sealed class NoOptions { public NoOptions() { } }
            public sealed class TakesOptions { public TakesOptions(Opt o, IServiceProvider sp) { } }
            public sealed class TakesBase { public TakesBase(object o) { } }
            public sealed class TakesOne { public TakesOne(Opt o) { } }
            public interface IThing { }
            public abstract class AbstractThing { protected AbstractThing(Opt o) { } }

            public static class Registration
            {
                public static void Register(IServiceCollection s, Action<ConfigurationScopedServiceBuilder<Opt, NoOptions>> elsewhere)
                {
                    s.AddConfigurationScoped<Opt, NoOptions>();                                       // CSS012
                    s.AddKeyedConfigurationScoped<Opt, NoOptions>("k", b => b.DebounceChanges(TimeSpan.Zero)); // CSS012
                    s.AddConfigurationScoped<Opt, IThing>();                                          // CSS012
                    s.AddKeyedConfigurationScoped<Opt, AbstractThing>("a");                           // CSS012
                    s.AddConfigurationScoped<TakesOne>(b => b.WithOptions<Opt>().WithOptions<Other>()); // CSS012

                    s.AddConfigurationScoped<Opt, TakesOptions>();
                    s.AddConfigurationScoped<Opt, TakesBase>();
                    s.AddKeyedConfigurationScoped<Opt, NoOptions>("f", b => b.UseFactory((_, _) => new NoOptions()));
                    s.AddKeyedConfigurationScoped<Opt, NoOptions>("g", (_, _, _) => new NoOptions());
                    s.AddKeyedConfigurationScoped<Opt, NoOptions>("h", elsewhere);
                    s.AddConfigurationScoped<IThing>(b => b.WithOptions<Opt>().UseImplementation<TakesOneThing>());
                }
            }

            public sealed class TakesOneThing : IThing { public TakesOneThing(Opt o) { } }
            """);

        Assert.Equal(5, diagnostics.Count(d => d.Id == "CSS012"));
        Assert.All(diagnostics, d => Assert.Equal("CSS012", d.Id));
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("'NoOptions' cannot be built from its options: it has no public constructor taking Opt"));
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("no public constructor taking Opt and Other"));
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("'IThing' cannot be built from its options: it is an interface"));
    }

    // ---- CSS013 ----

    [Fact]
    public void Disposing_an_injected_proxy_or_the_shared_instance_is_reported()
    {
        var (_, diagnostics) = Compile("""
            namespace Consumer;

            [ConfigurationScopedProxy]
            public interface IClient : IDisposable { void Send(); }

            [ConfigurationScopedProxy<System.IO.MemoryStream>]
            public partial class ScopedStream;

            public sealed class Plain : IDisposable { public void Dispose() { } }

            public sealed class Consumer(IClient client, ScopedStream stream, IServiceProvider sp, IServiceScopeFactory<Plain> factory, Plain plain, IClient held) : IDisposable
            {
                private readonly IClient _client = held;

                public void Run()
                {
                    using var a = client;                                      // CSS013
                    using (stream) { }                                         // CSS013
                    sp.GetRequiredService<IClient>().Dispose();                // CSS013
                    ((IDisposable)_client).Dispose();                          // CSS013
                    using (var scope = factory.Create())
                    {
                        scope.Service.Dispose();                               // CSS013: the shared instance
                    }

                    using var mine = new Plain();
                    plain.Dispose();
                }

                public void Dispose() => _client.Dispose();                    // CSS013
            }
            """);

        Assert.Equal(6, diagnostics.Count(d => d.Id == "CSS013"));
        Assert.All(diagnostics, d => Assert.Equal("CSS013", d.Id));
        Assert.Contains(diagnostics, d => d.GetMessage().StartsWith("'scope.Service' is owned by the container or the configuration scope"));
    }

    [Fact]
    public void An_inaccessible_interface_is_reported()
    {
        var (_, diagnostics) = Compile("""
            public class Host
            {
                [ConfigurationScopedProxy]
                private interface IHidden { void Run(); }
            }
            """);

        Assert.Equal("CSS002", Assert.Single(diagnostics).Id);
    }

    // ---- CSS010 ----

    private const string Services = """
        public sealed class Options { }
        public sealed class Client : IClient, IDisposable { public Client() { } public Client(Options o) { } public void Dispose() { } }
        public sealed class Plain : IPlain { public Plain(Options o) { } }
        public interface IPlain { }
        [ConfigurationScopedProxy] public interface IClient { }
        public interface IUnmarked { }
        public sealed class Unmarked : IUnmarked, IAsyncDisposable { public Unmarked(Options o) { } public ValueTask DisposeAsync() => default; }

        """;

    [Theory]
    [InlineData("s.AddConfigurationScoped<Options, Client>();")]
    [InlineData("s.AddConfigurationScoped<Options, Client>((_, o) => new Client());")]
    [InlineData("s.AddConfigurationScoped<Options, Client>(b => b.DrainBeforeSwap(TimeSpan.FromSeconds(1)));")]
    [InlineData("s.AddConfigurationScoped<Options, IUnmarked, Unmarked>();")]
    [InlineData("s.AddKeyedConfigurationScoped<Options, Client>(\"key\");")]
    [InlineData("s.AddConfigurationScoped<Client>(b => b.WithOptions<Options>());")]
    public void Registering_a_disposable_service_for_direct_injection_is_an_error(string registration)
    {
        var (_, diagnostics) = Compile(Services + $"public static class Startup {{ public static void Configure(IServiceCollection s) {{ {registration} }} }}");

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("CSS010", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    [Theory]
    [InlineData("s.AddConfigurationScoped<Options, IClient, Client>();")]
    [InlineData("s.AddConfigurationScoped<Options, Client>(b => b.ScopeFactoryOnly());")]
    [InlineData("s.AddConfigurationScoped<Options, IUnmarked, Unmarked>(b => b.DrainBeforeSwap(TimeSpan.FromSeconds(1)).ScopeFactoryOnly());")]
    [InlineData("s.AddConfigurationScoped<Client>(b => b.WithOptions<Options>().ScopeFactoryOnly());")]
    [InlineData("s.AddConfigurationScoped<Options, IPlain, Plain>();")]
    [InlineData("Action<ConfigurationScopedServiceBuilder<Options, Client>> configure = b => { }; s.AddConfigurationScoped(configure);")]
    public void Proxied_opted_out_non_disposable_and_uninspectable_registrations_are_not_reported(string registration)
    {
        var (_, diagnostics) = Compile(Services + $"public static class Startup {{ public static void Configure(IServiceCollection s) {{ {registration} }} }}");

        AssertClean(diagnostics);
    }

    // ---- [ConfigurationScopedProxy<T>] ----

    [Fact]
    public void Wrappers_for_real_library_types_compile_cleanly()
    {
        var (output, diagnostics) = Compile("""
            namespace Consumer;

            [ConfigurationScopedProxy<System.Net.Http.HttpClient>]
            public partial class ScopedHttpClient;

            [ConfigurationScopedProxy<System.IO.MemoryStream>]
            internal partial class ScopedStream;

            [ConfigurationScopedProxy<System.Collections.Generic.Dictionary<string, int>>]
            public partial class ScopedLookup;

            [ConfigurationScopedProxy<System.IServiceProvider>]
            public partial class ScopedProvider;
            """);

        AssertClean(diagnostics);
        Assert.Contains(output.SyntaxTrees, t => t.FilePath.EndsWith("Consumer.ScopedHttpClient.ConfigurationScopedProxy.g.cs"));
    }

    [Fact]
    public void Members_a_wrapper_cannot_forward_are_reported_as_warnings()
    {
        var (_, diagnostics) = Compile("""
            [ConfigurationScopedProxy<System.Text.StringBuilder>]
            public partial class ScopedBuilder;
            """);

        Assert.NotEmpty(diagnostics);
        Assert.All(diagnostics, d => Assert.Equal("CSS004", d.Id));
        Assert.All(diagnostics, d => Assert.Equal(DiagnosticSeverity.Warning, d.Severity));
    }

    [Fact]
    public void Class_wrappers_forward_the_extensions_in_scope_where_they_are_declared()
    {
        var (output, diagnostics) = Compile("""
            using System.Linq;
            using System.Net.Http;
            using System.Net.Http.Json;

            namespace Consumer;

            [ConfigurationScopedProxy<HttpClient>]
            public partial class ScopedHttpClient;

            [ConfigurationScopedProxy<System.Collections.Generic.List<int>>]
            public partial class ScopedList;

            public static class ClientExtensions
            {
                public static string Describe(this HttpClient client, string prefix = "client") => prefix;
                internal static int Secret(this HttpClient client) => 1;
                public static T Pass<T>(this T value) => value;

                // Same signature as an instance member, which wins
                public static Task<string> GetStringAsync(this HttpClient client, string? requestUri) => Task.FromResult("");

                extension(HttpClient client)
                {
                    public string Label => "label";
                    public TValue Wrap<TValue>(TValue value) => value;
                }
            }

            public static class Usage
            {
                public static async Task Run(ScopedHttpClient http)
                {
                    int value = await http.GetFromJsonAsync<int>("numbers/1");
                    var response = await http.PostAsJsonAsync("numbers", 1, CancellationToken.None);
                    string described = http.Describe();
                    int secret = http.Secret();
                    string label = http.Label;
                    int wrapped = http.Wrap(5);
                    string text = await http.GetStringAsync("text");
                }
            }
            """);

        AssertClean(diagnostics);
        var client = output.SyntaxTrees.Single(t => t.FilePath.EndsWith("Consumer.ScopedHttpClient.ConfigurationScopedProxy.g.cs")).ToString();
        var list = output.SyntaxTrees.Single(t => t.FilePath.EndsWith("Consumer.ScopedList.ConfigurationScopedProxy.g.cs")).ToString();

        Assert.Contains("internal int Secret()", client);
        Assert.DoesNotContain(" Pass<", client);
        Assert.DoesNotContain(" Where<", list);   // LINQ extends IEnumerable<T>, an interface
    }

    [Fact]
    public void Extension_forwarding_can_be_turned_off()
    {
        var (output, diagnostics) = Compile("""
            using System.Net.Http.Json;

            [ConfigurationScopedProxy<System.Net.Http.HttpClient>(ForwardExtensions = false)]
            public partial class ScopedHttpClient;
            """);

        AssertClean(diagnostics);
        Assert.DoesNotContain("GetFromJsonAsync", output.SyntaxTrees.Single(t => t.FilePath.EndsWith("ScopedHttpClient.ConfigurationScopedProxy.g.cs")).ToString());
    }

    [Fact]
    public void Injecting_the_accessor_of_a_proxied_type_suggests_the_proxy()
    {
        var (_, diagnostics) = Compile("""
            using MBL.ConfigurationScopedService.Advanced;

            [ConfigurationScopedProxy] public interface IClient : IDisposable { }
            [ConfigurationScopedProxy<System.IO.MemoryStream>] public partial class ScopedStream;
            public interface IPlain { }

            public class Consumer(IConfigurationScoped<IClient> client, IConfigurationScoped<System.IO.MemoryStream> stream, IConfigurationScoped<IPlain> plain)
            {
                public Func<IConfigurationScoped<IClient>, int> Handler = (IConfigurationScoped<IClient> c) => 0;
            }
            """, DiagnosticSeverity.Info);

        var suggestions = diagnostics.Where(d => d.Id == "CSS011").Select(d => d.GetMessage()).ToList();
        Assert.Equal(3, suggestions.Count);
        Assert.Equal(2, suggestions.Count(m => m.Contains("inject 'IClient'")));
        Assert.Single(suggestions, m => m.Contains("inject 'ScopedStream'"));
        Assert.All(diagnostics.Where(d => d.Id == "CSS011"), d => Assert.Equal(DiagnosticSeverity.Info, d.Severity));
    }

    [Theory]
    [InlineData("[ConfigurationScopedProxy<System.IO.MemoryStream>] public class NotPartial { }")]
    [InlineData("[ConfigurationScopedProxy<System.IO.MemoryStream>] public static partial class Static { }")]
    [InlineData("[ConfigurationScopedProxy<System.IO.MemoryStream>] public partial class Generic<T> { }")]
    [InlineData("public partial class Outer { [ConfigurationScopedProxy<System.IO.MemoryStream>] public partial class Nested { } }")]
    [InlineData("[ConfigurationScopedProxy<System.DateTime>] public partial class Struct { }")]
    public void Unsupported_wrapper_classes_are_reported(string source)
    {
        var (output, diagnostics) = Compile(source);

        Assert.Contains(diagnostics, d => d.Id == "CSS003");
        Assert.DoesNotContain(output.SyntaxTrees, t => t.FilePath.EndsWith(".ConfigurationScopedProxy.g.cs"));
    }

    [Fact]
    public void A_type_with_two_proxies_is_reported()
    {
        var (_, diagnostics) = Compile("""
            [ConfigurationScopedProxy] public interface IOwn { }
            [ConfigurationScopedProxy<IOwn>] public partial class OwnWrapper;
            [ConfigurationScopedProxy<System.IO.MemoryStream>] public partial class First;
            [ConfigurationScopedProxy<System.IO.MemoryStream>] public partial class Second;
            """);

        Assert.Equal(2, diagnostics.Count(d => d.Id == "CSS005"));
    }

    [Theory]
    [InlineData("s.AddConfigurationScoped<Options, System.IO.MemoryStream>((_, o) => new System.IO.MemoryStream());")]
    [InlineData("s.AddConfigurationScoped<Options, IVendor, Vendor>();")]
    public void A_wrapper_satisfies_the_disposable_registration_rule(string registration)
    {
        var (_, diagnostics) = Compile($$"""
            public sealed class Options { }
            public interface IVendor : IDisposable { }
            public sealed class Vendor : IVendor { public Vendor(Options o) { } public void Dispose() { } }
            [ConfigurationScopedProxy<System.IO.MemoryStream>] public partial class ScopedStream;
            [ConfigurationScopedProxy<IVendor>] public partial class ScopedVendor;
            public static class Startup { public static void Configure(IServiceCollection s) { {{registration}} } }
            """);

        AssertClean(diagnostics);
    }
}
