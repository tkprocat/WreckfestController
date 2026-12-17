using WreckfestController.Service.Instances;

namespace WreckfestController.Tests.Service;

public class InstanceLocationTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "wfc-root");

    private static InstanceLocation Resolve(string[] args, string? serviceName = null, string? storedRoot = null) =>
        InstanceLocation.Resolve(args, () => serviceName, _ => storedRoot);

    [Fact]
    public void AsAService_TheIdIsTheServiceNameAfterThePrefix()
    {
        var location = Resolve([], serviceName: "WreckfestController$midgaard");

        Assert.Equal("midgaard", location.Id);
        Assert.Equal("WreckfestController$midgaard", location.ServiceName);
        Assert.Equal(InstanceLocation.DefaultRoot, location.Root);
    }

    [Fact]
    public void TheServiceArgument_NamesTheService()
    {
        var location = Resolve(["--service", "WreckfestController$smoke"], storedRoot: Root);

        Assert.Equal("smoke", location.Id);
        Assert.Equal(Root, location.Root);
    }

    [Fact]
    public void AServiceArgumentWithTheWrongPrefix_IsRefused()
    {
        var ex = Assert.Throws<InstanceResolutionException>(() => Resolve(["--service=Foo"]));
        Assert.Contains("'Foo'", ex.Message);
    }

    [Fact]
    public void EveryPath_FollowsFromTheIdAndTheRoot()
    {
        var location = Resolve(["--instance", "asgaard", "--root", Root]);

        Assert.Equal(Path.Combine(Root, "instances", "asgaard"), location.InstanceDirectory);
        Assert.Equal(Path.Combine(Root, "instances", "asgaard", "controller.db"), location.DatabasePath);
        Assert.Equal(Path.Combine(Root, "instances", "asgaard", "user-settings.json"), location.UserSettingsPath);
        Assert.Equal(Path.Combine(Root, "instances", "asgaard", "logs"), location.LogDirectory);
        Assert.Equal(Path.Combine(Root, "instances", "asgaard", "crashes"), location.CrashDirectory);
        Assert.Equal(Path.Combine(Root, "servers", "asgaard"), location.ServerDirectory);
    }

    [Fact]
    public void TheRootTheAdminAppStored_IsUsed()
    {
        var location = Resolve([], serviceName: "WreckfestController$midgaard", storedRoot: Root);

        Assert.Equal(Root, location.Root);
    }

    [Fact]
    public void ABlankStoredRoot_FallsBackToTheDefault()
    {
        var location = Resolve([], serviceName: "WreckfestController$midgaard", storedRoot: "  ");

        Assert.Equal(InstanceLocation.DefaultRoot, location.Root);
    }

    [Fact]
    public void TheArguments_WinOverTheServiceName()
    {
        var location = Resolve(["--instance=asgaard", "--root=" + Root], serviceName: "WreckfestController$midgaard", storedRoot: @"D:\Elsewhere");

        Assert.Equal("asgaard", location.Id);
        Assert.Equal(Root, location.Root);
    }

    [Fact]
    public void TheRoot_HasItsEnvironmentVariablesExpanded()
    {
        var location = Resolve(["--instance", "midgaard", "--root", @"%TEMP%\wfc-root"]);

        Assert.Equal(Path.GetFullPath(Environment.ExpandEnvironmentVariables(@"%TEMP%\wfc-root")), location.Root);
    }

    [Fact]
    public void NotAServiceAndNoInstanceArgument_SaysHowToRunIt()
    {
        var ex = Assert.Throws<InstanceResolutionException>(() => Resolve([]));

        Assert.Contains("--instance", ex.Message);
    }

    [Theory]
    [InlineData("SomethingElse")]
    [InlineData("WreckfestController")]
    [InlineData("WreckfestController$")]
    [InlineData("WreckfestController$bad id")]
    [InlineData("WreckfestController$api")]
    public void AServiceNameThatIsNotAnInstances_IsRefused(string serviceName)
    {
        var ex = Assert.Throws<InstanceResolutionException>(() => Resolve([], serviceName: serviceName));

        Assert.Contains(serviceName, ex.Message);
    }

    [Theory]
    [InlineData("midgaard", true)]
    [InlineData("tvtp-2_x", true)]
    [InlineData("A1", true)]
    [InlineData("", false)]
    [InlineData("has space", false)]
    [InlineData("dot.ted", false)]
    [InlineData(@"..\escape", false)]
    [InlineData("api", false)]
    [InlineData("ASSETS", false)]
    [InlineData("a234567890123456789012345678901234567890", true)]
    [InlineData("a2345678901234567890123456789012345678901", false)]
    public void Ids_FollowThePortalsRule(string id, bool valid)
    {
        Assert.Equal(valid, InstanceLocation.IsValidId(id));
    }

    [Fact]
    public void AnInvalidInstanceArgument_IsRefused()
    {
        Assert.Throws<InstanceResolutionException>(() => Resolve(["--instance", @"..\..\Windows"]));
    }

    [Fact]
    public void AnArgumentWithoutAValue_IsRefused()
    {
        Assert.Throws<InstanceResolutionException>(() => Resolve(["--instance"]));
    }

    [Fact]
    public void ThePrefix_IsMatchedWithoutRegardToCase()
    {
        Assert.Equal("midgaard", InstanceLocation.IdFromServiceName("wreckfestcontroller$midgaard"));
    }
}
