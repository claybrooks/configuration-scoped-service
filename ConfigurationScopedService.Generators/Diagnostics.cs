using Microsoft.CodeAnalysis;

namespace MBL.ConfigurationScopedService.Generators;

internal static class Diagnostics
{
    public static readonly DiagnosticDescriptor UnsupportedMember = Rule(
        "CSS001", DiagnosticSeverity.Error,
        "Member cannot be forwarded by a configuration scoped proxy",
        "'{0}' cannot be forwarded by the proxy generated for '{1}': {2}",
        "The proxy generated for an interface marked [ConfigurationScopedProxy] forwards every member to the instance pinned for the current scope. Static abstract members, init accessors and non-public abstract members cannot be forwarded.");

    public static readonly DiagnosticDescriptor UnsupportedInterface = Rule(
        "CSS002", DiagnosticSeverity.Error,
        "Interface cannot have a configuration scoped proxy",
        "No proxy can be generated for '{0}': {1}");

    public static readonly DiagnosticDescriptor UnsupportedMarker = Rule(
        "CSS003", DiagnosticSeverity.Error,
        "Class cannot be a configuration scoped wrapper",
        "'{0}' cannot be a configuration scoped wrapper: {1}",
        "A class marked [ConfigurationScopedProxy<T>] receives generated members, so it must be a partial, non-static, non-abstract, non-generic, top-level class, and T must be a closed class or interface type.");

    public static readonly DiagnosticDescriptor MemberNotForwarded = Rule(
        "CSS004", DiagnosticSeverity.Warning,
        "Member is not forwarded by the configuration scoped wrapper",
        "'{0}' is not forwarded by wrapper '{1}': {2}");

    public static readonly DiagnosticDescriptor DuplicateProxy = Rule(
        "CSS005", DiagnosticSeverity.Error,
        "Type has more than one configuration scoped proxy",
        "'{0}' already has a configuration scoped proxy ({1}); keep only one",
        tags: WellKnownDiagnosticTags.CompilationEnd);

    public static readonly DiagnosticDescriptor DisposableDirectInjection = Rule(
        "CSS010", DiagnosticSeverity.Error,
        "Disposable configuration scoped service registered for direct injection",
        "'{0}' is disposable, so configuration scoped '{1}' cannot be injected directly: the container would dispose the shared instance when the first scope using it ends. Register it under an interface marked [ConfigurationScopedProxy], declare a wrapper with [ConfigurationScopedProxy<{1}>] on a partial class, or call ScopeFactoryOnly() and create instances explicitly with IServiceScopeFactory<{1}>.",
        "A configuration scoped instance is shared by every scope with the same configuration. The container disposes whatever a scoped registration returns, so a disposable instance must be wrapped in a generated proxy, or registered with ScopeFactoryOnly() and used through IServiceScopeFactory<T>. The analyzer sees proxies declared in this project and the projects it references; if the wrapper lives in a project this one can't see (for example the application project, when this is a class library that registers services), the registration works at run time and the error can be lowered in .editorconfig: dotnet_diagnostic.CSS010.severity = warning (or none).");

    public static readonly DiagnosticDescriptor AccessorInjected = Rule(
        "CSS011", DiagnosticSeverity.Info,
        "Inject the generated proxy instead of IConfigurationScoped<T>",
        "'{0}' has a generated proxy: inject '{1}' instead of IConfigurationScoped<{0}>",
        "IConfigurationScoped<T> is the low-level accessor generated proxies are built on. When T has a proxy, inject the interface or wrapper instead; keep the accessor only where you need the actual instance, for example to pass it to code that requires T.");

    public static readonly DiagnosticDescriptor NoOptionsConstructor = Rule(
        "CSS012", DiagnosticSeverity.Warning,
        "Configuration scoped service cannot be built from its options",
        "'{0}' cannot be built from its options: {1}",
        "Without a factory, a configuration scoped service is created by passing its options to its constructor, so it is rebuilt from the new values when they change. It needs a public constructor with a parameter for each options type, or a factory (UseFactory or UseAsyncFactory). Registration throws when no constructor was generated.");

    public static readonly DiagnosticDescriptor ProxyDisposed = Rule(
        "CSS013", DiagnosticSeverity.Warning,
        "Do not dispose an injected configuration scoped proxy",
        "'{0}' is owned by the container or the configuration scope, not by this code; disposing it breaks it for the rest of the scope, for everything sharing it",
        "A proxy or wrapper injected by the container is shared by everything in its scope and disposed by the container when the scope ends. Disposing it yourself (a using statement or declaration, or calling Dispose) makes every later call in the scope throw ObjectDisposedException. It never disposes the configuration scoped instance itself, so there is nothing to clean up: remove the using or the Dispose call. Disposing the Service of an IServiceScope<T> or IConfigurationScoped<T> is reported too: that is the shared instance, which the library disposes once it is replaced and released; dispose the scope instead.");

    public static readonly DiagnosticDescriptor ConstructorNotGenerated = Rule(
        "CSS014", DiagnosticSeverity.Warning,
        "Code constructing the configuration scoped service can't be generated here",
        "The code constructing '{0}' can't be generated for this registration: {1}",
        "A configuration scoped service without a factory is constructed by code the source generator writes at its registration, so the library needs no reflection. The registration throws at run time when that code is missing.");

    private static DiagnosticDescriptor Rule(string id, DiagnosticSeverity severity, string title, string message, string? description = null, params string[] tags) =>
        new(id, title, message, "ConfigurationScopedService", severity, isEnabledByDefault: true, description, customTags: tags);
}
