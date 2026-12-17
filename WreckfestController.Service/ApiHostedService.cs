using WreckfestController.Services.Hosting;

namespace WreckfestController.Service;

/// <summary>
/// Starts the embedded API with the host and stops it with the host. Registered after the
/// controller's own hosted services, so it starts last. An API that fails to start (a bad
/// <c>Api</c> setting, a port in use) is logged and the service carries on: the game server
/// is still managed, and the reason is in the log.
/// </summary>
internal sealed class ApiHostedService(IApiServer api, ILogger<ApiHostedService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await api.StartAsync();
            StartupTrace.Write("API started");
        }
        catch (Exception ex)
        {
            // ApiServer has logged the details; say what it means for the service.
            logger.LogError(ex, "The API did not start; the service runs without it: {Reason}", api.StartError);
            StartupTrace.Write($"API did not start: {api.StartError ?? ex.Message}");
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (api.IsRunning)
        {
            await api.StopAsync();
        }
    }
}
