using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using WreckfestController.Data;
using WreckfestController.Models;
using WreckfestController.Services.Config;
using WreckfestController.Services.Cups;
using WreckfestController.Services.Hook;
using WreckfestController.Services.Publishing;
using WreckfestController.Services.Races;
using WreckfestController.Services.ServerControl;
using WreckfestController.Services.Tracking;
using WreckfestController.Services.Voting;

namespace WreckfestController.Services.Hosting;

/// <summary>
/// The controller's services, for any host that runs it: the desktop app today, the Windows
/// service later. A host adds its own logging providers and UI on top.
/// </summary>
public static class CoreServiceRegistration
{
    /// <param name="configuration">The startup settings (appsettings.json, user-settings.json).</param>
    /// <param name="environment">The host's environment, for appsettings.{Environment}.json.</param>
    /// <param name="exeDirectory">The folder of the running exe: shipped settings and relative paths.</param>
    public static IServiceCollection AddWreckfestControllerCore(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment,
        string exeDirectory)
    {
        // EF Core logs every SQL statement at Information, which buries the log. A more
        // specific Logging:LogLevel entry still wins.
        services.AddLogging(builder => builder.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning));

        services.AddSingleton<PlayerTracker>();
        services.AddSingleton<TrackChangeTracker>();
        services.AddSingleton<ServerInfoTracker>();
        services.AddSingleton<HubServerEventPublisher>();
        services.AddSingleton<IServerEventPublisher>(sp => sp.GetRequiredService<HubServerEventPublisher>());
        services.AddSingleton<ConfigService>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<CupStore>();
        services.AddSingleton<CupActivator>();
        services.AddSingleton<SmartRestartService>();
        services.AddSingleton<InjectedHookInputWriter>();
        services.AddSingleton<IServerInputWriter>(sp => sp.GetRequiredService<InjectedHookInputWriter>());
        services.AddSingleton<IInjectedHookOutputReader, InjectedHookOutputReader>();
        services.AddSingleton<ServerManager>();
        services.AddSingleton<SettingsService>();
        services.AddSingleton<IVotableTracks, CatalogueVotableTracks>();

        // Settings a person edits live in the database (Phase 3b). First-run values
        // come from the shipped appsettings.json alone, never user-settings.json.
        services.AddSingleton(new ShippedSettings(new ConfigurationBuilder()
            .SetBasePath(exeDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile($"appsettings.{environment.EnvironmentName}.json", optional: true)
            .Build()));
        services.AddSingleton<SettingsStore>();
        services.AddSingleton<ISettingsStore>(sp => sp.GetRequiredService<SettingsStore>());
        AddSettingsSection<WreckfestServerSettings>(services);
        AddSettingsSection<SteamCmdSettings>(services);
        AddSettingsSection<VoteSettings>(services);
        AddSettingsSection<PublicSiteSettings>(services);

        services.AddSingleton<VotingService>();

        // The controller's own database. The path is read once; changing it needs a restart.
        var databasePath = DatabasePath.Resolve(configuration, exeDirectory);
        services.AddDbContextFactory<ControllerDbContext>(
            options => ControllerDbContext.Configure(options, databasePath));
        services.AddSingleton(new DatabaseState(databasePath));

        // This controller's id among several on one PC, from the database path (#201).
        services.AddSingleton(new ControllerInstance(databasePath));
        services.AddSingleton<DatabaseBootstrapper>();

        services.AddSingleton<IApiServer, ApiServer>();

        // Hosted services. The scheduler waits while the database is unavailable (recovery mode).
        services.AddSingleton<CupSchedulerService>();
        services.AddHostedService<DatabaseGatedHostedService<CupSchedulerService>>();

        // The active cup's warmup, start and end, after the scheduler's restart (#204).
        services.AddSingleton(sp => new EventLoopControl(sp.GetRequiredService<ServerManager>()));
        services.AddSingleton(sp => new CupRunService(
            sp.GetRequiredService<CupStore>(),
            sp.GetRequiredService<ServerManager>(),
            sp.GetRequiredService<EventLoopControl>(),
            sp.GetRequiredService<ConfigService>(),
            sp.GetRequiredService<IServerEventPublisher>(),
            sp.GetRequiredService<TimeProvider>(),
            () => sp.GetRequiredService<SmartRestartService>().GetState() != SmartRestartState.Idle,
            sp.GetRequiredService<ILogger<CupRunService>>()));
        services.AddHostedService<DatabaseGatedHostedService<CupRunService>>();

        // Reattach to this controller's own server if it outlived the controller (#201).
        // Gated: the server path it checks against comes from the database.
        services.AddSingleton<StartupReattach>();
        services.AddSingleton<ServerReattachService>();
        services.AddHostedService<DatabaseGatedHostedService<ServerReattachService>>();

        // Keeps the server running, once the reattach has settled (phase 2b). Off unless
        // Watchdog:Enabled is set: the Windows service sets it, the desktop app does not.
        // Gated: the server path it starts comes from the database.
        services.Configure<WatchdogOptions>(configuration.GetSection(WatchdogOptions.Section));
        services.AddSingleton<IWatchedServer>(sp => sp.GetRequiredService<ServerManager>());
        services.AddSingleton<ServerWatchdog>();
        services.AddHostedService<DatabaseGatedHostedService<ServerWatchdog>>();

        // Race results are saved as the hook reports them; nothing is recorded
        // while the database is unavailable.
        services.AddSingleton<RaceResultStore>();
        services.AddSingleton<RaceResultRecorder>();
        services.AddHostedService<DatabaseGatedHostedService<RaceResultRecorder>>();

        return services;
    }

    /// <summary>Exposes a settings section as <see cref="IOptionsMonitor{TOptions}"/>, backed by the store.</summary>
    private static void AddSettingsSection<T>(IServiceCollection services)
        where T : class =>
        services.AddSingleton<IOptionsMonitor<T>>(sp => new SettingsStoreOptionsMonitor<T>(sp.GetRequiredService<ISettingsStore>()));
}
