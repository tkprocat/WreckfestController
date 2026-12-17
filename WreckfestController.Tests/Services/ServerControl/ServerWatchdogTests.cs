using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WreckfestController.Services.ServerControl;
using WreckfestController.Tests.Services.Cups;
using Xunit;

namespace WreckfestController.Tests.Services.ServerControl;

public sealed class ServerWatchdogTests
{
    private readonly FakeServer _server = new();
    private readonly TestClock _clock = new();
    private readonly WatchdogOptions _options = new() { Enabled = true };
    private readonly ServerWatchdog _watchdog;

    public ServerWatchdogTests()
    {
        var reattach = new StartupReattach();
        reattach.Settle();
        _watchdog = new ServerWatchdog(_server, reattach, new Monitor(_options), _clock, NullLogger<ServerWatchdog>.Instance);
    }

    private string State => _watchdog.Status.State;

    private async Task CheckAfter(TimeSpan elapsed)
    {
        _clock.Now += elapsed;
        await _watchdog.CheckAsync();
    }

    /// <summary>Lets the server crash, and checks until the watchdog starts it again; returns the wait.</summary>
    private async Task<TimeSpan> CrashAndWaitForStart()
    {
        _server.Running = false;
        var starts = _server.Starts;
        var waited = TimeSpan.Zero;
        await _watchdog.CheckAsync();
        while (_server.Starts == starts)
        {
            Assert.Equal(WatchdogStates.Restarting, State);
            await CheckAfter(ServerWatchdog.PollInterval);
            waited += ServerWatchdog.PollInterval;
            Assert.True(waited <= TimeSpan.FromMinutes(10), "never started");
        }

        return waited;
    }

    [Fact]
    public async Task Off_NeverStartsTheServer()
    {
        _options.Enabled = false;

        await _watchdog.CheckAsync();

        Assert.Equal(WatchdogStates.Off, State);
        Assert.Equal(0, _server.Starts);
    }

    [Fact]
    public async Task WithNoServerSet_ItWaitsForOne()
    {
        _server.Configured = false;
        await _watchdog.CheckAsync();
        Assert.Equal(WatchdogStates.NotConfigured, State);
        Assert.Equal(0, _server.Starts);

        _server.Configured = true;
        await _watchdog.CheckAsync();
        Assert.Equal(1, _server.Starts);
    }

    [Fact]
    public async Task AtStartup_AServerThatIsNotRunning_IsStartedAtOnce()
    {
        await _watchdog.CheckAsync();
        Assert.Equal(1, _server.Starts);

        await CheckAfter(ServerWatchdog.PollInterval);
        Assert.Equal(WatchdogStates.Watching, State);
    }

    [Fact]
    public async Task AServerThatWentDownByItself_IsStartedAgainAfterLongerAndLongerWaits()
    {
        _server.Running = true;
        await _watchdog.CheckAsync();
        Assert.Equal(WatchdogStates.Watching, State);

        Assert.Equal(TimeSpan.FromSeconds(10), await CrashAndWaitForStart());
        Assert.Equal(TimeSpan.FromSeconds(30), await CrashAndWaitForStart());
        Assert.Equal(TimeSpan.FromMinutes(1), await CrashAndWaitForStart());
        Assert.Equal(TimeSpan.FromMinutes(5), await CrashAndWaitForStart());
        Assert.Equal(4, _watchdog.Status.RecentStarts);
    }

    [Fact]
    public async Task AfterFiveStartsInHalfAnHour_ItGivesUp_UntilSomeoneStartsTheServer()
    {
        _server.Running = true;
        await _watchdog.CheckAsync();
        for (var i = 0; i < ServerWatchdog.MaxStarts; i++)
        {
            await CrashAndWaitForStart();
        }

        _server.Running = false;
        await CheckAfter(ServerWatchdog.PollInterval);
        Assert.Equal(WatchdogStates.GaveUp, State);
        await CheckAfter(TimeSpan.FromHours(2));
        Assert.Equal(WatchdogStates.GaveUp, State);
        Assert.Equal(ServerWatchdog.MaxStarts, _server.Starts);

        // An admin starts it by hand: supervised afresh, with the shortest wait.
        _server.Running = true;
        await CheckAfter(ServerWatchdog.PollInterval);
        Assert.Equal(WatchdogStates.Watching, State);
        Assert.Equal(TimeSpan.FromSeconds(10), await CrashAndWaitForStart());
    }

