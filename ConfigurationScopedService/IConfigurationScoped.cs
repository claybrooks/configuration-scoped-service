using System.ComponentModel;

namespace MBL.ConfigurationScopedService.Advanced;

[EditorBrowsable(EditorBrowsableState.Never)]
public interface IConfigurationScoped<TService>
{
    TService Service { get; }

    ValueTask<TService> GetServiceAsync(CancellationToken cancellationToken = default);
}
