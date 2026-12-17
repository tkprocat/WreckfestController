using Microsoft.Extensions.Options;

namespace WreckfestController.Services.ServerControl;

/// <summary>What the watchdog needs of the server: <see cref="ServerManager"/>.</summary>
public interface IWatchedServer
{
    bool IsServerConfigured { get; }

    bool IsRunning { get; }

    bool IsOperationInProgress { get; }

    bool StoppedOnPurpose { get; }

    Task<(bool Success, string Message)> StartAsync();
}

/// <summary>
/// The startup setting <c>Watchdog:Enabled</c>: on in the Windows service, off unless set
/// in the desktop app. Not a web setting: the web stops the server through Stop, which the
/// watchdog respects, and has no business turning the supervision itself off.
/// </summary>
public sealed class WatchdogOptions
{
    public const string Section = "Watchdog";

    public bool Enabled { get; set; }
}

/// <summary>The watchdog's state as /api/health reports it.</summary>
public static class WatchdogStates
{
    /// <summary>Watchdog:Enabled is off.</summary>
    public const string Off = "off";

    /// <summary>No server executable is set yet.</summary>
    public const string NotConfigured = "not-configured";

    /// <summary>Not yet looked: waiting for the database and the startup reattach.</summary>
    public const string Waiting = "waiting";

    /// <summary>The server runs, and will be started again if it stops by itself.</summary>
    public const string Watching = "watching";

    /// <summary>The watchdog is starting the server (which includes injecting the hook).</summary>
    public const string Starting = "starting";

    /// <summary>The server went down by itself; it will be started at <see cref="WatchdogStatus.NextStartAt"/>.</summary>
    public const string Restarting = "restarting";

    /// <summary>An admin stopped the server; it stays down until someone starts it.</summary>
    public const string StoppedByAdmin = "stopped-by-admin";

    /// <summary>Started too often in a short time and kept going down: left down until someone starts it.</summary>
    public const string GaveUp = "gave-up";
}

public sealed record WatchdogStatus(string State, int RecentStarts, DateTimeOffset? NextStartAt, string? LastError);