    [Fact]
    public async Task StartsOlderThanHalfAnHour_DoNotCount()
    {
        _server.Running = true;
        await _watchdog.CheckAsync();
        await CrashAndWaitForStart();
        await CrashAndWaitForStart();

        // Down again at once, but the earlier starts are past the window by the time it is due.
        _clock.Now += ServerWatchdog.Window;
        Assert.Equal(TimeSpan.FromSeconds(10), await CrashAndWaitForStart());
    }

    [Fact]
    public async Task AServerThatRanSteadily_HasItsEarlierStartsForgotten()
    {
        _server.Running = true;
        await _watchdog.CheckAsync();
        await CrashAndWaitForStart();
        await CrashAndWaitForStart();

        await CheckAfter(ServerWatchdog.PollInterval);
        await CheckAfter(ServerWatchdog.SteadyAfter);
        Assert.Equal(0, _watchdog.Status.RecentStarts);

        Assert.Equal(TimeSpan.FromSeconds(10), await CrashAndWaitForStart());
    }

    [Fact]
    public async Task AServerAnAdminStopped_StaysDown()
    {
        _server.Running = true;
        await _watchdog.CheckAsync();

        _server.Running = false;
        _server.StoppedOnPurpose = true;
        await CheckAfter(TimeSpan.FromHours(1));

        Assert.Equal(WatchdogStates.StoppedByAdmin, State);
        Assert.Equal(0, _server.Starts);
    }

    [Fact]
    public async Task WhileARestartOrUpdateRuns_TheServerIsLeftAlone()
    {
        _server.Running = true;
        await _watchdog.CheckAsync();

        _server.Running = false;
        _server.Busy = true;
        await CheckAfter(TimeSpan.FromMinutes(20));
        Assert.Equal(0, _server.Starts);

        // The restart brought it back.
        _server.Busy = false;
        _server.Running = true;
        await CheckAfter(ServerWatchdog.PollInterval);
        Assert.Equal(WatchdogStates.Watching, State);
        Assert.Equal(0, _server.Starts);
    }

    [Fact]
    public async Task AStartThatFails_IsTriedAgainWithTheReasonKept()
    {
        _server.StartFails = "The server executable was not found.";

        await _watchdog.CheckAsync();
        Assert.Equal(1, _server.Starts);
        await CheckAfter(ServerWatchdog.PollInterval);

        Assert.Equal(WatchdogStates.Restarting, State);
        Assert.Equal("The server executable was not found.", _watchdog.Status.LastError);
        // The first start counts: the wait grows with every start in the window.
        Assert.Equal(_clock.Now + TimeSpan.FromSeconds(30), _watchdog.Status.NextStartAt);
    }

    [Fact]
    public async Task TurnedOffWhileRestarting_ItStops()
    {
        _server.Running = true;
        await _watchdog.CheckAsync();
        _server.Running = false;
        await CheckAfter(ServerWatchdog.PollInterval);

        _options.Enabled = false;
        await CheckAfter(TimeSpan.FromMinutes(10));

        Assert.Equal(WatchdogStates.Off, State);
        Assert.Equal(0, _server.Starts);
    }

    private sealed class FakeServer : IWatchedServer
    {
        public bool Configured { get; set; } = true;

        public bool Running { get; set; }

        public bool Busy { get; set; }

        public bool StoppedOnPurpose { get; set; }

        public string? StartFails { get; set; }

        public int Starts { get; private set; }

        bool IWatchedServer.IsServerConfigured => Configured;

        bool IWatchedServer.IsRunning => Running;

        bool IWatchedServer.IsOperationInProgress => Busy;

        public Task<(bool Success, string Message)> StartAsync()
        {
            Starts++;
            StoppedOnPurpose = false;
            if (StartFails is not null)
            {
                return Task.FromResult((false, StartFails));
            }

            Running = true;
            return Task.FromResult((true, "Server started"));
        }
    }

    private sealed class Monitor(WatchdogOptions value) : IOptionsMonitor<WatchdogOptions>
    {
        public WatchdogOptions CurrentValue => value;

        public WatchdogOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<WatchdogOptions, string?> listener) => null;
    }
}
