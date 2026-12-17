using WreckfestController.Data;
using WreckfestController.Services.Voting;

namespace WreckfestController.Service;

/// <summary>
/// The controller's own start: the database, then the services that must exist from the
/// beginning. Registered before every other hosted service, so it runs first. A hosted
/// service, not code before the host starts, because the Windows service reports to the
/// Service Control Manager only when the host starts, and the SCM waits just 30 seconds:
/// a long migration must not be what makes it give up.
/// </summary>
internal sealed class StartupHostedService(
    DatabaseBootstrapper bootstrapper,
    IServiceProvider services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Never throws: a database that cannot be opened puts the controller in recovery mode,
        // which the API reports (503, degraded) and the gated hosted services wait out.
        StartupTrace.Write("Database: opening and migrating");
        bootstrapper.Run();
        StartupTrace.Write("Database: done");

        // Subscribes to the server's chat commands when created.
        services.GetRequiredService<VotingService>();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
