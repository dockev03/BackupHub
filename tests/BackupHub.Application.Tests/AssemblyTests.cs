namespace BackupHub.Application.Tests;

public sealed class AssemblyTests
{
    // Placeholder until the first domain rules land (phase 01). Keeps the test pipeline wired.
    [Fact]
    public void ProjectReference_IsResolvable()
    {
        var assembly = System.Reflection.Assembly.Load("BackupHub.Application");

        assembly.GetName().Name.Should().Be("BackupHub.Application");
    }
}
