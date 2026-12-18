using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using System.Diagnostics;
using WreckfestController.Models;
using Xunit;
using WreckfestController.Services.Hook;
using WreckfestController.Services.Publishing;
using WreckfestController.Services.ServerControl;
using WreckfestController.Services.Tracking;
using WreckfestController.Tests.Services.Tracking;

namespace WreckfestController.Tests.Services.ServerControl;

public class ServerManagerTests
{
    private readonly Mock<IConfiguration> _mockConfiguration;
    private readonly Mock<ILogger<ServerManager>> _mockLogger;
    private readonly Mock<ILogger<PlayerTracker>> _mockPlayerTrackerLogger;
    private readonly Mock<ILogger<TrackChangeTracker>> _mockTrackChangeTrackerLogger;
    private readonly Mock<ILogger<ServerInfoTracker>> _mockServerInfoTrackerLogger;
    private readonly Mock<IServerEventPublisher> _mockEvents;
    private readonly PlayerTracker _playerTracker;
    private readonly TrackChangeTracker _trackChangeTracker;
    private readonly ServerInfoTracker _serverInfoTracker;
    private readonly ServerManager _serverManager;

    public ServerManagerTests()
    {
        _mockConfiguration = new Mock<IConfiguration>();
        _mockLogger = new Mock<ILogger<ServerManager>>();
        _mockPlayerTrackerLogger = new Mock<ILogger<PlayerTracker>>();
        _mockTrackChangeTrackerLogger = new Mock<ILogger<TrackChangeTracker>>();
        _mockServerInfoTrackerLogger = new Mock<ILogger<ServerInfoTracker>>();
        _mockEvents = new Mock<IServerEventPublisher>();

        _playerTracker = new PlayerTracker(_mockPlayerTrackerLogger.Object, _mockEvents.Object);
        _trackChangeTracker = new TrackChangeTracker(_mockTrackChangeTrackerLogger.Object, _mockEvents.Object);
        _serverInfoTracker = new ServerInfoTracker(_mockServerInfoTrackerLogger.Object);


        _serverManager = new ServerManager(
            _mockConfiguration.Object, TestSettings.Server(serverPath: @"C:\test\server.bat", workingDirectory: @"C:\test"), TestSettings.SteamCmd(),
            _mockLogger.Object,
            _playerTracker,
            _trackChangeTracker,
            _serverInfoTracker,
            _mockEvents.Object);
    }

