using Microsoft.Extensions.DependencyInjection;

namespace MBL.ConfigurationScopedService.Internal;

// The provider factories receive: the root provider, refusing scoped services, which would be captured for the instance's lifetime
internal sealed class FactoryServiceProvider(IServiceProvider root, IServiceCollection services, string owner) : IServiceProvider, IKeyedServiceProvider, ISupportRequiredService
{
    public object? GetService(Type serviceType) => DoCheck(serviceType, null).GetService(serviceType);

    public object GetRequiredService(Type serviceType) => DoCheck(serviceType, null).GetRequiredService(serviceType);

    public object? GetKeyedService(Type serviceType, object? serviceKey) => (DoCheck(serviceType, serviceKey) as IKeyedServiceProvider)?.GetKeyedService(serviceType, serviceKey);

    public object GetRequiredKeyedService(Type serviceType, object? serviceKey) => DoCheck(serviceType, serviceKey).GetRequiredKeyedService(serviceType, serviceKey);

    private IServiceProvider DoCheck(Type serviceType, object? key)
    {
        IEnumerable<ServiceDescriptor> Registrations(Type type) => services.Where(d => d.ServiceType == type && Equals(d.IsKeyedService ? d.ServiceKey : null, key));

        // The last registration of a service type wins, as it does in the container; IEnumerable<T> resolves every registration of T
        var lifetime = Registrations(serviceType).LastOrDefault()?.Lifetime;
        if (lifetime is null && serviceType.IsGenericType)
        {
            var definition = serviceType.GetGenericTypeDefinition();
            lifetime = definition == typeof(IEnumerable<>)
                ? Registrations(serviceType.GetGenericArguments()[0]).Any(d => d.Lifetime == ServiceLifetime.Scoped) ? ServiceLifetime.Scoped : null
                : Registrations(definition).LastOrDefault()?.Lifetime;
        }

        return lifetime != ServiceLifetime.Scoped ? root : throw new InvalidOperationException(
            $"The factory for configuration scoped {owner} resolved {serviceType.Name}, which is registered as scoped. " +
            "Factories run outside any scope, so the instance would be shared by every scope for as long as the service " +
            $"lives. Register {serviceType.Name} as a singleton, or create a scope with IServiceProvider.CreateScope() inside the " +
            "factory if it is only needed while building.");
    }
}
