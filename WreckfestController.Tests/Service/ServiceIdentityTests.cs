using System.Management;
using WreckfestController.Service;
using WreckfestController.Service.Instances;

namespace WreckfestController.Tests.Service;

public sealed class ServiceIdentityTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "wfc-start-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    // A service that always runs, found the slow way (WMI), must be found the fast way too.
    [Fact]
    public void ARunningService_IsFoundByItsProcessId()
    {
        using var searcher = new ManagementObjectSearcher("SELECT Name, ProcessId FROM Win32_Service WHERE Name = 'EventLog'");
        var eventLog = searcher.Get().Cast<ManagementBaseObject>().Single();
        var pid = Convert.ToInt32(eventLog["ProcessId"]);
        Assert.NotEqual(0, pid);

        // svchost may host several services; every one of them is in that process.
        using var sameProcess = new ManagementObjectSearcher($"SELECT Name FROM Win32_Service WHERE ProcessId = {pid}");
        var names = sameProcess.Get().Cast<ManagementBaseObject>().Select(s => (string)s["Name"]).ToList();

        Assert.Contains(ServiceIdentity.ServiceNameForProcess(pid), names);
    }

    [Fact]
    public void ThisTestProcess_IsNoService()
    {
        Assert.Null(ServiceIdentity.ServiceNameForProcess(Environment.ProcessId));
    }

    [Fact]
    public void TheStartTrace_AppendsLinesWithTheProcessId()
    {
        var previous = (StartupTrace.FilePath, StartupTrace.Enabled);
        try
        {
            StartupTrace.FilePath = Path.Combine(_directory, "service-start.log");
            StartupTrace.Enabled = true;
            StartupTrace.Write("one");
            StartupTrace.Fail(new InstanceResolutionException("The service is named 'Foo'."));
            StartupTrace.Enabled = false;
            StartupTrace.Write("not written");

            var lines = File.ReadAllLines(StartupTrace.FilePath);
            Assert.Equal(2, lines.Length);
            Assert.EndsWith($"pid {Environment.ProcessId}: one", lines[0]);
            Assert.EndsWith("FAILED: The service is named 'Foo'.", lines[1]);
        }
        finally
        {
            (StartupTrace.FilePath, StartupTrace.Enabled) = previous;
        }
    }
}