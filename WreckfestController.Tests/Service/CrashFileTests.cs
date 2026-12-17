using WreckfestController.Service;

namespace WreckfestController.Tests.Service;

public sealed class CrashFileTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "wfc-crash-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void ACrash_LeavesAFileWithTheException()
    {
        var path = CrashFile.Write(_directory, new InvalidOperationException("the hook pipe broke"));

        Assert.NotNull(path);
        var text = File.ReadAllText(path);
        Assert.Contains("System.InvalidOperationException: the hook pipe broke", text);
        Assert.Contains($"pid{Environment.ProcessId}", Path.GetFileName(path));
    }

    [Fact]
    public void OnlyTheNewestTwenty_AreKept()
    {
        Directory.CreateDirectory(_directory);
        for (var i = 0; i < 25; i++)
        {
            File.WriteAllText(Path.Combine(_directory, $"crash-20260101_0000{i:00}-pid1.txt"), "old");
        }

        CrashFile.Write(_directory, new Exception("new"));

        var files = Directory.GetFiles(_directory, "crash-*.txt");
        Assert.Equal(CrashFile.Kept, files.Length);
        Assert.DoesNotContain(files, f => Path.GetFileName(f) == "crash-20260101_000000-pid1.txt");
    }
}
