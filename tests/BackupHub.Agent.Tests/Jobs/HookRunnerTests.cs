using BackupHub.Agent.Jobs;

namespace BackupHub.Agent.Tests.Jobs;

/// <summary>Phase 05, sub-step 05b: what a failed hook sends to the server, bounded and cleaned.</summary>
public sealed class HookRunnerTests
{
    [Fact]
    public void Compose_KeepsTheEndOfTheOutput_WithinWhatTheServerStores()
    {
        var output = new string('a', 5000) + "\u0000\u0007the end";

        var message = HookRunner.Compose("Pre-hook 'x' failed with exit code 1.", output);

        message.Length.Should().Be(HookRunner.MaxMessageLength);
        message.Should().StartWith("Pre-hook 'x' failed with exit code 1. Output: …").And.EndWith("  the end");
        message.Should().NotContain("\u0000").And.NotContain("\u0007");
    }

    [Fact]
    public void Compose_WithoutOutput_IsTheHeadAlone()
    {
        HookRunner.Compose("Post-hook 'x' failed with exit code 2.", " \n ").Should().Be("Post-hook 'x' failed with exit code 2.");
    }

    [Fact]
    public void TheEnvironment_HasTheRunsIdentifiers_AndTheStatusOnlyForAPostHook()
    {
        var jobId = Guid.NewGuid();
        var runId = Guid.NewGuid();

        var pre = HookRunner.BuildEnvironment(jobId, runId, runStatus: null);
        var post = HookRunner.BuildEnvironment(jobId, runId, HookRunner.RunStatus.Failed);

        pre[HookRunner.JobIdVariable].Should().Be(jobId.ToString("D"));
        pre[HookRunner.RunIdVariable].Should().Be(runId.ToString("D"));
        pre.Should().NotContainKey(HookRunner.RunStatusVariable);
        post[HookRunner.RunStatusVariable].Should().Be("failed");
        pre.Should().ContainKey("PATH");
    }
}
