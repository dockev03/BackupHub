using BackupHub.Tray.Presentation;

namespace BackupHub.Tray.Tests;

public sealed class ShellTargetsTests
{
    [Theory]
    [InlineData("https://backup.example:9443", true)]
    [InlineData("http://192.168.1.10:8080", true)]
    [InlineData("file:///c:/windows/system32/calc.exe", false)]
    [InlineData("ms-settings:privacy", false)]
    [InlineData("https://user:secret@backup.example", false)]
    [InlineData("backup.example", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyWebAddressesWithoutCredentialsAreOpened(string? value, bool accepted) =>
        (ShellTargets.TryParseConsoleUrl(value) is not null).Should().Be(accepted);

    [Fact]
    public void OnlyAnExistingAbsoluteFolderIsOpened()
    {
        var folder = Path.GetTempPath();

        ShellTargets.TryParseLogFolder(folder).Should().Be(folder);
        ShellTargets.TryParseLogFolder("relative/path").Should().BeNull();
        ShellTargets.TryParseLogFolder(Path.Combine(folder, Guid.NewGuid().ToString("N"))).Should().BeNull();
        ShellTargets.TryParseLogFolder(null).Should().BeNull();
    }
}