    [Fact]
    public async Task AnAdminsStop_IsOnPurpose_UntilTheNextStart()
    {
        using var stand_in = Process.Start(new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false })!;
        try
        {
            Assert.True(_serverManager.AttachToExistingProcess(stand_in.Id).Success);
            Assert.False(_serverManager.StoppedOnPurpose);

            Assert.True((await _serverManager.StopServerAsync()).Success);
            Assert.True(_serverManager.StoppedOnPurpose);
            Assert.False(_serverManager.IsOperationInProgress);

            // The test's server path does not exist, so this start fails; asked to run all the same.
            Assert.False((await _serverManager.StartServerAsync()).Success);
            Assert.False(_serverManager.StoppedOnPurpose);
        }
        finally
        {
            if (!stand_in.HasExited)
            {
                stand_in.Kill();
            }
        }
    }

    [Fact]
    public async Task AFailedUpdate_LeavesADownServerForTheWatchdog()
    {
        using var stand_in = Process.Start(new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false })!;
        try
        {
            Assert.True(_serverManager.AttachToExistingProcess(stand_in.Id).Success);

            // SteamCMD is not where the test settings say, so the update fails after stopping the server.
            Assert.False((await _serverManager.UpdateServerAsync()).Success);

            Assert.False(_serverManager.IsRunning);
            Assert.False(_serverManager.StoppedOnPurpose);
        }
        finally
        {
            if (!stand_in.HasExited)
            {
                stand_in.Kill();
            }
        }
    }

    [Fact]
    public void GetStatus_WhenServerNotStarted_ReturnsNotRunning()
    {
        // Act
        var status = _serverManager.GetStatus();

        // Assert
        Assert.False(status.IsRunning);
        Assert.Null(status.ProcessId);
        Assert.Null(status.Uptime);
    }

    [Fact]
    public void IsRunning_WhenServerNotStarted_ReturnsFalse()
    {
        // Assert
        Assert.False(_serverManager.IsRunning);
    }

    [Fact]
    public async Task StartServerAsync_WhenServerPathDoesNotExist_ReturnsFailure()
    {
        // Arrange
        var serverManager = new ServerManager(
            _mockConfiguration.Object, TestSettings.Server(serverPath: @"C:\nonexistent\server.bat"), TestSettings.SteamCmd(),
            _mockLogger.Object,
            _playerTracker,
            _trackChangeTracker,
            _serverInfoTracker,
            _mockEvents.Object);

        // Act
        var result = await serverManager.StartServerAsync();

        // Assert
        Assert.False(result.Success);
        Assert.Contains("not found", result.Message);
    }

    // The answer reaches the web API: the path goes to the log, not into it (#153).
    [Fact]
    public async Task StartServerAsync_WhenServerPathDoesNotExist_AnswersWithoutThePath_AndLogsIt()
    {
        var serverManager = new ServerManager(
            _mockConfiguration.Object, TestSettings.Server(serverPath: @"C:\nonexistent-secret\server.bat"), TestSettings.SteamCmd(),
            _mockLogger.Object, _playerTracker, _trackChangeTracker, _serverInfoTracker, _mockEvents.Object);

        var result = await serverManager.StartServerAsync();

        Assert.DoesNotContain("nonexistent-secret", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("server path", result.Message, StringComparison.Ordinal);
        VerifyWarningLogged("nonexistent-secret");
    }

    [Fact]
    public async Task UpdateServerAsync_WhenTheWorkingDirectoryIsMissing_AnswersWithoutThePath_AndLogsIt()
    {
        var steamCmd = Path.Combine(Path.GetTempPath(), $"steamcmd-{Guid.NewGuid():N}.exe");
        File.WriteAllText(steamCmd, "");
        try
        {
            var serverManager = new ServerManager(
                _mockConfiguration.Object, TestSettings.Server(workingDirectory: @"C:\missing-secret-dir"), TestSettings.SteamCmd(steamCmd),
                _mockLogger.Object, _playerTracker, _trackChangeTracker, _serverInfoTracker, _mockEvents.Object);

            var result = await serverManager.UpdateServerAsync();

            Assert.False(result.Success);
            Assert.DoesNotContain("missing-secret-dir", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("working directory", result.Message, StringComparison.Ordinal);
            VerifyWarningLogged("missing-secret-dir");
        }
        finally
        {
            File.Delete(steamCmd);
        }
    }

    private void VerifyWarningLogged(string text) =>
        _mockLogger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => state.ToString()!.Contains(text)),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.AtLeastOnce);

    [Fact]
    public async Task StartServerAsync_WhenServerPathIsEmpty_ReturnsFailure()
    {
        // Arrange
        var serverManager = new ServerManager(
            _mockConfiguration.Object, TestSettings.Server(), TestSettings.SteamCmd(),
            _mockLogger.Object,
            _playerTracker,
            _trackChangeTracker,
            _serverInfoTracker,
            _mockEvents.Object);

        // Act
        var result = await serverManager.StartServerAsync();

        // Assert
        Assert.False(result.Success);
        Assert.Contains("not found", result.Message);
    }

    [Fact]
    public async Task StopServerAsync_WhenServerNotRunning_ReturnsFailure()
    {
        // Act
        var result = await _serverManager.StopServerAsync();

        // Assert
        Assert.False(result.Success);
        Assert.Contains("not running", result.Message);
    }

    [Fact]
    public async Task StopServerViaCommandAsync_WhenExitHasNoHookResponse_WaitsForProcessExit()
    {
        using var serverProcess = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -Command Start-Sleep -Seconds 30",
            UseShellExecute = false,
            CreateNoWindow = true
        });
        Assert.NotNull(serverProcess);

        var inputWriter = new Mock<IServerInputWriter>();
        inputWriter
            .Setup(w => w.SendCommandAsync("exit", serverProcess.Id))
            .ReturnsAsync(() =>
            {
                // Model exit being dispatched, then the game closing before the hook
                // can write its post-dispatch OK response.
                serverProcess.Kill();
                return (false, InjectedHookInputWriter.NoResponseMessage);
            });

        var outputReader = new Mock<IInjectedHookOutputReader>();
        outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);
        outputReader.Setup(r => r.StopAsync()).Returns(Task.CompletedTask);

        var serverManager = new ServerManager(
            _mockConfiguration.Object, TestSettings.Server(), TestSettings.SteamCmd(),
            _mockLogger.Object,
            _playerTracker,
            _trackChangeTracker,
            _serverInfoTracker,
            _mockEvents.Object,
            inputWriter.Object,
            outputReader.Object);
        serverManager.AttachToExistingProcess(serverProcess.Id);

        try
        {
            var result = await serverManager.StopServerViaCommandAsync();

            Assert.True(result.Success);
            Assert.Contains("gracefully", result.Message);
            inputWriter.Verify(w => w.SendCommandAsync("exit", serverProcess.Id), Times.Once);
        }
        finally
        {
            if (!serverProcess.HasExited)
            {
                serverProcess.Kill();
                await serverProcess.WaitForExitAsync(TestContext.Current.CancellationToken);
            }
        }
    }

    // The hook's response timeout is shorter than a slow shutdown, so "exit" can be
    // delivered and still time out waiting for the acknowledgement while the server is
    // genuinely on its way down. That must not short-circuit to a force stop.
    [Fact]
    public async Task StopServerViaCommandAsync_WhenExitAcknowledgementTimesOut_WaitsForSlowShutdown()
    {
        using var serverProcess = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -Command Start-Sleep -Seconds 30",
            UseShellExecute = false,
            CreateNoWindow = true
        });
        Assert.NotNull(serverProcess);

        var shutdownDelay = TimeSpan.FromSeconds(2);
        var inputWriter = new Mock<IServerInputWriter>();
        inputWriter
            .Setup(w => w.SendCommandAsync("exit", serverProcess.Id))
            .ReturnsAsync(() =>
            {
                // Delivered, but the game takes its time going down and the hook's
                // response timeout expires first.
                _ = Task.Run(async () =>
                {
                    await Task.Delay(shutdownDelay);
                    if (!serverProcess.HasExited)
                        serverProcess.Kill();
                });
                return (false, InjectedHookInputWriter.DispatchedWithoutResponseMessage);
            });

        var outputReader = new Mock<IInjectedHookOutputReader>();
        outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);
        outputReader.Setup(r => r.StopAsync()).Returns(Task.CompletedTask);

        var serverManager = new ServerManager(
            _mockConfiguration.Object, TestSettings.Server(), TestSettings.SteamCmd(),
            _mockLogger.Object,
            _playerTracker,
            _trackChangeTracker,
            _serverInfoTracker,
            _mockEvents.Object,
            inputWriter.Object,
            outputReader.Object);
        serverManager.AttachToExistingProcess(serverProcess.Id);

        try
        {
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            var result = await serverManager.StopServerViaCommandAsync();
            elapsed.Stop();

            // "gracefully" is the proof that force stop was never reached: the fallback
            // returns StopServerAsync's own message instead.
            Assert.True(result.Success);
            Assert.Contains("gracefully", result.Message);
            Assert.True(
                elapsed.Elapsed >= shutdownDelay,
                $"Returned after {elapsed.Elapsed} without waiting out the {shutdownDelay} shutdown.");
        }
        finally
        {
            if (!serverProcess.HasExited)
            {
                serverProcess.Kill();
                await serverProcess.WaitForExitAsync(TestContext.Current.CancellationToken);
            }
        }
    }

    // Hook output carries no PID, so state left over from the previous attachment
    // would be read as belonging to the new process.
    [Fact]
    public void AttachToExistingProcess_WhenSwitchingProcess_ClearsPreviousProcessState()
    {
        using var first = StartIdleProcess();
        using var second = StartIdleProcess();

        try
        {
            Assert.True(_serverManager.AttachToExistingProcess(first.Id).Success);
            _playerTracker.Seed("PlayerOnFirstProcess");
            Assert.NotEmpty(_playerTracker.GetPlayers());

            Assert.True(_serverManager.AttachToExistingProcess(second.Id).Success);

            Assert.Empty(_playerTracker.GetPlayers());
            Assert.Equal(second.Id, _serverManager.GetStatus().ProcessId);
        }
        finally
        {
            KillIfRunning(first);
            KillIfRunning(second);
        }
    }

    // A chat command is the one piece of hook output that acts on the server rather
    // than merely being displayed, so output left in flight from the process we just
    // detached from must not reach the chat path either.
    [Fact]
    public async Task HookOutput_FromAPreviousAttachment_IsDropped()
    {
        using var first = StartIdleProcess();
        using var second = StartIdleProcess();

        try
        {
            var outputReader = new Mock<IInjectedHookOutputReader>();
            outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);
            // The states a late callback from `first` can actually arrive in: the
            // listener stopped and cleared the target, or it was reinjected and now
            // reports `second`. Neither describes where this line came from.
            outputReader.SetupGet(r => r.TargetProcessId).Returns(0);

            var serverManager = CreateServerManager(outputReader.Object);
            serverManager.ProcessConsoleHookOutput = true;
            Assert.True(serverManager.AttachToExistingProcess(second.Id).Success);

            // Chat commands are dispatched on a background worker, so asserting an
            // empty list straight after raising the event passes whether or not the
            // output was dropped. Wait for the command that must never arrive.
            var dispatched = new TaskCompletionSource<string>();
            serverManager.ChatCommandReceived += (_, _, _, message) => dispatched.TrySetResult(message);

            var record = BuildChatRecord("10", "0", "StalePlayer", "!vote");
            outputReader.Raise(r => r.OutputReceivedFrom += null, first.Id, record);

            // ... and again once the reader has been retargeted to the new process.
            outputReader.SetupGet(r => r.TargetProcessId).Returns(second.Id);
            outputReader.Raise(r => r.OutputReceivedFrom += null, first.Id, record);

            var settled = await Task.WhenAny(dispatched.Task, Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));
            Assert.True(
                settled != dispatched.Task,
                $"A chat command from the previous attachment was dispatched: {dispatched.Task.Status}");
        }
        finally
        {
            KillIfRunning(first);
            KillIfRunning(second);
        }
    }

    // Checking the generation before the read is not enough - the switch can land
    // while the snapshot is in flight.
    [Fact]
    public async Task TryRefreshPlayersFromHookAsync_WhenAttachmentMovesMidRead_DiscardsTheSnapshot()
    {
        using var first = StartIdleProcess();
        using var second = StartIdleProcess();

        try
        {
            var outputReader = new Mock<IInjectedHookOutputReader>();
            outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);

            var inputWriter = new Mock<IServerInputWriter>();
            var snapshotReader = inputWriter.As<IPlayerSnapshotReader>();
            ServerManager? manager = null;
            snapshotReader
                .Setup(r => r.ReadPlayerSnapshotAsync(first.Id))
                .ReturnsAsync(() =>
                {
                    // Attachment moves while this read is outstanding.
                    manager!.AttachToExistingProcess(second.Id);
                    return (true, "ok", (IReadOnlyList<Player>)
                        [new Player { Name = "PlayerOnFirstProcess", Slot = 1 }]);
                });

            manager = CreateServerManager(outputReader.Object, inputWriter.Object);
            Assert.True(manager.AttachToExistingProcess(first.Id).Success);

            var refreshed = await manager.TryRefreshPlayersFromHookAsync();

            Assert.False(refreshed);
            Assert.Empty(_playerTracker.GetPlayers());
        }
        finally
        {
            KillIfRunning(first);
            KillIfRunning(second);
        }
    }

    // Attaching elsewhere does not stop the server attached before, so its hook would
    // stay patched into a game nothing reads from any more.
    [Fact]
    public async Task AttachingElsewhere_UnloadsTheHookFromTheServerLeftRunning()
    {
        using var first = StartIdleProcess();
        using var second = StartIdleProcess();

        try
        {
            var unloaded = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var outputReader = new Mock<IInjectedHookOutputReader>();
            outputReader.Setup(r => r.UnloadAsync(It.IsAny<int>()))
                .Returns((int pid) =>
                {
                    unloaded.TrySetResult(pid);
                    return Task.FromResult((true, "unloaded"));
                });

            var serverManager = CreateServerManager(outputReader.Object);
            Assert.True(serverManager.AttachToExistingProcess(first.Id).Success);
            outputReader.Verify(r => r.UnloadAsync(It.IsAny<int>()), Times.Never);

            Assert.True(serverManager.AttachToExistingProcess(second.Id).Success);

            Assert.Equal(first.Id, await unloaded.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            outputReader.Verify(r => r.UnloadAsync(second.Id), Times.Never);
        }
        finally
        {
            KillIfRunning(first);
            KillIfRunning(second);
        }
    }

    private ServerManager CreateServerManager(
        IInjectedHookOutputReader outputReader,
        IServerInputWriter? inputWriter = null)
    {

        return new ServerManager(
            _mockConfiguration.Object, TestSettings.Server(), TestSettings.SteamCmd(),
            _mockLogger.Object,
            _playerTracker,
            _trackChangeTracker,
            _serverInfoTracker,
            _mockEvents.Object,
            inputWriter ?? Mock.Of<IServerInputWriter>(),
            outputReader);
    }

    // The chat queue is the longest gap between accepting output and acting on it,
    // and a chat command acts on the server. One accepted under attachment A must not
    // run after attachment has moved to B.
    [Fact]
    public async Task ChatCommand_QueuedBeforeAnAttachmentSwitch_DoesNotRunAfterIt()
    {
        using var first = StartIdleProcess();
        using var second = StartIdleProcess();

        try
        {
            var outputReader = new Mock<IInjectedHookOutputReader>();
            outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);

            var serverManager = CreateServerManager(outputReader.Object);
            Assert.True(serverManager.AttachToExistingProcess(first.Id).Success);

            // Hold the worker on the first command so the second is still queued when
            // attachment moves - otherwise the race is won by luck rather than tested.
            var firstCommandRunning = new TaskCompletionSource();
            var releaseWorker = new TaskCompletionSource();
            var executed = new List<string>();
            serverManager.ChatCommandReceived += (_, _, _, message) =>
            {
                lock (executed) { executed.Add(message); }
                if (message == "!first")
                {
                    firstCommandRunning.TrySetResult();
                    releaseWorker.Task.GetAwaiter().GetResult();
                }
            };

            outputReader.Raise(
                r => r.OutputReceivedFrom += null,
                first.Id,
                BuildChatRecord("10", "0", "Player", "!first"));
            await firstCommandRunning.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            outputReader.Raise(
                r => r.OutputReceivedFrom += null,
                first.Id,
                BuildChatRecord("10", "0", "Player", "!queued"));

            // Attachment moves while !queued is still sitting in the queue.
            Assert.True(serverManager.AttachToExistingProcess(second.Id).Success);
            releaseWorker.TrySetResult();

            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            lock (executed)
            {
                Assert.DoesNotContain("!queued", executed);
            }
        }
        finally
        {
            KillIfRunning(first);
            KillIfRunning(second);
        }
    }

    // The dequeue check is not the last word: a handler can pass it and then block
    // - on the command semaphore, on a vote - while attachment moves. The target PID
    // is chosen after that wait, so the check has to happen there too.
    [Fact]
    public async Task ChatCommand_DequeuedThenDelayed_DoesNotDispatchToTheNewAttachment()
    {
        using var first = StartIdleProcess();
        using var second = StartIdleProcess();

        try
        {
            var outputReader = new Mock<IInjectedHookOutputReader>();
            outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);

            var inputWriter = new Mock<IServerInputWriter>();
            inputWriter
                .Setup(w => w.SendCommandAsync(It.IsAny<string>(), It.IsAny<int>()))
                .ReturnsAsync((true, "sent"));

            var serverManager = CreateServerManager(outputReader.Object, inputWriter.Object);
            Assert.True(serverManager.AttachToExistingProcess(first.Id).Success);

            var handlerRunning = new TaskCompletionSource();
            var releaseHandler = new TaskCompletionSource();
            var sendResult = new TaskCompletionSource<(bool Success, string Message)>();
            serverManager.ChatCommandReceived += (session, _, _, _) =>
            {
                handlerRunning.TrySetResult();
                // Stand in for any wait a handler makes before dispatching.
                releaseHandler.Task.GetAwaiter().GetResult();
                sendResult.TrySetResult(serverManager.SendCommandAsync(session, "/kick 1").GetAwaiter().GetResult());
            };

            outputReader.Raise(
                r => r.OutputReceivedFrom += null,
                first.Id,
                BuildChatRecord("10", "0", "Player", "!kick"));

            // Dequeued and running, so the queue check has already been passed.
            await handlerRunning.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(serverManager.AttachToExistingProcess(second.Id).Success);
            releaseHandler.TrySetResult();

            var result = await sendResult.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.False(result.Success);
            Assert.Contains("Attachment moved", result.Message);
            inputWriter.Verify(
                w => w.SendCommandAsync(It.IsAny<string>(), second.Id),
                Times.Never);
        }
        finally
        {
            KillIfRunning(first);
            KillIfRunning(second);
        }
    }

    // A -> B -> A. The PID is identical either side of the round trip, so a PID
    // check accepts work queued under the first attachment. Identity has to be
    // monotonic, not a property of the process.
    [Fact]
    public async Task ChatCommand_WhenAttachmentReturnsToTheSameProcess_IsStillRefused()
    {
        using var first = StartIdleProcess();
        using var second = StartIdleProcess();

        try
        {
            var outputReader = new Mock<IInjectedHookOutputReader>();
            outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);

            var inputWriter = new Mock<IServerInputWriter>();
            inputWriter
                .Setup(w => w.SendCommandAsync(It.IsAny<string>(), It.IsAny<int>()))
                .ReturnsAsync((true, "sent"));

            var serverManager = CreateServerManager(outputReader.Object, inputWriter.Object);
            Assert.True(serverManager.AttachToExistingProcess(first.Id).Success);

            var handlerRunning = new TaskCompletionSource();
            var releaseHandler = new TaskCompletionSource();
            var sendResult = new TaskCompletionSource<(bool Success, string Message)>();
            serverManager.ChatCommandReceived += (session, _, _, _) =>
            {
                handlerRunning.TrySetResult();
                releaseHandler.Task.GetAwaiter().GetResult();
                sendResult.TrySetResult(serverManager.SendCommandAsync(session, "/kick 1").GetAwaiter().GetResult());
            };

            outputReader.Raise(
                r => r.OutputReceivedFrom += null,
                first.Id,
                BuildChatRecord("10", "0", "Player", "!kick"));
            await handlerRunning.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            // Away and back again: same PID, different attachment.
            Assert.True(serverManager.AttachToExistingProcess(second.Id).Success);
            Assert.True(serverManager.AttachToExistingProcess(first.Id).Success);
            releaseHandler.TrySetResult();

            var result = await sendResult.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.False(result.Success);
            Assert.Contains("Attachment moved", result.Message);
            inputWriter.Verify(
                w => w.SendCommandAsync(It.IsAny<string>(), It.IsAny<int>()),
                Times.Never);
        }
        finally
        {
            KillIfRunning(first);
            KillIfRunning(second);
        }
    }

    // ---- Attachment sessions (#40) ----------------------------------------------

    [Fact]
    public void AttachmentSession_IsNewOnEveryAttach_EvenBackToTheSameProcess()
    {
        using var first = StartIdleProcess();
        using var second = StartIdleProcess();

        try
        {
            var outputReader = new Mock<IInjectedHookOutputReader>();
            outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);
            var serverManager = CreateServerManager(outputReader.Object);

            Assert.True(serverManager.AttachToExistingProcess(first.Id).Success);
            var onFirst = serverManager.CurrentSession!;
            Assert.True(serverManager.AttachToExistingProcess(second.Id).Success);
            var onSecond = serverManager.CurrentSession!;
            Assert.True(serverManager.AttachToExistingProcess(first.Id).Success);
            var backOnFirst = serverManager.CurrentSession!;

            Assert.Equal(first.Id, backOnFirst.ProcessId);
            Assert.True(onFirst.Id < onSecond.Id && onSecond.Id < backOnFirst.Id);
            Assert.True(onFirst.Ended.IsCancellationRequested);
            Assert.True(onSecond.Ended.IsCancellationRequested);
            Assert.False(backOnFirst.Ended.IsCancellationRequested);
        }
        finally
        {
            KillIfRunning(first);
            KillIfRunning(second);
        }
    }

    // #40: a hook read made for one attachment reads that server or nothing - never the
    // server attached since, even the same process attached again.
    [Fact]
    public async Task HookReads_UnderAReplacedAttachment_ReadNothing()
    {
        using var first = StartIdleProcess();
        using var second = StartIdleProcess();

        try
        {
            var inputWriter = new Mock<IServerInputWriter>();
            var sessionReader = inputWriter.As<IHookSessionReader>();
            var memoryReader = inputWriter.As<IHookMemoryReader>();
            sessionReader.Setup(r => r.ReadSessionStateAsync(It.IsAny<int>()))
                .ReturnsAsync((true, "OK", new HookSessionState(2, 0, EventCounter: 1, Ended: false)));
            memoryReader.Setup(r => r.ReadModuleMemoryAsync(It.IsAny<int>(), It.IsAny<uint>(), It.IsAny<int>()))
                .ReturnsAsync((true, "OK", new byte[4]));
            var outputReader = new Mock<IInjectedHookOutputReader>();
            outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);
            var serverManager = CreateServerManager(outputReader.Object, inputWriter.Object);

            Assert.True(serverManager.AttachToExistingProcess(first.Id).Success);
            var onFirst = serverManager.CurrentSession!;
            Assert.NotNull(await serverManager.ReadHookSessionAsync(onFirst));
            Assert.NotNull(await serverManager.ReadHookMemoryAsync(onFirst, 0x10, 4));

            Assert.True(serverManager.AttachToExistingProcess(second.Id).Success);
            Assert.True(serverManager.AttachToExistingProcess(first.Id).Success);

            Assert.Null(await serverManager.ReadHookSessionAsync(onFirst));
            Assert.Null(await serverManager.ReadHookMemoryAsync(onFirst, 0x10, 4));
            Assert.Null(await serverManager.ReadHookSessionAsync(null));
            sessionReader.Verify(r => r.ReadSessionStateAsync(It.IsAny<int>()), Times.Once);
            // Event polling reads memory too, at other addresses; only 0x10 is ours.
            memoryReader.Verify(r => r.ReadModuleMemoryAsync(It.IsAny<int>(), 0x10, 4), Times.Once);
        }
        finally
        {
            KillIfRunning(first);
            KillIfRunning(second);
        }
    }

    // A restart starts monitoring after it releases the attachment gate, so another
    // attach can come first. Polling started late must still read the server attached
    // now, not the one the restart began with.
    [Fact]
    public async Task EventPolling_StartedAfterAnotherAttach_ReadsTheCurrentServer()
    {
        using var first = StartIdleProcess();
        using var second = StartIdleProcess();

        try
        {
            var inputWriter = new Mock<IServerInputWriter>();
            var memoryReader = inputWriter.As<IHookMemoryReader>();
            var polledSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            memoryReader.Setup(r => r.ReadModuleMemoryAsync(It.IsAny<int>(), It.IsAny<uint>(), It.IsAny<int>()))
                .Returns((int pid, uint _, int size) =>
                {
                    if (pid == second.Id)
                        polledSecond.TrySetResult();
                    return Task.FromResult((false, "not injected", new byte[size]));
                });
            var outputReader = new Mock<IInjectedHookOutputReader>();
            outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);
            var serverManager = CreateServerManager(outputReader.Object, inputWriter.Object);

            Assert.True(serverManager.AttachToExistingProcess(first.Id).Success);
            Assert.True(serverManager.AttachToExistingProcess(second.Id).Success);
            typeof(ServerManager)
                .GetMethod("StartOutputMonitoring", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(serverManager, null);
            memoryReader.Invocations.Clear();

            await polledSecond.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            memoryReader.Verify(r => r.ReadModuleMemoryAsync(first.Id, It.IsAny<uint>(), It.IsAny<int>()), Times.Never);
        }
        finally
        {
            KillIfRunning(first);
            KillIfRunning(second);
        }
    }

    // A read already in flight when the attachment moves describes the old server, so
    // it is discarded rather than handed to a caller that will act on the new one.
    [Fact]
    public async Task HookRead_InFlightAcrossAnAttachmentSwitch_IsDiscarded()
    {
        using var first = StartIdleProcess();
        using var second = StartIdleProcess();

        try
        {
            var inputWriter = new Mock<IServerInputWriter>();
            var sessionReader = inputWriter.As<IHookSessionReader>();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            sessionReader.Setup(r => r.ReadSessionStateAsync(first.Id)).Returns(async () =>
            {
                started.TrySetResult();
                await release.Task;
                return (true, "OK", (HookSessionState?)new HookSessionState(2, 0, EventCounter: 1, Ended: false));
            });
            var outputReader = new Mock<IInjectedHookOutputReader>();
            outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);
            var serverManager = CreateServerManager(outputReader.Object, inputWriter.Object);

            Assert.True(serverManager.AttachToExistingProcess(first.Id).Success);
            var read = serverManager.ReadHookSessionAsync(serverManager.CurrentSession);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.True(serverManager.AttachToExistingProcess(second.Id).Success);
            release.TrySetResult();

            Assert.Null(await read.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        }
        finally
        {
            KillIfRunning(first);
            KillIfRunning(second);
        }
    }

    // #40: a restart asked for under one attachment must not restart a server attached
    // since, even the same process attached again.
    [Fact]
    public async Task RestartServerViaCommand_UnderAReplacedSession_IsRefused()
    {
        using var first = StartIdleProcess();
        using var second = StartIdleProcess();

        try
        {
            var outputReader = new Mock<IInjectedHookOutputReader>();
            outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);
            var serverManager = CreateServerManager(outputReader.Object);

            Assert.True(serverManager.AttachToExistingProcess(first.Id).Success);
            var onFirst = serverManager.CurrentSession!;
            Assert.True(serverManager.AttachToExistingProcess(second.Id).Success);
            var onSecond = serverManager.CurrentSession!;
            Assert.True(serverManager.AttachToExistingProcess(first.Id).Success);

            foreach (var stale in new[] { onFirst, onSecond })
            {
                var result = await serverManager.RestartServerViaCommandAsync(stale);
                Assert.False(result.Success);
                Assert.Equal("Attachment changed before restart.", result.Message);
            }

            Assert.Equal("Server is not running", (await serverManager.RestartServerViaCommandAsync(null)).Message);
        }
        finally
        {
            KillIfRunning(first);
            KillIfRunning(second);
        }
    }

    // Reinjecting restarts the hook's I/O, not the attachment, so work accepted before
    // it still belongs to the server afterwards.
    [Fact]
    public async Task AttachmentSession_SurvivesAReinject()
    {
        _mockConfiguration.Setup(c => c["WreckfestServer:SupportedBuild"]).Returns("1.308438");
        var pid = Process.GetCurrentProcess().Id;
        var injectedHookReader = new Mock<IInjectedHookOutputReader>();
        injectedHookReader.Setup(r => r.InjectAsync(pid)).ReturnsAsync((true, "injected"));
        var serverManager = CreateTestServerManager(injectedHookReader.Object, "1.308438");
        serverManager.AttachToExistingProcess(pid);
        var session = serverManager.CurrentSession!;

        Assert.True((await serverManager.InjectConsoleHookAsync(pid)).Success);
        Assert.True((await serverManager.InjectConsoleHookAsync(pid)).Success);

        Assert.Equal(session, serverManager.CurrentSession);
        Assert.False(session.Ended.IsCancellationRequested);
    }

    // The semaphore is the last wait before a command goes out, so it is where the
    // attachment most often moves underneath a caller.
    [Fact]
    public async Task SendCommandAsync_WhenTheAttachmentMovesWhileWaitingForTheSemaphore_IsRefused()
    {
        using var first = StartIdleProcess();
        using var second = StartIdleProcess();

        try
        {
            var outputReader = new Mock<IInjectedHookOutputReader>();
            outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);
            var holding = new TaskCompletionSource<(bool Success, string Message)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var inputWriter = new Mock<IServerInputWriter>();
            inputWriter
                .Setup(w => w.SendCommandAsync("/message one", It.IsAny<int>()))
                .Returns(holding.Task);
            inputWriter
                .Setup(w => w.SendCommandAsync("/message two", It.IsAny<int>()))
                .ReturnsAsync((true, "sent"));

            var serverManager = CreateServerManager(outputReader.Object, inputWriter.Object);
            Assert.True(serverManager.AttachToExistingProcess(first.Id).Success);
            var session = serverManager.CurrentSession;

            var holder = serverManager.SendCommandAsync(session, "/message one");
            var waiter = serverManager.SendCommandAsync(session, "/message two");
            Assert.False(waiter.IsCompleted);

            Assert.True(serverManager.AttachToExistingProcess(second.Id).Success);
            holding.SetResult((true, "sent"));
            await holder.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            var result = await waiter.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.False(result.Success);
            Assert.Contains("Attachment moved", result.Message);
            inputWriter.Verify(w => w.SendCommandAsync("/message two", It.IsAny<int>()), Times.Never);
        }
        finally
        {
            KillIfRunning(first);
            KillIfRunning(second);
        }
    }

    // Still in the queue, not yet handed to a handler, when the attachment moves.
    [Fact]
    public async Task ChatCommand_StillQueuedWhenTheAttachmentMoves_IsNeverHandled()
    {
        using var first = StartIdleProcess();
        using var second = StartIdleProcess();

        try
        {
            var outputReader = new Mock<IInjectedHookOutputReader>();
            outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);
            var serverManager = CreateServerManager(outputReader.Object);
            Assert.True(serverManager.AttachToExistingProcess(first.Id).Success);

            var handled = new List<string>();
            // Asynchronous continuations: otherwise the rest of this test runs inline on the
            // chat worker when the handler signals, and blocks the queue it is waiting on.
            var firstRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirst = new TaskCompletionSource();
            serverManager.ChatCommandReceived += (_, _, _, message) =>
            {
                lock (handled)
                {
                    handled.Add(message);
                }

                if (message == "!first")
                {
                    firstRunning.TrySetResult();
                    releaseFirst.Task.GetAwaiter().GetResult();
                }
            };

            outputReader.Raise(r => r.OutputReceivedFrom += null, first.Id, BuildChatRecord("10", "0", "Player", "!first"));
            await firstRunning.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            outputReader.Raise(r => r.OutputReceivedFrom += null, first.Id, BuildChatRecord("10", "0", "Player", "!second"));

            Assert.True(serverManager.AttachToExistingProcess(second.Id).Success);
            releaseFirst.TrySetResult();

            // A marker raised under the new attachment, so its arrival proves the queue
            // has been worked past the stale command.
            outputReader.Raise(r => r.OutputReceivedFrom += null, second.Id, BuildChatRecord("10", "0", "Player", "!marker"));
            WaitForChat(() => { lock (handled) { return handled.Contains("!marker"); } });

            var log = string.Join(" | ", _mockLogger.Invocations.Select(i => string.Join(",", i.Arguments.Select(x => x?.ToString()))));
            lock (handled)
            {
                Assert.True(handled.SequenceEqual(["!first", "!marker"]), log);
            }
        }
        finally
        {
            KillIfRunning(first);
            KillIfRunning(second);
        }
    }

    private static Process StartIdleProcess()
    {
        var process = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -Command Start-Sleep -Seconds 30",
            UseShellExecute = false,
            CreateNoWindow = true
        });
        Assert.NotNull(process);
        return process!;
    }

    private static void KillIfRunning(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill();
            process.WaitForExit(5000);
        }
    }

    [Fact]
    public async Task SendCommandAsync_WhenServerNotRunning_ReturnsFailure()
    {
        // Act
        var result = await _serverManager.SendCommandAsync(_serverManager.CurrentSession, "test command");

        // Assert
        Assert.False(result.Success);
        Assert.Contains("not running", result.Message);
    }

    [Fact]
    public async Task SendCommandAsync_WhenInputWriterInjected_UsesInjectedWriter()
    {
        // Arrange
        var inputWriter = new Mock<IServerInputWriter>();
        inputWriter
            .Setup(w => w.SendCommandAsync("status", Process.GetCurrentProcess().Id))
            .ReturnsAsync((true, "sent by injected input"));

        var outputReader = new Mock<IInjectedHookOutputReader>();
        outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);
        outputReader.Setup(r => r.StartAsync(It.IsAny<int>())).ReturnsAsync(true);
        outputReader.Setup(r => r.StopAsync()).Returns(Task.CompletedTask);


        var serverManager = new ServerManager(
            _mockConfiguration.Object, TestSettings.Server(), TestSettings.SteamCmd(),
            _mockLogger.Object,
            _playerTracker,
            _trackChangeTracker,
            _serverInfoTracker,
            _mockEvents.Object,
            inputWriter.Object,
            outputReader.Object);

        serverManager.AttachToExistingProcess(Process.GetCurrentProcess().Id);

        // Act
        var result = await serverManager.SendCommandAsync(serverManager.CurrentSession, "status");

        // Assert
        Assert.True(result.Success);
        Assert.Equal("sent by injected input", result.Message);
        inputWriter.Verify(w => w.SendCommandAsync("status", Process.GetCurrentProcess().Id), Times.Once);
    }

    [Fact]
    public async Task SendCommandAsync_TrimsTrailingLineBreaksBeforeInputWriter()
    {
        // Arrange
        var inputWriter = new Mock<IServerInputWriter>();
        inputWriter
            .Setup(w => w.SendCommandAsync("/message hello", Process.GetCurrentProcess().Id))
            .ReturnsAsync((true, "sent"));

        var outputReader = new Mock<IInjectedHookOutputReader>();
        outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);
        outputReader.Setup(r => r.StartAsync(It.IsAny<int>())).ReturnsAsync(true);
        outputReader.Setup(r => r.StopAsync()).Returns(Task.CompletedTask);


        var serverManager = new ServerManager(
            _mockConfiguration.Object, TestSettings.Server(), TestSettings.SteamCmd(),
            _mockLogger.Object,
            _playerTracker,
            _trackChangeTracker,
            _serverInfoTracker,
            _mockEvents.Object,
            inputWriter.Object,
            outputReader.Object);

        serverManager.AttachToExistingProcess(Process.GetCurrentProcess().Id);

        // Act
        var result = await serverManager.SendCommandAsync(serverManager.CurrentSession, "/message hello\r\n");

        // Assert
        Assert.True(result.Success);
        inputWriter.Verify(w => w.SendCommandAsync("/message hello", Process.GetCurrentProcess().Id), Times.Once);
        inputWriter.Verify(w => w.SendCommandAsync(It.Is<string>(command => command.Contains('\r') || command.Contains('\n')), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task SendCommandAsync_WhenOnlyLineBreaks_ReturnsEmptyCommand()
    {
        // Arrange
        var inputWriter = new Mock<IServerInputWriter>();
        var outputReader = new Mock<IInjectedHookOutputReader>();
        outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);
        outputReader.Setup(r => r.StartAsync(It.IsAny<int>())).ReturnsAsync(true);
        outputReader.Setup(r => r.StopAsync()).Returns(Task.CompletedTask);


        var serverManager = new ServerManager(
            _mockConfiguration.Object, TestSettings.Server(), TestSettings.SteamCmd(),
            _mockLogger.Object,
            _playerTracker,
            _trackChangeTracker,
            _serverInfoTracker,
            _mockEvents.Object,
            inputWriter.Object,
            outputReader.Object);

        serverManager.AttachToExistingProcess(Process.GetCurrentProcess().Id);

        // Act
        var result = await serverManager.SendCommandAsync(serverManager.CurrentSession, "\r\n");

        // Assert
        Assert.False(result.Success);
        Assert.Equal("Command cannot be empty", result.Message);
        inputWriter.Verify(w => w.SendCommandAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task TryRefreshPlayersFromHookAsync_WhenInjectedHookSnapshotSucceeds_UpdatesPlayerTracker()
    {
        // Arrange

        var inputWriter = new Mock<IServerInputWriter>();
        inputWriter
            .As<IPlayerSnapshotReader>()
            .Setup(w => w.ReadPlayerSnapshotAsync(Process.GetCurrentProcess().Id))
            .ReturnsAsync((true, "ok", new[]
            {
                new Models.Player { Name = "Procat", Slot = 1, IsBot = false, JoinedAt = DateTime.UtcNow },
                new Models.Player { Name = "eRacer", Slot = 2, IsBot = true, JoinedAt = DateTime.UtcNow }
            }));

        var outputReader = new Mock<IInjectedHookOutputReader>();
        outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);
        outputReader.Setup(r => r.StartAsync(It.IsAny<int>())).ReturnsAsync(true);
        outputReader.Setup(r => r.StopAsync()).Returns(Task.CompletedTask);


        var serverManager = new ServerManager(
            _mockConfiguration.Object, TestSettings.Server(), TestSettings.SteamCmd(),
            _mockLogger.Object,
            _playerTracker,
            _trackChangeTracker,
            _serverInfoTracker,
            _mockEvents.Object,
            inputWriter.Object,
            outputReader.Object);

        serverManager.AttachToExistingProcess(Process.GetCurrentProcess().Id);

        // Act
        var refreshed = await serverManager.TryRefreshPlayersFromHookAsync();

        // Assert
        Assert.True(refreshed);
        var (humans, total) = _playerTracker.GetPlayerCount();
        Assert.Equal(1, humans);
        Assert.Equal(2, total);
        Assert.Contains(_playerTracker.GetPlayers(), player => player.Name == "Procat" && player.Slot == 1);
    }

    [Fact]
    public async Task TryRefreshPlayersFromHookAsync_ReadsSnapshotAndDoesNotFallBackToListCommand()
    {
        // Arrange

        var inputWriter = new Mock<IServerInputWriter>();
        inputWriter
            .As<IPlayerSnapshotReader>()
            .Setup(w => w.ReadPlayerSnapshotAsync(It.IsAny<int>()))
            .ReturnsAsync((true, "ok", Array.Empty<Models.Player>()));

        var outputReader = new Mock<IInjectedHookOutputReader>();
        outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);
        outputReader.Setup(r => r.StartAsync(It.IsAny<int>())).ReturnsAsync(true);
        outputReader.Setup(r => r.StopAsync()).Returns(Task.CompletedTask);


        var serverManager = new ServerManager(
            _mockConfiguration.Object, TestSettings.Server(), TestSettings.SteamCmd(),
            _mockLogger.Object,
            _playerTracker,
            _trackChangeTracker,
            _serverInfoTracker,
            _mockEvents.Object,
            inputWriter.Object,
            outputReader.Object);

        serverManager.AttachToExistingProcess(Process.GetCurrentProcess().Id);

        // Act
        var refreshed = await serverManager.TryRefreshPlayersFromHookAsync();

        // Assert
        Assert.True(refreshed);
        inputWriter.As<IPlayerSnapshotReader>().Verify(w => w.ReadPlayerSnapshotAsync(It.IsAny<int>()), Times.Once);
        inputWriter.Verify(w => w.SendCommandAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task SendCommandAsync_WhenCalledConcurrently_SerializesInputWriterCalls()
    {
        // Arrange
        var activeCalls = 0;
        var maxActiveCalls = 0;
        var inputWriter = new Mock<IServerInputWriter>();
        inputWriter
            .Setup(w => w.SendCommandAsync(It.IsAny<string>(), Process.GetCurrentProcess().Id))
            .Returns(async () =>
            {
                var current = Interlocked.Increment(ref activeCalls);
                maxActiveCalls = Math.Max(maxActiveCalls, current);
                await Task.Delay(50);
                Interlocked.Decrement(ref activeCalls);
                return (true, "sent");
            });

        var outputReader = new Mock<IInjectedHookOutputReader>();
        outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);
        outputReader.Setup(r => r.StartAsync(It.IsAny<int>())).ReturnsAsync(true);
        outputReader.Setup(r => r.StopAsync()).Returns(Task.CompletedTask);


        var serverManager = new ServerManager(
            _mockConfiguration.Object, TestSettings.Server(), TestSettings.SteamCmd(),
            _mockLogger.Object,
            _playerTracker,
            _trackChangeTracker,
            _serverInfoTracker,
            _mockEvents.Object,
            inputWriter.Object,
            outputReader.Object);

        serverManager.AttachToExistingProcess(Process.GetCurrentProcess().Id);

        // Act
        await Task.WhenAll(
            serverManager.SendCommandAsync(serverManager.CurrentSession, "/message one"),
            serverManager.SendCommandAsync(serverManager.CurrentSession, "/message two"),
            serverManager.SendCommandAsync(serverManager.CurrentSession, "/message three"));

        // Assert
        Assert.Equal(1, maxActiveCalls);
    }

    [Fact]
    public async Task InjectConsoleHookAsync_WhenProcessIdIsInvalid_ReturnsFailure()
    {
        // Act
        var result = await _serverManager.InjectConsoleHookAsync(-1);

        // Assert
        Assert.False(result.Success);
        Assert.Contains("Could not check process -1", result.Message);
    }

    [Fact]
    public async Task InjectConsoleHookAsync_WhenBuildMatches_DelegatesToInjectedHookOutputReader()
    {
        // Arrange
        _mockConfiguration.Setup(c => c["WreckfestServer:SupportedBuild"])
            .Returns("1.308438");
        var inputWriter = new Mock<IServerInputWriter>();
        var outputReader = new Mock<IInjectedHookOutputReader>();
        outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);
        outputReader.Setup(r => r.StartAsync(It.IsAny<int>())).ReturnsAsync(true);
        outputReader.Setup(r => r.StopAsync()).Returns(Task.CompletedTask);

        var injectedHookReader = new Mock<IInjectedHookOutputReader>();
        injectedHookReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);
        injectedHookReader
            .Setup(r => r.InjectAsync(Process.GetCurrentProcess().Id))
            .ReturnsAsync((true, "injected through reader"));


        var serverManager = new TestServerManager(
            _mockConfiguration.Object,
            _mockLogger.Object,
            _playerTracker,
            _trackChangeTracker,
            _serverInfoTracker,
            _mockEvents.Object,
            inputWriter.Object,
            injectedHookReader.Object,
            "1.308438");
        serverManager.AttachToExistingProcess(Process.GetCurrentProcess().Id);

        // Act
        var result = await serverManager.InjectConsoleHookAsync(Process.GetCurrentProcess().Id);

        // Assert
        Assert.True(result.Success);
        Assert.Equal("injected through reader", result.Message);
        injectedHookReader.Verify(r => r.InjectAsync(Process.GetCurrentProcess().Id), Times.Once);
    }

    [Fact]
    public async Task InjectConsoleHookAsync_WhenBuildMismatches_RefusesWithoutInjecting()
    {
        _mockConfiguration.Setup(c => c["WreckfestServer:SupportedBuild"])
            .Returns("1.308438");
        var injectedHookReader = new Mock<IInjectedHookOutputReader>();
        var serverManager = CreateTestServerManager(injectedHookReader.Object, "1.999999");
        serverManager.AttachToExistingProcess(Process.GetCurrentProcess().Id);

        var result = await serverManager.InjectConsoleHookAsync(Process.GetCurrentProcess().Id);

        Assert.False(result.Success);
        Assert.Contains("1.999999", result.Message);
        Assert.Contains("1.308438", result.Message);
        injectedHookReader.Verify(r => r.InjectAsync(It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task InjectConsoleHookAsync_WhenBuildIsUnreadable_RefusesWithoutInjecting()
    {
        _mockConfiguration.Setup(c => c["WreckfestServer:SupportedBuild"])
            .Returns("1.308438");
        var injectedHookReader = new Mock<IInjectedHookOutputReader>();
        var serverManager = CreateTestServerManager(injectedHookReader.Object, null);
        serverManager.AttachToExistingProcess(Process.GetCurrentProcess().Id);

        var result = await serverManager.InjectConsoleHookAsync(Process.GetCurrentProcess().Id);

        Assert.False(result.Success);
        Assert.Contains("<unreadable>", result.Message);
        Assert.Contains("1.308438", result.Message);
        injectedHookReader.Verify(r => r.InjectAsync(It.IsAny<int>()), Times.Never);
        // The window exists, so its title is final: nothing to wait for.
        Assert.Equal(1, serverManager.WindowChecks);
    }

    [Fact]
    public async Task InjectConsoleHookAsync_WhenTheWindowAppearsWhileRetrying_Injects()
    {
        _mockConfiguration.Setup(c => c["WreckfestServer:SupportedBuild"])
            .Returns("1.308438");
        var injectedHookReader = new Mock<IInjectedHookOutputReader>();
        injectedHookReader
            .Setup(r => r.InjectAsync(Process.GetCurrentProcess().Id))
            .ReturnsAsync((true, "injected"));
        var serverManager = CreateTestServerManager(injectedHookReader.Object, "1.308438");
        serverManager.ChecksWithoutWindow = 3;
        serverManager.AttachToExistingProcess(Process.GetCurrentProcess().Id);

        var result = await serverManager.InjectConsoleHookAsync(Process.GetCurrentProcess().Id);

        Assert.True(result.Success, result.Message);
        Assert.Equal(4, serverManager.WindowChecks);
        injectedHookReader.Verify(r => r.InjectAsync(Process.GetCurrentProcess().Id), Times.Once);
    }

    [Fact]
    public async Task InjectConsoleHookAsync_WhileAnotherIsInProgress_RefusesAndDisablesInjection()
    {
        _mockConfiguration.Setup(c => c["WreckfestServer:SupportedBuild"])
            .Returns("1.308438");
        var pid = Process.GetCurrentProcess().Id;
        var release = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var injectedHookReader = new Mock<IInjectedHookOutputReader>();
        injectedHookReader.Setup(r => r.InjectAsync(pid)).Returns(release.Task);
        var serverManager = CreateTestServerManager(injectedHookReader.Object, "1.308438");
        serverManager.AttachToExistingProcess(pid);

        var first = serverManager.InjectConsoleHookAsync(pid);

        // What the Process Manager's refresh asks before re-enabling INJECT.
        Assert.True(serverManager.IsInjectionInProgress);
        Assert.False(serverManager.CanInjectInto(pid));

        var second = await serverManager.InjectConsoleHookAsync(pid);
        Assert.False(second.Success);
        Assert.Contains("already in progress", second.Message);

        release.SetResult((true, "injected"));
        Assert.True((await first).Success);
        Assert.False(serverManager.IsInjectionInProgress);
        Assert.True(serverManager.CanInjectInto(pid));
        injectedHookReader.Verify(r => r.InjectAsync(pid), Times.Once);
    }

    [Fact]
    public async Task InjectConsoleHookAsync_WhenItFails_ReleasesTheInProgressFlag()
    {
        var injectedHookReader = new Mock<IInjectedHookOutputReader>();
        var serverManager = CreateTestServerManager(injectedHookReader.Object, "1.308438");
        serverManager.AttachToExistingProcess(Process.GetCurrentProcess().Id);

        // No SupportedBuild configured, so the build check refuses.
        var result = await serverManager.InjectConsoleHookAsync(Process.GetCurrentProcess().Id);

        Assert.False(result.Success);
        Assert.False(serverManager.IsInjectionInProgress);
    }

    [Fact]
    public async Task InjectConsoleHookAsync_WhenTheWindowNeverAppears_RefusesAfterTheRetries()
    {
        _mockConfiguration.Setup(c => c["WreckfestServer:SupportedBuild"])
            .Returns("1.308438");
        var injectedHookReader = new Mock<IInjectedHookOutputReader>();
        var serverManager = CreateTestServerManager(injectedHookReader.Object, "1.308438");
        serverManager.ChecksWithoutWindow = int.MaxValue;
        serverManager.AttachToExistingProcess(Process.GetCurrentProcess().Id);

        var result = await serverManager.InjectConsoleHookAsync(Process.GetCurrentProcess().Id);

        Assert.False(result.Success);
        Assert.Contains("still starting", result.Message);
        Assert.DoesNotContain("<unreadable>", result.Message);
        Assert.Equal(1 + ServerManager.ServerWindowRetries, serverManager.WindowChecks);
        injectedHookReader.Verify(r => r.InjectAsync(It.IsAny<int>()), Times.Never);
    }

    private const string SupportedHash = "87B3C5A9253CA67AEBF867B475B149E0964BC24AA1C117FF62CD5AEC89DCB85B";

    private void ConfigureSupportedBuildWithHash()
    {
        _mockConfiguration.Setup(c => c["WreckfestServer:SupportedBuild"]).Returns("1.308438");
        _mockConfiguration.Setup(c => c["WreckfestServer:SupportedBuildSha256"]).Returns(SupportedHash);
    }

    [Fact]
    public async Task InjectConsoleHookAsync_WithAHashAndNoWindowEver_InjectsAfterTheWait()
    {
        // A server run from a service: its console is on a hidden desktop, so no window ever.
        ConfigureSupportedBuildWithHash();
        var injectedHookReader = new Mock<IInjectedHookOutputReader>();
        injectedHookReader
            .Setup(r => r.InjectAsync(Process.GetCurrentProcess().Id))
            .ReturnsAsync((true, "injected"));
        var serverManager = CreateTestServerManager(injectedHookReader.Object, null);
        serverManager.ChecksWithoutWindow = int.MaxValue;
        serverManager.ExecutableHash = SupportedHash.ToLowerInvariant();
        serverManager.AttachToExistingProcess(Process.GetCurrentProcess().Id);

        var result = await serverManager.InjectConsoleHookAsync(Process.GetCurrentProcess().Id);

        Assert.True(result.Success, result.Message);
        Assert.Equal(1 + ServerManager.ServerWindowRetries, serverManager.WindowChecks);
        injectedHookReader.Verify(r => r.InjectAsync(Process.GetCurrentProcess().Id), Times.Once);
    }

    [Fact]
    public async Task InjectConsoleHookAsync_WithAHashThatDiffers_RefusesEvenWhenTheTitleMatches()
    {
        ConfigureSupportedBuildWithHash();
        var injectedHookReader = new Mock<IInjectedHookOutputReader>();
        var serverManager = CreateTestServerManager(injectedHookReader.Object, "1.308438");
        serverManager.ExecutableHash = new string('A', 64);
        serverManager.AttachToExistingProcess(Process.GetCurrentProcess().Id);

        var result = await serverManager.InjectConsoleHookAsync(Process.GetCurrentProcess().Id);

        Assert.False(result.Success);
        Assert.Contains(new string('A', 64), result.Message);
        Assert.Contains("1.308438", result.Message);
        injectedHookReader.Verify(r => r.InjectAsync(It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task InjectConsoleHookAsync_WithAHashButAnUnreadableExecutable_Refuses()
    {
        ConfigureSupportedBuildWithHash();
        var injectedHookReader = new Mock<IInjectedHookOutputReader>();
        var serverManager = CreateTestServerManager(injectedHookReader.Object, "1.308438");
        serverManager.ExecutableHash = null;
        serverManager.AttachToExistingProcess(Process.GetCurrentProcess().Id);

        var result = await serverManager.InjectConsoleHookAsync(Process.GetCurrentProcess().Id);

        Assert.False(result.Success);
        Assert.Contains("<unreadable>", result.Message);
        injectedHookReader.Verify(r => r.InjectAsync(It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task InjectConsoleHookAsync_WithAHashAndAWindow_InjectsWithoutWaiting()
    {
        ConfigureSupportedBuildWithHash();
        var injectedHookReader = new Mock<IInjectedHookOutputReader>();
        injectedHookReader
            .Setup(r => r.InjectAsync(Process.GetCurrentProcess().Id))
            .ReturnsAsync((true, "injected"));
        // The title is not read at all once a hash is configured.
        var serverManager = CreateTestServerManager(injectedHookReader.Object, null);
        serverManager.ExecutableHash = SupportedHash;
        serverManager.AttachToExistingProcess(Process.GetCurrentProcess().Id);

        var result = await serverManager.InjectConsoleHookAsync(Process.GetCurrentProcess().Id);

        Assert.True(result.Success, result.Message);
        Assert.Equal(1, serverManager.WindowChecks);
    }

    [Fact]
    public async Task InjectConsoleHookAsync_WhenSupportedBuildIsNotConfigured_RefusesWithoutInjecting()
    {
        var injectedHookReader = new Mock<IInjectedHookOutputReader>();
        var serverManager = CreateTestServerManager(injectedHookReader.Object, "1.308438");
        serverManager.AttachToExistingProcess(Process.GetCurrentProcess().Id);

        var result = await serverManager.InjectConsoleHookAsync(Process.GetCurrentProcess().Id);

        Assert.False(result.Success);
        Assert.Contains("1.308438", result.Message);
        Assert.Contains("<not configured>", result.Message);
        injectedHookReader.Verify(r => r.InjectAsync(It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task InjectConsoleHookAsync_WhenNoProcessIsAttached_RefusesWithoutInjecting()
    {
        var injectedHookReader = new Mock<IInjectedHookOutputReader>();
        var serverManager = CreateTestServerManager(injectedHookReader.Object, "1.308438");

        var result = await serverManager.InjectConsoleHookAsync(Process.GetCurrentProcess().Id);

        Assert.False(result.Success);
        Assert.Contains("Injection refused", result.Message);
        Assert.Contains("no process is attached", result.Message);
        injectedHookReader.Verify(r => r.InjectAsync(It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task InjectConsoleHookAsync_WhenRequestedProcessIsNotAttached_RefusesWithoutInjecting()
    {
        var injectedHookReader = new Mock<IInjectedHookOutputReader>();
        var serverManager = CreateTestServerManager(injectedHookReader.Object, "1.308438");
        var attachedProcessId = Process.GetCurrentProcess().Id;
        Assert.True(serverManager.AttachToExistingProcess(attachedProcessId).Success);

        using var requestedProcess = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c ping 127.0.0.1 -n 10 > nul",
            CreateNoWindow = true,
            UseShellExecute = false
        })!;

        try
        {
            var result = await serverManager.InjectConsoleHookAsync(requestedProcess.Id);

            Assert.False(result.Success);
            Assert.Contains($"attached process is {attachedProcessId}", result.Message);
            Assert.Contains($"requested process is {requestedProcess.Id}", result.Message);
            injectedHookReader.Verify(r => r.InjectAsync(It.IsAny<int>()), Times.Never);
        }
        finally
        {
            if (!requestedProcess.HasExited)
            {
                requestedProcess.Kill(true);
            }
        }
    }

    [Fact]
    public void StartOutputMonitoring_EnablesInjectedHookOutput()
    {
        // Arrange
        _mockConfiguration.Setup(c => c["WreckfestServer:OutputMode"])
            .Returns(ServerOutputModes.InjectedHook);

        // Act
        InvokeStartOutputMonitoring(_serverManager);

        // Assert
        Assert.True(_serverManager.ProcessConsoleHookOutput);
    }

    [Fact]
    public void ProcessConsoleHookOutput_WhenEnabled_IsReported()
    {
        // Act
        _serverManager.ProcessConsoleHookOutput = true;

        // Assert
        Assert.True(_serverManager.ProcessConsoleHookOutput);
    }

    [Theory]
    [InlineData("Wreckfest 1.308438 64bit - Dedicated Server", "1.308438")]
    [InlineData("Wreckfest 1.2 64bit - Dedicated Server", "1.2")]
    [InlineData("Wreckfest 2.0.15.3 64bit - Dedicated Server", "2.0.15.3")]
    public void ParseServerBuild_ExtractsBuildFromWindowTitle(string title, string expected)
    {
        Assert.Equal(expected, ServerManager.ParseServerBuild(title));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Some Other Console Window")]
    [InlineData("Wreckfest 64bit - Dedicated Server")]
    public void ParseServerBuild_ReturnsNull_WhenTitleHasNoBuild(string? title)
    {
        Assert.Null(ServerManager.ParseServerBuild(title));
    }

    [Theory]
    [InlineData("^9* 17:57:22^0 ^8Procat: ^0test", "* 17:57:22 Procat: test")]
    [InlineData("^:Server message^0", "Server message")]
    [InlineData("   ^0   ", "")]
    public void NormalizeConsoleHookLine_StripsColorCodesAndTrims(string input, string expected)
    {
        // Act
        var result = ServerManager.NormalizeConsoleHookLine(input);

        // Assert
        Assert.Equal(expected, result);
    }

    [Fact]
    public void SubscribeToOutput_DoesNotThrowException()
    {
        // Arrange
        Action<string> callback = (message) => { };

        // Act & Assert
        var exception = Record.Exception(() => _serverManager.ConsoleOutput += callback);
        Assert.Null(exception);
    }

    [Fact]
    public void UnsubscribeFromOutput_DoesNotThrowException()
    {
        // Arrange
        Action<string> callback = (message) => { };
        _serverManager.ConsoleOutput += callback;

        // Act & Assert
        var exception = Record.Exception(() => _serverManager.ConsoleOutput -= callback);
        Assert.Null(exception);
    }

    [Fact]
    public void OnInjectedHookOutputReceived_StructuredChatRecord_RaisesChatCommand()
    {
        // Arrange
        (string PlayerName, bool IsBot, string Message)? received = null;
        _serverManager.ChatCommandReceived += (_, playerName, isBot, message) =>
            received = (playerName, isBot, message);

        // Act
        InvokeOnInjectedHookOutputReceived(
            _serverManager,
            BuildChatRecord("3", "0", "Procat", "!vote mixed_1 6"));

        // Assert
        WaitForChat(() => received != null);
        Assert.NotNull(received);
        Assert.Equal("Procat", received!.Value.PlayerName);
        Assert.False(received.Value.IsBot);
        Assert.Equal("!vote mixed_1 6", received.Value.Message);
    }

    [Fact]
    public void OnInjectedHookOutputReceived_BotChatRecord_RaisesChatCommandWithBotFlag()
    {
        // Arrange
        (string PlayerName, bool IsBot, string Message)? received = null;
        _serverManager.ChatCommandReceived += (_, playerName, isBot, message) =>
            received = (playerName, isBot, message);

        // Act
        InvokeOnInjectedHookOutputReceived(
            _serverManager,
            BuildChatRecord("8", "1", "eRacer", "!yes"));

        // Assert
        WaitForChat(() => received != null);
        Assert.NotNull(received);
        Assert.True(received!.Value.IsBot);
        Assert.Equal("eRacer", received.Value.PlayerName);
    }

    /// <summary>
    /// The reason issue #7 exists: the console regex matches the sender with [^:]+,
    /// so this player's votes are silently dropped. The record keeps the name whole.
    /// </summary>
    [Fact]
    public void OnInjectedHookOutputReceived_SenderNameContainingColon_RaisesChatCommandTheTextPathDrops()
    {
        // Arrange
        var receivedCount = 0;
        (string PlayerName, bool IsBot, string Message)? received = null;
        _serverManager.ChatCommandReceived += (_, playerName, isBot, message) =>
        {
            receivedCount++;
            received = (playerName, isBot, message);
        };

        // Act - the console line for this player matches nothing at all.
        InvokeOnConsoleOutputReceived(_serverManager, "* 22:42:03 Foo:Bar: !vote mixed_1 6");
        Thread.Sleep(150);
        Assert.Equal(0, receivedCount);

        InvokeOnInjectedHookOutputReceived(
            _serverManager,
            BuildChatRecord("10", "0", "Foo:Bar", "!vote mixed_1 6"));

        // Assert
        WaitForChat(() => received != null);
        Assert.NotNull(received);
        Assert.Equal("Foo:Bar", received!.Value.PlayerName);
        Assert.Equal("!vote mixed_1 6", received.Value.Message);
    }

    [Fact]
    public void OnInjectedHookOutputReceived_MaximumLengthMessage_RaisesChatCommandIntact()
    {
        // Arrange - 127 characters is the game's cap; see docs/finding-rvas.md.
        var message = "!say " + new string('x', 122);
        Assert.Equal(127, message.Length);

        (string PlayerName, bool IsBot, string Message)? received = null;
        _serverManager.ChatCommandReceived += (_, playerName, isBot, msg) =>
            received = (playerName, isBot, msg);

        // Act
        InvokeOnInjectedHookOutputReceived(
            _serverManager,
            BuildChatRecord("1", "0", "Procat", message));

        // Assert
        WaitForChat(() => received != null);
        Assert.NotNull(received);
        Assert.Equal(message, received!.Value.Message);
    }

    // Console text is never parsed for chat, with or without a record having been
    // seen. Both travel the same hook pipe, so a text path could not cover the hook
    // being down; it only ever covered record extraction failing, which is exactly
    // when a silently dropped command costs most. The line is reported instead.
    [Fact]
    public void OnInjectedHookOutputReceived_ChatLikeConsoleText_RaisesNoChatCommand()
    {
        // Arrange
        (string PlayerName, bool IsBot, string Message)? received = null;
        _serverManager.ChatCommandReceived += (_, playerName, isBot, message) =>
            received = (playerName, isBot, message);
        _serverManager.ProcessConsoleHookOutput = true;

        // Act
        InvokeOnInjectedHookOutputReceived(_serverManager, "* 22:42:03 Procat: !vote mixed_1 6");

        // Assert
        Thread.Sleep(150);
        Assert.Null(received);
    }

    [Fact]
    public void OnInjectedHookOutputReceived_ConsoleTextAfterARecord_RaisesNoSecondCommand()
    {
        // Arrange
        var receivedCount = 0;
        _serverManager.ChatCommandReceived += (_, _, _, _) => receivedCount++;

        // Act
        InvokeOnInjectedHookOutputReceived(
            _serverManager,
            BuildChatRecord("1", "0", "Procat", "!vote mixed_1 6"));
        WaitForChat(() => receivedCount > 0);

        // The console line the hook prints for that same message arrives next, and
        // must not be handled a second time. Nor must any later one.
        InvokeOnConsoleOutputReceived(_serverManager, "* 22:42:03 Procat: !vote mixed_1 6");
        InvokeOnConsoleOutputReceived(_serverManager, "* 22:43:11 Procat: !yes");
        Thread.Sleep(150);

        // Assert
        Assert.Equal(1, receivedCount);
    }

    [Theory]
    [InlineData("markerOnly")]
    [InlineData("noTerminator")]
    [InlineData("truncatedMidField")]
    [InlineData("missingMessageField")]
    [InlineData("unparsableSlot")]
    [InlineData("consoleLineWithoutNameMarker")]
    [InlineData("consoleLineMissingTheMessage")]
    [InlineData("emptyName")]
    public void OnInjectedHookOutputReceived_MalformedRecord_IsDroppedWithoutRaisingAnything(string scenario)
    {
        // Arrange
        var receivedCount = 0;
        var consoleLines = 0;
        _serverManager.ChatCommandReceived += (_, _, _, _) => receivedCount++;
        _serverManager.ConsoleOutput += _ => consoleLines++;
        _serverManager.ProcessConsoleHookOutput = true;

        var separator = HookChatRecord.FieldSeparator;
        var wellFormed = BuildChatRecord("1", "0", "Procat", "!vote mixed_1 6");
        var malformed = scenario switch
        {
            "markerOnly" => HookChatRecord.Marker,
            "noTerminator" => wellFormed[..^1],
            "truncatedMidField" => wellFormed[..(wellFormed.Length / 2)],
            "missingMessageField" =>
                $"{HookChatRecord.Marker}{separator}1{separator}0{separator}Procat{HookChatRecord.RecordEnd}",
            "unparsableSlot" => BuildChatRecord("notanumber", "0", "Procat", "!yes"),
            "consoleLineWithoutNameMarker" =>
                $"{HookChatRecord.Marker}{separator}1{separator}* 21:37:50 Procat: !yes{separator}!yes{HookChatRecord.RecordEnd}",
            "consoleLineMissingTheMessage" =>
                $"{HookChatRecord.Marker}{separator}1{separator}^8Procat: ^0something else{separator}!yes{HookChatRecord.RecordEnd}",
            "emptyName" => BuildChatRecord("1", "0", "   ", "!yes"),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };

        // Act
        var exception = Xunit.Record.Exception(
            () => InvokeOnInjectedHookOutputReceived(_serverManager, malformed));

        // Assert
        Assert.Null(exception);
        Thread.Sleep(100);
        Assert.Equal(0, receivedCount);

        // A record, even a broken one, is ours: it must not leak into console output.
        Assert.Equal(0, consoleLines);

        // State is intact - a well-formed record afterwards still raises its command.
        InvokeOnInjectedHookOutputReceived(
            _serverManager, BuildChatRecord("1", "0", "Procat", "!vote mixed_1 6"));
        WaitForChat(() => receivedCount > 0);
        Assert.Equal(1, receivedCount);
    }

    [Fact]
    public void OnInjectedHookOutputReceived_OrdinaryChatRecord_RaisesNothing()
    {
        // Arrange
        var receivedCount = 0;
        _serverManager.ChatCommandReceived += (_, _, _, _) => receivedCount++;

        // Act - not a ! command, but it still proves the hook is emitting records.
        InvokeOnInjectedHookOutputReceived(
            _serverManager,
            BuildChatRecord("1", "0", "Procat", "hello world"));

        // Assert
        Thread.Sleep(100);
        Assert.Equal(0, receivedCount);
    }

    [Fact]
    public void OnInjectedHookOutputReceived_StructuredRecord_IsNotFannedOutAsConsoleText()
    {
        // Arrange
        var consoleLines = new List<string>();
        _serverManager.ConsoleOutput += line => consoleLines.Add(line);
        _serverManager.ProcessConsoleHookOutput = true;

        // Act
        InvokeOnInjectedHookOutputReceived(
            _serverManager,
            BuildChatRecord("1", "0", "Procat", "!yes"));

        // Assert
        Assert.Empty(consoleLines);
    }

    /// <summary>
    /// Builds a record the way the hook does. The hook reports only what it observed
    /// - the ring entry, the line the game formatted as "^8&lt;name&gt;: ^0&lt;message&gt;",
    /// and the raw message - so the sender and bot flag are synthesised into the
    /// console line here and derived back out by HookChatRecord.
    /// </summary>
    private static string BuildChatRecord(string ringIndex, string isBot, string name, string message)
    {
        var separator = HookChatRecord.FieldSeparator;
        var displayName = isBot == "1" ? "*" + name : name;
        var consoleLine = $"^9* 21:37:50^0 ^8{displayName}: ^0{message}";
        return $"{HookChatRecord.Marker}{separator}{ringIndex}{separator}{consoleLine}{separator}{message}{HookChatRecord.RecordEnd}";
    }

    private static void InvokeOnInjectedHookOutputReceived(ServerManager serverManager, string output)
    {
        var method = typeof(ServerManager).GetMethod(
            "OnInjectedHookOutputReceived",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        Assert.NotNull(method);
        // A chat command needs an attachment session to arrive under. These cases only
        // need one to exist, so it is set directly: a real attach would also announce
        // itself on the console output these tests count. The stale-source behaviour
        // is covered by HookOutput_FromAPreviousAttachment_IsDropped.
        if (serverManager.CurrentSession == null)
        {
            typeof(ServerManager)
                .GetMethod("SetAttachedProcess", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(serverManager, [Environment.ProcessId, false, null]);
        }

        method.Invoke(serverManager, [Environment.ProcessId, output]);
    }

    private TestServerManager CreateTestServerManager(IInjectedHookOutputReader injectedHookReader, string? build)
    {

        return new TestServerManager(
            _mockConfiguration.Object,
            _mockLogger.Object,
            _playerTracker,
            _trackChangeTracker,
            _serverInfoTracker,
            _mockEvents.Object,
            Mock.Of<IServerInputWriter>(),
            injectedHookReader,
            build);
    }

    // #201 review: a check-then-inject could put the hook into a process the controller had
    // just been switched away from. While an injection runs, the attachment cannot change.
    [Fact]
    public async Task Attach_WhileAnInjectionRuns_IsRefused_AndWorksAfterwards()
    {
        _mockConfiguration.Setup(c => c["WreckfestServer:SupportedBuild"])
            .Returns("1.308438");
        var pid = Process.GetCurrentProcess().Id;
        var release = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var injectedHookReader = new Mock<IInjectedHookOutputReader>();
        injectedHookReader.Setup(r => r.InjectAsync(pid)).Returns(release.Task);
        var serverManager = CreateTestServerManager(injectedHookReader.Object, "1.308438");
        serverManager.AttachToExistingProcess(pid);
        var selection = serverManager.CurrentSelectionId;

        var injecting = serverManager.InjectConsoleHookAsync(pid);
        Assert.True(serverManager.IsInjectionInProgress);
        var during = serverManager.AttachToExistingProcess(pid);

        Assert.False(during.Success);
        Assert.Contains("injection is in progress", during.Message);
        Assert.Equal(selection, serverManager.CurrentSelectionId);

        release.SetResult((true, "injected"));
        Assert.True((await injecting).Success);
        Assert.True(serverManager.AttachToExistingProcess(pid).Success);
        Assert.NotEqual(selection, serverManager.CurrentSelectionId);
    }

    // Starting attaches the new process too, so it waits for a running injection (here past
    // the test's short wait) instead of switching the attachment under it.
    [Fact]
    public async Task Start_WhileAnInjectionRuns_WaitsForIt()
    {
        _mockConfiguration.Setup(c => c["WreckfestServer:SupportedBuild"])
            .Returns("1.308438");
        var pid = Process.GetCurrentProcess().Id;
        var release = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var injectedHookReader = new Mock<IInjectedHookOutputReader>();
        injectedHookReader.Setup(r => r.InjectAsync(pid)).Returns(release.Task);
        var serverManager = CreateTestServerManager(injectedHookReader.Object, "1.308438");
        serverManager.AttachToExistingProcess(pid);

        var injecting = serverManager.InjectConsoleHookAsync(pid);
        Assert.True(serverManager.IsInjectionInProgress);
        var during = await serverManager.StartServerAsync();

        Assert.False(during.Success);
        Assert.Contains("injection is in progress", during.Message);

        release.SetResult((true, "injected"));
        Assert.True((await injecting).Success);

        // Through the gate now: refused for its own reason, the attached process running.
        var after = await serverManager.StartServerAsync();
        Assert.DoesNotContain("injection is in progress", after.Message);
    }

    // #40: one tracked process. A stop after attaching elsewhere stops the attached
    // process only - not one attached or started before.
    [Fact]
    public async Task StopServer_AfterSwitchingAttachment_StopsOnlyTheAttachedProcess()
    {
        using var first = StartIdleProcess();
        using var second = StartIdleProcess();

        try
        {
            var outputReader = new Mock<IInjectedHookOutputReader>();
            outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);
            var serverManager = CreateServerManager(outputReader.Object);

            Assert.True(serverManager.AttachToExistingProcess(first.Id).Success);
            Assert.True(serverManager.AttachToExistingProcess(second.Id).Success);
            Assert.True((await serverManager.StopServerAsync()).Success);

            Assert.True(second.WaitForExit(5000));
            Assert.False(first.HasExited);
        }
        finally
        {
            KillIfRunning(first);
            KillIfRunning(second);
        }
    }

    // #40: a handle on the attached process is held for the whole attachment, so its PID
    // cannot be handed to another process while the controller still acts on it.
    [Fact]
    public async Task AttachedProcess_IsHeldOpenForTheAttachment_AndReleasedAfter()
    {
        using var first = StartIdleProcess();
        using var second = StartIdleProcess();

        try
        {
            var outputReader = new Mock<IInjectedHookOutputReader>();
            outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);
            var serverManager = CreateServerManager(outputReader.Object);
            var pinField = typeof(ServerManager).GetField("_attachedPin",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

            Assert.True(serverManager.AttachToExistingProcess(first.Id).Success);
            Assert.Equal(first.Id, ((Process)pinField.GetValue(serverManager)!).Id);

            Assert.True(serverManager.AttachToExistingProcess(second.Id).Success);
            Assert.Equal(second.Id, ((Process)pinField.GetValue(serverManager)!).Id);

            Assert.True((await serverManager.StopServerAsync()).Success);
            Assert.Null(pinField.GetValue(serverManager));
        }
        finally
        {
            KillIfRunning(first);
            KillIfRunning(second);
        }
    }

    // #40: the target is held open before anything of the current attachment is torn
    // down, so an attach to a process that has gone fails and changes nothing.
    [Fact]
    public void AttachToAnExitedProcess_FailsAndLeavesTheCurrentAttachment()
    {
        using var first = StartIdleProcess();
        using var gone = StartIdleProcess();

        try
        {
            var outputReader = new Mock<IInjectedHookOutputReader>();
            outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);
            var serverManager = CreateServerManager(outputReader.Object);
            Assert.True(serverManager.AttachToExistingProcess(first.Id).Success);
            var attached = serverManager.CurrentSession;

            gone.Kill();
            Assert.True(gone.WaitForExit(5000));

            Assert.False(serverManager.AttachToExistingProcess(gone.Id).Success);
            Assert.Equal(attached, serverManager.CurrentSession);
            Assert.False(attached!.Ended.IsCancellationRequested);
        }
        finally
        {
            KillIfRunning(first);
        }
    }

    // #40: the desktop app asks before an attach stops the attached server. If the
    // attachment moved while it asked, what was confirmed no longer holds: nothing is
    // stopped and nothing attached.
    [Fact]
    public async Task DesktopAttach_WhenTheConfirmedAttachmentMoved_StopsNothing()
    {
        using var first = StartIdleProcess();

        try
        {
            var outputReader = new Mock<IInjectedHookOutputReader>();
            outputReader.SetupGet(r => r.Mode).Returns(ServerOutputModes.InjectedHook);
            var serverManager = CreateServerManager(outputReader.Object);

            // Confirmed with nothing attached; then an attach came in.
            Assert.True(serverManager.AttachToExistingProcess(first.Id).Success);
            var attached = serverManager.CurrentSession;

            var result = await serverManager.AttachToProcessAsync(Process.GetCurrentProcess().Id, confirmed: null);

            Assert.False(result.Success);
            Assert.Contains("changed while you were confirming", result.Message);
            Assert.False(first.HasExited);
            Assert.Equal(attached, serverManager.CurrentSession);
        }
        finally
        {
            KillIfRunning(first);
        }
    }

    // The desktop app's attach holds the gate for its whole run; every way out must give it
    // back, or every later attach and inject is refused and start waits out its timeout.
    [Theory]
    [InlineData(false)] // the test process: not a Wreckfest server, an early return
    [InlineData(true)]  // no such process: GetProcessById throws, the catch returns
    public async Task DesktopAttach_ThatFails_ReleasesTheGate(bool noSuchProcess)
    {
        var serverManager = CreateTestServerManager(Mock.Of<IInjectedHookOutputReader>(), "1.308438");
        var target = noSuchProcess ? int.MaxValue : Process.GetCurrentProcess().Id;

        var failed = await serverManager.AttachToProcessAsync(target, serverManager.CurrentSession);
        Assert.False(failed.Success);

        Assert.True(serverManager.AttachToExistingProcess(Process.GetCurrentProcess().Id).Success);
    }

    private sealed class TestServerManager : ServerManager
    {
        private readonly string? _build;

        public TestServerManager(
            IConfiguration configuration,
            ILogger<ServerManager> logger,
            PlayerTracker playerTracker,
            TrackChangeTracker trackChangeTracker,
            ServerInfoTracker serverInfoTracker,
            IServerEventPublisher events,
            IServerInputWriter serverInputWriter,
            IInjectedHookOutputReader injectedHookOutputReader,
            string? build)
            : base(
                configuration,
                TestSettings.Server(),
                TestSettings.SteamCmd(),
                logger,
                playerTracker,
                trackChangeTracker,
                serverInfoTracker,
                events,
                serverInputWriter,
                injectedHookOutputReader)
        {
            _build = build;
        }

        /// <summary>How many window checks report "no window yet" before one finds it.</summary>
        public int ChecksWithoutWindow { get; set; }

        public int WindowChecks { get; private set; }

        /// <summary>What hashing the executable gives; null as when it cannot be read.</summary>
        public string? ExecutableHash { get; set; }

        protected override string? GetServerBuild(Process process) => _build;

        protected override string? GetExecutableSha256(Process process) => ExecutableHash;

        protected override bool HasServerWindow(Process process) => ++WindowChecks > ChecksWithoutWindow;

        protected override TimeSpan ServerWindowRetryDelay => TimeSpan.Zero;

        protected override TimeSpan AttachmentGateWait => TimeSpan.FromMilliseconds(50);
    }

    /// <summary>
    /// Chat commands are dispatched on ServerManager's own worker so the hook output
    /// reader is never blocked, which means delivery is asynchronous. Poll rather than
    /// sleeping a fixed amount.
    /// </summary>
    private static void WaitForChat(Func<bool> condition, int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs)
        {
            Thread.Sleep(5);
        }
    }

    private static void InvokeOnConsoleOutputReceived(ServerManager serverManager, string output)
    {
        var method = typeof(ServerManager).GetMethod(
            "OnConsoleOutputReceived",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        Assert.NotNull(method);
        method.Invoke(serverManager, [output]);
    }

    private static void InvokeStartOutputMonitoring(ServerManager serverManager)
    {
        var method = typeof(ServerManager).GetMethod(
            "StartOutputMonitoring",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        Assert.NotNull(method);
        method.Invoke(serverManager, null);
    }

    // Nothing selected and nothing attached must not qualify. Comparing the two
    // nullable ints directly would make that case read as a match, which enabled
    // the INJECT button in the application's initial state.
    [Fact]
    public void CanInjectInto_WhenNothingSelectedAndNothingAttached_ReturnsFalse()
    {
        Assert.Null(_serverManager.AttachedProcessId);

        Assert.False(_serverManager.CanInjectInto(null));
    }

    [Fact]
    public void CanInjectInto_WhenNothingAttached_ReturnsFalseForAnyProcess()
    {
        Assert.False(_serverManager.CanInjectInto(Process.GetCurrentProcess().Id));
    }

    [Fact]
    public void CanInjectInto_WhenNothingSelectedButProcessAttached_ReturnsFalse()
    {
        _serverManager.AttachToExistingProcess(Process.GetCurrentProcess().Id);

        Assert.False(_serverManager.CanInjectInto(null));
    }

    [Fact]
    public void CanInjectInto_WhenSelectionMatchesAttachedProcess_ReturnsTrue()
    {
        var pid = Process.GetCurrentProcess().Id;
        _serverManager.AttachToExistingProcess(pid);

        Assert.True(_serverManager.CanInjectInto(pid));
    }

    [Fact]
    public void CanInjectInto_WhenSelectionDiffersFromAttachedProcess_ReturnsFalse()
    {
        var pid = Process.GetCurrentProcess().Id;
        _serverManager.AttachToExistingProcess(pid);

        Assert.False(_serverManager.CanInjectInto(pid + 1));
    }

    // server_config.cfg's log= names the file the log viewer returns. It must stay in the
    // server folder, or the viewer would return any file on the PC.
    [Theory]
    [InlineData("log.txt", true)]
    [InlineData(@"logs\server.log", true)]
    [InlineData(@"..\secret.txt", false)]
    [InlineData("ABSOLUTE", false)]
    public void GetLogFileContent_OnlyFollowsALogPathInsideTheServerFolder(string log, bool followed)
    {
        var root = Path.Combine(Path.GetTempPath(), "wfc-log-tests", Guid.NewGuid().ToString("N"));
        var server = Path.Combine(root, "server");
        Directory.CreateDirectory(Path.Combine(server, "logs"));
        try
        {
            var secret = Path.Combine(root, "secret.txt");
            File.WriteAllText(secret, "the secret");
            var target = log == "ABSOLUTE" ? secret : Path.Combine(server, log);
            if (followed)
            {
                File.WriteAllText(target, "a server log line");
            }

            File.WriteAllText(
                Path.Combine(server, "server_config.cfg"),
                $"server_name=Test\nlog={(log == "ABSOLUTE" ? secret : log)}\n");
            var manager = new ServerManager(
                _mockConfiguration.Object, TestSettings.Server(workingDirectory: server), TestSettings.SteamCmd(),
                _mockLogger.Object,
                _playerTracker,
                _trackChangeTracker,
                _serverInfoTracker,
                _mockEvents.Object);

            var result = manager.GetLogFileContent();

            if (followed)
            {
                Assert.True(result.Success);
                Assert.Equal(["a server log line"], result.Lines!);
            }
            else
            {
                Assert.False(result.Success);
                Assert.Null(result.Lines);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void A_race_record_is_reported_once_parsed()
    {
        HookRaceRecord? reported = null;
        _serverManager.RaceFinished += record => reported = record;

        Assert.True(_serverManager.TryProcessHookRaceRecord(
            WreckfestController.Tests.Services.Hook.HookRaceRecordTests.LiveRecord,
            _serverManager.CurrentAttachmentGeneration));

        Assert.NotNull(reported);
        Assert.Equal("speedway2_inner_oval", reported!.TrackId);
    }

    // A record read from the previous server, delivered after the attachment moved,
    // must not be reported as a race on the server attached now.
    [Fact]
    public void A_race_record_from_a_previous_attachment_is_consumed_but_not_reported()
    {
        var reported = false;
        _serverManager.RaceFinished += _ => reported = true;

        Assert.True(_serverManager.TryProcessHookRaceRecord(
            WreckfestController.Tests.Services.Hook.HookRaceRecordTests.LiveRecord,
            _serverManager.CurrentAttachmentGeneration - 1));

        Assert.False(reported);
    }

    [Fact]
    public void A_malformed_race_record_is_consumed_but_not_reported()
    {
        var reported = false;
        _serverManager.RaceFinished += _ => reported = true;

        Assert.True(_serverManager.TryProcessHookRaceRecord(
            HookRaceRecord.Marker + "\u001Fgarbage\u0013",
            _serverManager.CurrentAttachmentGeneration));

        Assert.False(reported);
    }
}
