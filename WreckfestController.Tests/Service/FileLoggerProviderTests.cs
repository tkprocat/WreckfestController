using Microsoft.Extensions.Logging;
using WreckfestController.Service.Logging;

namespace WreckfestController.Tests.Service;

public sealed class FileLoggerProviderTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "wfc-log-tests", Guid.NewGuid().ToString("N"));
    private readonly Clock _time = new(new DateTimeOffset(2026, 12, 15, 16, 20, 1, TimeSpan.Zero));

    /// <summary>A clock in UTC that moves only when told to.</summary>
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void ALine_IsInTheDaysFileWhenTheCallReturns()
    {
        using var provider = new FileLoggerProvider(_directory, _time);

        provider.CreateLogger("WreckfestController.Test").LogWarning("Server process exited. Exit code: {Code}", 3);

        var file = Path.Combine(_directory, "controller-20261215.log");
        Assert.Equal(file, provider.CurrentFile);
        Assert.Equal(
            "2026-12-15 16:20:01.000 +00:00 [WRN] WreckfestController.Test: Server process exited. Exit code: 3",
            ReadShared(file).TrimEnd());
    }

    [Fact]
    public void AnException_FollowsItsLine()
    {
        using var provider = new FileLoggerProvider(_directory, _time);

        provider.CreateLogger("Cat").LogError(new InvalidOperationException("boom"), "Failed");

        var text = ReadShared(provider.CurrentFile);
        Assert.Contains("[ERR] Cat: Failed", text);
        Assert.Contains("System.InvalidOperationException: boom", text);
    }

    [Fact]
    public void ANewDay_StartsANewFile()
    {
        using var provider = new FileLoggerProvider(_directory, _time);
        var logger = provider.CreateLogger("Cat");

        logger.LogInformation("first");
        _time.Advance(TimeSpan.FromDays(1));
        logger.LogInformation("second");

        Assert.Contains("first", ReadShared(Path.Combine(_directory, "controller-20261215.log")));
        Assert.Contains("second", ReadShared(Path.Combine(_directory, "controller-20261216.log")));
        Assert.DoesNotContain("second", ReadShared(Path.Combine(_directory, "controller-20261215.log")));
    }

    [Fact]
    public void OnlyTheNewestFortnight_IsKept()
    {
        Directory.CreateDirectory(_directory);
        for (var day = 1; day <= 20; day++)
        {
            File.WriteAllText(Path.Combine(_directory, $"controller-202611{day:00}.log"), "old");
        }

        var unrelated = Path.Combine(_directory, "controller-notes.log");
        File.WriteAllText(unrelated, "kept: not a day's log");

        using var provider = new FileLoggerProvider(_directory, _time);
        provider.CreateLogger("Cat").LogInformation("today");

        var logs = Directory.GetFiles(_directory, "controller-2026*.log").Select(Path.GetFileName).Order().ToList();
        Assert.Equal(FileLoggerProvider.DaysKept, logs.Count);
        Assert.Equal("controller-20261215.log", logs[^1]);
        // Today and the 13 newest of 1-20 November.
        Assert.Equal("controller-20261108.log", logs[0]);
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public void AfterDispose_NothingIsWrittenAndNothingThrows()
    {
        var provider = new FileLoggerProvider(_directory, _time);
        var logger = provider.CreateLogger("Cat");
        provider.Dispose();

        logger.LogInformation("too late");

        Assert.False(File.Exists(provider.CurrentFile));
    }

    // The provider keeps the file open for writing; a reader must share it, as a log viewer does.
    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
