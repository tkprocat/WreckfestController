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
    private readonly IAuthorizationService _authorization;

    public HealthController(ServerManager serverManager, IAuthorizationService authorization)
    {
        _serverManager = serverManager;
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
                status.IsRunning ? _serverManager.GetPlayerList().Players.Count(p => !p.IsBot) : 0));
    }

    private static string Version() =>
        typeof(HealthController).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "AppVersion")?.Value
        ?? typeof(HealthController).Assembly.GetName().Version?.ToString(3)
        ?? "unknown";
}

/// <param name="Controller">This controller's id on the PC, as in its servers' <c>-wfc_controller</c> marker.</param>
/// <param name="Version">The controller's version, such as 2.0.0.</param>
public sealed record HealthResponse(string? Controller, string Version, HealthServer Server)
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
