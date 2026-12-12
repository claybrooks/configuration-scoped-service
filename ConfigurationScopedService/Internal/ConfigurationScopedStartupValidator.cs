using Microsoft.Extensions.Hosting;

namespace MBL.ConfigurationScopedService.Internal;

internal sealed class ConfigurationScopedStartupValidator(IServiceProvider root, IEnumerable<ConfigurationScopedRegistration> registrations) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var failures = new List<Exception>();

        foreach (var registration in registrations.Where(r => r.ValidateOnStart))
        {
            try
            {
                await registration.Resolve(root).WaitUntilReadyAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures.Add(ex);
            }
        }

        if (failures.Count > 0)
        {
            throw failures.Count == 1 ? failures[0] : new AggregateException("Several configuration scoped services failed to start.", failures);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