/// <summary>
/// Keeps the game server running (plan: docs/plans/service-split.md, phase 2b). Once the
/// controller has started and reattached to a server that outlived it, a server that is
/// not running is started. A server that goes down by itself is started again after
/// <see cref="Backoff"/>; after <see cref="MaxStarts"/> starts within <see cref="Window"/>
/// it gives up until someone starts the server. A server that has run for
/// <see cref="SteadyAfter"/> has its earlier starts forgotten.
/// </summary>
/// <remarks>
/// Never acts while a start, stop, restart, update or attach is under way
/// (<see cref="IWatchedServer.IsOperationInProgress"/>): a restart or an update has the
/// server down on purpose for a while. A server an admin stopped stays down
/// (<see cref="IWatchedServer.StoppedOnPurpose"/>); that is not kept across a restart of the
/// controller, so after a reboot the server starts again.
/// </remarks>
public sealed class ServerWatchdog : BackgroundService
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    public static readonly IReadOnlyList<TimeSpan> Backoff =
        [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)];
    public const int MaxStarts = 5;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan SteadyAfter = TimeSpan.FromMinutes(10);

    /// <summary>A startup reattach that hangs must not keep the server down for ever.</summary>
    public static readonly TimeSpan ReattachWait = TimeSpan.FromMinutes(2);

    private readonly IWatchedServer _server;
    private readonly StartupReattach _startup;
    private readonly IOptionsMonitor<WatchdogOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<ServerWatchdog> _logger;

    private readonly List<DateTimeOffset> _starts = [];
    private bool _looked;
    private bool _gaveUp;
    private DateTimeOffset? _nextStartAt;
    private DateTimeOffset? _runningSince;
    private string? _lastError;
    private volatile WatchdogStatus _status = new(WatchdogStates.Waiting, 0, null, null);

    public ServerWatchdog(
        IWatchedServer server,
        StartupReattach startup,
        IOptionsMonitor<WatchdogOptions> options,
        TimeProvider time,
        ILogger<ServerWatchdog> logger)
    {
        _server = server;
        _startup = startup;
        _options = options;
        _time = time;
        _logger = logger;
    }

    public WatchdogStatus Status => _status.State == WatchdogStates.Waiting && !_options.CurrentValue.Enabled
        ? _status with { State = WatchdogStates.Off }
        : _status;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _startup.WhenSettledAsync(ReattachWait, _time, stoppingToken);

        using var timer = new PeriodicTimer(PollInterval, _time);
        try
        {
            do
            {
                try
                {
                    await CheckAsync();
                }
                catch (Exception ex)
                {
                    // One bad check must not end the supervision.
                    _logger.LogError(ex, "The server watchdog's check failed");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The controller is stopping. The server is left running: the next start
            // reattaches to it.
        }
    }

    /// <summary>One look at the server, and a start when one is due. Every <see cref="PollInterval"/>.</summary>
    internal async Task CheckAsync()
    {
        var now = _time.GetUtcNow();
        if (!_options.CurrentValue.Enabled)
        {
            _starts.Clear();
            _gaveUp = false;
            _nextStartAt = null;
            Publish(WatchdogStates.Off);
            return;
        }

        if (!_server.IsServerConfigured)
        {
            Publish(WatchdogStates.NotConfigured);
            return;
        }

        // A restart or update has the server down on purpose for a while; look again after.
        if (_server.IsOperationInProgress)
        {
            return;
        }

        if (_server.IsRunning)
        {
            _looked = true;
            _nextStartAt = null;
            _runningSince ??= now;
            if (_gaveUp)
            {
                // Someone started it by hand: supervise afresh.
                _gaveUp = false;
                _starts.Clear();
            }
            else if (_starts.Count > 0 && now - _runningSince >= SteadyAfter)
            {
                _logger.LogInformation("The server has run steadily for {Minutes} minutes; earlier restarts are forgotten", SteadyAfter.TotalMinutes);
                _starts.Clear();
            }

            Publish(WatchdogStates.Watching);
            return;
        }

        _runningSince = null;
        if (_server.StoppedOnPurpose)
        {
            _looked = true;
            _gaveUp = false;
            _nextStartAt = null;
            _starts.Clear();
            Publish(WatchdogStates.StoppedByAdmin);
            return;
        }

        if (_gaveUp)
        {
            Publish(WatchdogStates.GaveUp);
            return;
        }

        _starts.RemoveAll(start => now - start >= Window);
        if (_nextStartAt is null)
        {
            if (!_looked)
            {
                _logger.LogInformation("The server is not running; the watchdog starts it");
                _nextStartAt = now;
            }
            else if (_starts.Count >= MaxStarts)
            {
                _gaveUp = true;
                _logger.LogError(
                    "The server went down again after {Starts} starts in {Minutes} minutes; the watchdog gives up. " +
                    "Start the server by hand once the cause is fixed. Last start: {LastError}",
                    _starts.Count, Window.TotalMinutes, _lastError ?? "succeeded");
                Publish(WatchdogStates.GaveUp);
                return;
            }
            else
            {
                var delay = Backoff[Math.Min(_starts.Count, Backoff.Count - 1)];
                _nextStartAt = now + delay;
                _logger.LogWarning(
                    "The server is down without having been stopped; the watchdog starts it in {Delay} ({Starts} start(s) in the last {Minutes} minutes)",
                    delay, _starts.Count, Window.TotalMinutes);
            }

            _looked = true;
        }

        if (now < _nextStartAt)
        {
            Publish(WatchdogStates.Restarting);
            return;
        }

        _nextStartAt = null;
        _starts.Add(now);
        Publish(WatchdogStates.Starting);

        var (success, message) = await _server.StartAsync();
        if (success)
        {
            _lastError = null;
            _logger.LogInformation("The watchdog started the server: {Message}", message);
        }
        else
        {
            _lastError = message;
            _logger.LogWarning("The watchdog could not start the server: {Message}", message);
        }

        // The next check schedules another start if it is down again.
        Publish(_server.IsRunning ? WatchdogStates.Watching : WatchdogStates.Restarting);
    }

    private void Publish(string state) =>
        _status = new WatchdogStatus(state, _starts.Count, _nextStartAt, _lastError);
}
