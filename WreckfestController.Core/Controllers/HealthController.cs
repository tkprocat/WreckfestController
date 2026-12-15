using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using WreckfestController.Services.Auth;
using WreckfestController.Services.Hosting.Https;
using WreckfestController.Services.ServerControl;

namespace WreckfestController.Controllers;

/// <summary>
/// The controller's health in one answer, for monitoring (the Checkmk local check) and the
/// admin app. A tool on this PC reads it without signing in; anyone else needs what the rest
/// of the admin API needs. While the database is unavailable it answers 503 with
/// <c>degraded: true</c>, as every endpoint does in recovery mode.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/health")]
public class HealthController : ControllerBase
{
    private readonly ServerManager _serverManager;
    private readonly ServerWatchdog _watchdog;
    private readonly TimeProvider _time;
    private readonly IAuthorizationService _authorization;

    public HealthController(ServerManager serverManager, ServerWatchdog watchdog, TimeProvider time, IAuthorizationService authorization)
    {
        _serverManager = serverManager;
        _watchdog = watchdog;
        _time = time;
        _authorization = authorization;
    }

    [HttpGet]
    [ProducesResponseType<HealthResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<HealthResponse>> Get()
    {
        if (!HttpsEnforcementMiddleware.IsLocalPeer(HttpContext)
            && !(await _authorization.AuthorizeAsync(User, ApiAuthentication.AdminPolicy)).Succeeded)
        {
            // Forbid() would look for a challenge scheme to name; a bare 403 says enough.
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var status = _serverManager.GetStatus();
        var state = status.IsRunning
            ? HealthResponse.Running
            : !_serverManager.IsServerConfigured
                ? HealthResponse.NotConfigured
                : HealthResponse.Stopped;

        return new HealthResponse(
            _serverManager.ControllerId,
            Version(),
            new HealthServer(
                state,
                status.ProcessId,
                status.Uptime is { } uptime ? (long)uptime.TotalSeconds : null,
                status.IsRunning && _serverManager.IsConsoleHookConnected,
                string.IsNullOrEmpty(status.CurrentTrack) ? null : status.CurrentTrack,
                status.IsRunning ? _serverManager.GetPlayerList().Players.Count(p => !p.IsBot) : 0),
            Watchdog());
    }

    private HealthWatchdog Watchdog()
    {
        var watchdog = _watchdog.Status;
        return new HealthWatchdog(
            watchdog.State,
            watchdog.RecentStarts,
            watchdog.NextStartAt is { } next ? (long)Math.Max(0, Math.Ceiling((next - _time.GetUtcNow()).TotalSeconds)) : null,
            watchdog.LastError);
    }

    private static string Version() =>
        typeof(HealthController).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "AppVersion")?.Value
        ?? typeof(HealthController).Assembly.GetName().Version?.ToString(3)
        ?? "unknown";
}

/// <param name="Controller">This controller's id on the PC, as in its servers' <c>-wfc_controller</c> marker.</param>
/// <param name="Version">The controller's version, such as 2.0.0.</param>
/// <param name="Watchdog">Whether the controller keeps the server running, and how that goes.</param>
public sealed record HealthResponse(string? Controller, string Version, HealthServer Server, HealthWatchdog Watchdog)
{
    public const string Running = "running";
    public const string Stopped = "stopped";

    /// <summary>No server executable is set yet, so there is nothing to start.</summary>
    public const string NotConfigured = "not-configured";
}

/// <param name="State"><c>running</c>, <c>stopped</c> or <c>not-configured</c>.</param>
/// <param name="HookConnected">The hook is injected and talking; false while the server is stopped.</param>
/// <param name="Players">Human players on the server; bots are not counted.</param>
public sealed record HealthServer(
    string State,
    int? ProcessId,
    long? UptimeSeconds,
    bool HookConnected,
    string? Track,
    int Players);

/// <param name="State">
/// <c>off</c>, <c>not-configured</c>, <c>waiting</c> (the controller is starting),
/// <c>watching</c>, <c>starting</c>, <c>restarting</c> (down by itself; started again in
/// <paramref name="NextStartInSeconds"/>), <c>stopped-by-admin</c>, or <c>gave-up</c> (went
/// down again after several starts in 30 minutes: left down until someone starts it).
/// </param>
/// <param name="RecentStarts">Starts by the watchdog in the last 30 minutes.</param>
/// <param name="LastError">Why the watchdog's last start failed, or null.</param>
public sealed record HealthWatchdog(string State, int RecentStarts, long? NextStartInSeconds, string? LastError);
