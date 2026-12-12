namespace MBL.ConfigurationScopedService;

public interface IServiceScopeFactory<TServiceType>
{
    Task<IServiceScope<TServiceType>> CreateAsync(CancellationToken cancellationToken = default);

    IServiceScope<TServiceType> Create(CancellationToken cancellationToken = default);
}
