namespace MBL.ConfigurationScopedService;

public interface IServiceScope<out TService> : IDisposable
{
    TService Service { get; }
}
