using System.Text.RegularExpressions;

namespace WreckfestController.Service.Instances;

/// <summary>
/// Where one instance keeps everything. An instance is one service managing one game
/// server, and the service's name is the single source of truth: the id is the part after
/// <see cref="ServiceNamePrefix"/>, and every path follows from the id and the root.
/// </summary>
/// <remarks>
/// <code>
/// &lt;root&gt;\instances\&lt;id&gt;\   user-settings.json, controller.db, logs\, crashes\
/// &lt;root&gt;\servers\&lt;id&gt;\     the game server's files (SteamCMD install)
/// </code>
/// The root is <c>%ProgramData%\WreckfestController</c> unless the admin app put the instance
/// elsewhere (the service's <c>Parameters\Root</c> registry value). ProgramData, not a
/// per-user folder: the service runs under its own account, and the admin app as a person.
/// </remarks>
public sealed partial record InstanceLocation(string Id, string Root)
{
    /// <summary>Every instance's service is named this followed by its id: <c>WreckfestController$midgaard</c>.</summary>
    public const string ServiceNamePrefix = "WreckfestController$";

    /// <summary>Ids the portal uses for its own paths, so no server may have them.</summary>
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "api", "assets" };

    /// <summary><c>%ProgramData%\WreckfestController</c>.</summary>
    public static string DefaultRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WreckfestController");

    public string ServiceName => ServiceNamePrefix + Id;

    public string InstanceDirectory => Path.Combine(Root, "instances", Id);

    /// <summary>Where the admin app installs this instance's game server.</summary>
    public string ServerDirectory => Path.Combine(Root, "servers", Id);

    public string DatabasePath => Path.Combine(InstanceDirectory, "controller.db");

    public string UserSettingsPath => Path.Combine(InstanceDirectory, "user-settings.json");

    public string LogDirectory => Path.Combine(InstanceDirectory, "logs");

    public string CrashDirectory => Path.Combine(InstanceDirectory, "crashes");

    /// <summary>
    /// The same rule as a server's id in the portal, since the two are the same id: letters,
    /// digits, <c>-</c> and <c>_</c>, at most 40, and not a path the portal uses itself.
    /// </summary>
    public static bool IsValidId(string? id) =>
        !string.IsNullOrEmpty(id) && IdPattern().IsMatch(id) && !Reserved.Contains(id);

    /// <summary>The id in a service name, or null when the name is not an instance's.</summary>
    public static string? IdFromServiceName(string? serviceName)
    {
        if (serviceName is null || !serviceName.StartsWith(ServiceNamePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var id = serviceName[ServiceNamePrefix.Length..];
        return IsValidId(id) ? id : null;
    }

    /// <summary>
    /// The instance this process runs. As a service, the id comes from the service's name,
    /// which the admin app puts in the service's command line as <c>--service &lt;name&gt;</c>:
    /// the SCM does not give a starting service its name any other way (it lists a starting
    /// service with process id 0 until it has connected, so a lookup by process id finds
    /// nothing). Started by hand (debugging), <c>--instance &lt;id&gt;</c> stands in.
    /// <c>--root &lt;folder&gt;</c> overrides the root either way.
    /// </summary>
    /// <param name="ownServiceName">The service this process runs as, or null when it is not one.</param>
    /// <param name="registryRoot">The root the admin app stored for a service name, or null.</param>
    /// <exception cref="InstanceResolutionException">No usable id, with the reason.</exception>
    public static InstanceLocation Resolve(
        IReadOnlyList<string> args,
        Func<string?> ownServiceName,
        Func<string, string?> registryRoot)
    {
        var argumentId = Argument(args, "--instance");
        var argumentRoot = Argument(args, "--root");
        var argumentService = Argument(args, "--service");

        string id;
        string? storedRoot = null;
        if (argumentId is not null)
        {
            if (!IsValidId(argumentId))
            {
                throw new InstanceResolutionException(
                    $"'{argumentId}' is not a valid instance id: use letters, digits, '-' and '_' (at most 40), and not 'api' or 'assets'.");
            }

            id = argumentId;
        }
        else
        {
            var serviceName = argumentService ?? ownServiceName()
                ?? throw new InstanceResolutionException(
                    "Not started as a Windows service (no --service <name> on the command line), so there is no " +
                    "service name to take the instance from. Install the instance with the admin app, or pass " +
                    "--instance <id> to run it by hand.");

            id = IdFromServiceName(serviceName)
                ?? throw new InstanceResolutionException(
                    $"The service is named '{serviceName}'; an instance's service must be named '{ServiceNamePrefix}<id>'.");
            storedRoot = registryRoot(serviceName);
        }

        var root = argumentRoot ?? (string.IsNullOrWhiteSpace(storedRoot) ? DefaultRoot : storedRoot);
        return new InstanceLocation(id, Path.GetFullPath(Environment.ExpandEnvironmentVariables(root)));
    }

    private static string? Argument(IReadOnlyList<string> args, string name)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return i + 1 < args.Count ? args[i + 1] : throw new InstanceResolutionException($"{name} needs a value.");
            }

            if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
            {
                return args[i][(name.Length + 1)..];
            }
        }

        return null;
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,40}$")]
    private static partial Regex IdPattern();
}

/// <summary>The process cannot tell which instance it is; the message says why.</summary>
public sealed class InstanceResolutionException(string message) : Exception(message);
