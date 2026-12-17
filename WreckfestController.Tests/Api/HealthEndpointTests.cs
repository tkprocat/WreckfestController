using WreckfestController.Services.ServerControl;
using System.Net;
using System.Net.Http.Json;
using WreckfestController.Controllers;

namespace WreckfestController.Tests.Api;

/// <summary>
/// GET /api/health answers a tool on this PC without signing in (the Checkmk local check),
/// and everyone else only as the rest of the admin API does.
/// </summary>
public class HealthEndpointTests
{
    private static HttpRequestMessage Request(string peer, bool forwarded = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/health");
        request.Headers.Add(ApiTestHost.PeerAddressHeader, peer);
        if (forwarded)
        {
            request.Headers.Add("X-Forwarded-For", "203.0.113.7");
        }

        return request;
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    public async Task ALocalTool_ReadsItWithoutSigningIn(string peer)
    {
        await using var host = await ApiTestHost.StartAsync();

        var response = await host.CreateClient().SendAsync(Request(peer), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var health = await response.Content.ReadFromJsonAsync<HealthResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(health);
        Assert.False(string.IsNullOrEmpty(health.Version));
        Assert.Equal(HealthResponse.NotConfigured, health.Server.State);
        Assert.False(health.Server.HookConnected);
        Assert.Null(health.Server.ProcessId);
        Assert.Equal(0, health.Server.Players);

        // Watchdog:Enabled is not set here, as in the desktop app.
        Assert.Equal(WatchdogStates.Off, health.Watchdog.State);
        Assert.Null(health.Watchdog.NextStartInSeconds);
    }

    [Fact]
    public async Task AnotherComputer_IsRefusedWithoutSigningIn()
    {
        await using var host = await ApiTestHost.StartAsync();

        var response = await host.CreateClient().SendAsync(Request("192.168.4.50"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // The portal runs on this PC too, but speaks for a visitor: its forwarding header loses the exemption.
    [Fact]
    public async Task ARequestForwardedByAProxyOnThisPc_IsRefusedWithoutSigningIn()
    {
        await using var host = await ApiTestHost.StartAsync();

        var response = await host.CreateClient().SendAsync(Request("127.0.0.1", forwarded: true), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task AnotherComputer_WithTheApiKey_ReadsIt()
    {
        await using var host = await ApiTestHost.StartAsync();

        var response = await host.CreateAuthenticatedClient().SendAsync(Request("192.168.4.50"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task SomeoneThePortalVouchesFor_ReadsIt()
    {
        await using var host = await ApiTestHost.StartAsync();

        var response = await host.CreatePortalClient().SendAsync(Request("192.168.4.50"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
