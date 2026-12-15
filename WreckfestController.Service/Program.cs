using System.Security.Principal;
using Microsoft.Extensions.Hosting.WindowsServices;
using WreckfestController.Data;
using WreckfestController.Service;
using WreckfestController.Service.Instances;
using WreckfestController.Service.Logging;
using WreckfestController.Services.Hosting;

// One instance: one game server, run as the Windows service WreckfestController$<id>.
// See docs/plans/service-split.md.

// The admin app installs the service with "--service <its name>" on the command line: the
// SCM does not tell a starting service its name (see InstanceLocation.Resolve). --instance
// means a person started it by hand, with a console; then the start is not traced to the
// shared file, the console shows it.
var asService = WindowsServiceHelpers.IsWindowsService();
StartupTrace.Enabled = Argument("--instance") is null;
StartupTrace.Write(
    $"Starting: {Environment.ProcessPath} {string.Join(' ', args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a))}; " +
    $"account {WindowsIdentity.GetCurrent().Name}; version {typeof(Program).Assembly.GetName().Version}; " +
    $".NET {Environment.Version}; session {System.Diagnostics.Process.GetCurrentProcess().SessionId}; " +
    $"started by the SCM: {asService}");

InstanceLocation location;
try
{
    location = InstanceLocation.Resolve(args, () => null, ServiceIdentity.StoredRoot);
    StartupTrace.Write(
        $"Instance {location.Id}, service {location.ServiceName}, root {location.Root} " +
        $"(stored in the registry: {ServiceIdentity.StoredRoot(location.ServiceName) ?? "none"}), " +
        $"data in {location.InstanceDirectory}");
}
catch (Exception ex)
{
    StartupTrace.Fail(ex);
    Console.Error.WriteLine(ex is InstanceResolutionException ? ex.Message : ex.ToString());
    return 2;
}

int exitCode;
try
{
    exitCode = await Run(location, asService, args);
}
catch (Exception ex)
{
    StartupTrace.Fail(ex);
    throw;
}

StartupTrace.Write($"Stopped, exit code {exitCode}");
return exitCode;

static async Task<int> Run(InstanceLocation location, bool asService, string[] args)
{
    Directory.CreateDirectory(location.InstanceDirectory);
    CrashFile.Install(location.CrashDirectory);
    StartupTrace.Write($"Instance folder ready; can write there: {CanWrite(location.InstanceDirectory)}");

    // The shipped appsettings.json (the supported game build, first-run defaults) is next to
    // the exe, also in a single-file publish.
    var exeDirectory = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;

    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
    {
        Args = args,
        ContentRootPath = exeDirectory,
        ApplicationName = "WreckfestController.Service",
    });

    // The instance's startup settings win over the shipped ones, as user-settings.json does
    // for the desktop app. The database's place is not a setting here: it is the instance's.
    // A service is there to keep its server running: the watchdog is on unless the
    // instance's settings turn it off.
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Watchdog:Enabled"] = "true",
    });
    builder.Configuration.AddJsonFile(location.UserSettingsPath, optional: true, reloadOnChange: false);
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
    {
        [DatabasePath.ConfigurationKey] = location.DatabasePath,
    });

    // The log goes to the instance's files; the console only matters when run by hand. The
    // Event Log is left out: its source needs registering by an administrator, and the
    // service account is not one.
    builder.Logging.ClearProviders();
    builder.Logging.AddConfiguration(builder.Configuration.GetSection("Logging"));
    builder.Logging.AddProvider(new FileLoggerProvider(location.LogDirectory));
    if (!asService)
    {
        builder.Logging.AddSimpleConsole(options => options.TimestampFormat = "HH:mm:ss ");
    }

    // Reports to the SCM, and stops when it says so; does nothing when run by hand.
    builder.Services.AddWindowsService(options => options.ServiceName = location.ServiceName);

    builder.Services.AddSingleton(location);

    // First of the hosted services: the database, before anything that uses it.
    builder.Services.AddHostedService<StartupHostedService>();
    builder.Services.AddWreckfestControllerCore(builder.Configuration, builder.Environment, exeDirectory);

    // After the controller's own hosted services, so the API starts last.
    builder.Services.AddHostedService<ApiHostedService>();

    using var host = builder.Build();
    StartupTrace.Write($"Host built; lifetime {host.Services.GetRequiredService<IHostLifetime>().GetType().Name}");

    var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("WreckfestController.Service");
    logger.LogInformation(
        "Starting instance {Id} ({Service}) as {Account}, version {Version}, data in {Folder}, {Mode}",
        location.Id, location.ServiceName, WindowsIdentity.GetCurrent().Name,
        typeof(Program).Assembly.GetName().Version, location.InstanceDirectory,
        asService ? "as a Windows service" : "by hand");

    var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
    lifetime.ApplicationStarted.Register(() =>
    {
        // Connected to the SCM by now, so it lists this process under its service.
        string scm;
        try
        {
            scm = ServiceIdentity.ServiceNameForProcess(Environment.ProcessId) ?? "no service";
        }
        catch (Exception ex)
        {
            scm = "unknown: " + ex.Message;
        }

        StartupTrace.Write($"Started; the SCM lists this process as {scm}");
        logger.LogInformation("Started; the SCM lists this process as {Service}", scm);
    });
    lifetime.ApplicationStopping.Register(() => StartupTrace.Write("Stopping"));

    await host.RunAsync();
    logger.LogInformation("Instance {Id} stopped", location.Id);
    return 0;
}

static string CanWrite(string folder)
{
    try
    {
        var probe = Path.Combine(folder, $".write-test-{Environment.ProcessId}");
        File.WriteAllText(probe, string.Empty);
        File.Delete(probe);
        return "yes";
    }
    catch (Exception ex)
    {
        return "NO: " + ex.Message;
    }
}

string? Argument(string name)
{
    for (var i = 0; i < args.Length; i++)
    {
        if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
        {
            return i + 1 < args.Length ? args[i + 1] : string.Empty;
        }

        if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
        {
            return args[i][(name.Length + 1)..];
        }
    }

    return null;
}
