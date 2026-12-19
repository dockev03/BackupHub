using BackupHub.Agent.Connection;

namespace BackupHub.Agent.Tests;

/// <summary>
/// The address the tray opens with "Open the console": the <c>consoleUrl</c> of <c>agent.json</c>, else the public
/// address of the last <c>Welcome</c>, never the agents channel.
/// </summary>
public sealed class ConsoleAddressTests
{
    [Fact]
    public void WithoutConfigurationNorWelcome_ThereIsNoAddress()
    {
        new ConsoleAddress(null).Current.Should().BeNull("the tray greys the entry out instead of opening the agents port");
    }

    [Fact]
    public void TheAddressOfTheServer_IsUsed()
    {
        var address = new ConsoleAddress(null);

        address.Received(new Uri("https://backup.example:8443/"));

        address.Current.Should().Be("https://backup.example:8443/");
    }

    [Fact]
    public void TheLocalConfiguration_WinsOverTheServer()
    {
        var address = new ConsoleAddress(new Uri("https://192.168.1.10:8443"));

        address.Received(new Uri("https://backup.example:8443/"));

        address.Current.Should().Be("https://192.168.1.10:8443/");
    }

    [Fact]
    public void AWelcomeWithoutAddress_ForgetsThePreviousOne()
    {
        var address = new ConsoleAddress(null);
        address.Received(new Uri("https://backup.example:8443/"));

        address.Received(null);

        address.Current.Should().BeNull("the server no longer has a public address");
    }
}
