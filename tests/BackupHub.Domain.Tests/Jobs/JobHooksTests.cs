using BackupHub.Domain.Jobs;

namespace BackupHub.Domain.Tests.Jobs;

/// <summary>Phase 05, sub-step 05b: a job names local hooks, never a command (SECURITY.md S4).</summary>
public sealed class JobHooksTests
{
    [Fact]
    public void NoInput_MeansNoHook()
    {
        JobHooks.TryCreate(null, out var hooks, out var errors).Should().BeTrue();

        hooks.Should().Be(JobHooks.None);
        errors.Should().BeEmpty();
    }

    [Fact]
    public void EmptyNames_MeanNone_AndTheOptionIsKept()
    {
        JobHooks.TryCreate(new JobHooksInput(" ", null, true), out var hooks, out _).Should().BeTrue();

        hooks.PreHook.Should().BeNull();
        hooks.PostHook.Should().BeNull();
        hooks.ContinueOnPreHookFailure.Should().BeTrue();
    }

    [Theory]
    [InlineData("/usr/bin/rm")]
    [InlineData("../stop")]
    [InlineData("stop stack")]
    [InlineData("-rf")]
    [InlineData("stop-stack\n")]
    public void ANameThatIsNotAHookName_IsInvalid(string name)
    {
        JobHooks.TryCreate(new JobHooksInput(name, name, null), out _, out var errors).Should().BeFalse();

        errors.Keys.Should().BeEquivalentTo("hooks.preHook", "hooks.postHook");
    }

    [Fact]
    public void ANameOf65Characters_IsInvalid()
    {
        JobHooks.TryCreate(new JobHooksInput(new string('a', 65), null, null), out _, out _).Should().BeFalse();
        JobHooks.TryCreate(new JobHooksInput(new string('a', 64), null, null), out _, out _).Should().BeTrue();
    }

    [Fact]
    public void Undeclared_ListsTheNamesTheAgentDoesNotDeclare_ComparedExactly()
    {
        JobHooks.TryCreate(new JobHooksInput("Stop-Stack", "restart", null), out var hooks, out _).Should().BeTrue();

        hooks.Undeclared(["stop-stack", "restart"]).Should().Equal("Stop-Stack");
        hooks.Undeclared(["Stop-Stack", "restart"]).Should().BeEmpty();
    }
}
