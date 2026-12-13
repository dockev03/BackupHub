using BackupHub.Domain.Notifications;

namespace BackupHub.Domain.Tests.Notifications;

public sealed class NotificationRuleTests
{
    private static readonly Guid ChannelId = Guid.Parse("00000000-0000-0000-0000-0000000000c1");
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);

    private static NotificationRuleInput Input(
        string? notificationEvent = "runFailed",
        RuleFilterInput? filter = null,
        string[]? recipients = null,
        int? threshold = null,
        int? cooldown = null,
        int? group = null,
        bool? recovery = null) =>
        new("Rule", notificationEvent, ChannelId, null, filter, recipients, threshold, cooldown, group, recovery);

    private static NotificationRule Rule(RuleFilterInput filter)
    {
        NotificationRule.TryValidate(Input(filter: filter), ChannelType.Webhook, out var valid, out _).Should().BeTrue();
        return NotificationRule.Create(Guid.NewGuid(), valid, null, Now);
    }

    [Fact]
    public void WithoutSettings_TheDefaultsApply()
    {
        NotificationRule.TryValidate(Input(), ChannelType.Webhook, out var rule, out var errors).Should().BeTrue();

        errors.Should().BeEmpty();
        rule.Enabled.Should().BeTrue();
        rule.CooldownMinutes.Should().Be(NotificationRule.DefaultCooldownMinutes);
        rule.GroupSeconds.Should().Be(0);
        rule.NotifyRecovery.Should().BeTrue();
        rule.Filter.IsEmpty.Should().BeTrue();
    }

    [Theory]
    [InlineData("recovered")]
    [InlineData("agentOnline")]
    [InlineData("test")]
    [InlineData("nope")]
    [InlineData(null)]
    public void OnlyTheSubscribableEvents_AreAccepted(string? notificationEvent)
    {
        NotificationRule.TryValidate(Input(notificationEvent), ChannelType.Webhook, out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey("event");
    }

    [Theory]
    [InlineData("agentOffline", 4, false)]
    [InlineData("agentOffline", 5, true)]
    [InlineData("agentOffline", 10081, false)]
    [InlineData("certificateExpiring", 0, false)]
    [InlineData("certificateExpiring", 60, true)]
    [InlineData("quotaNearlyFull", 49, false)]
    [InlineData("quotaNearlyFull", 99, true)]
    public void TheThreshold_IsBoundedPerEvent(string notificationEvent, int threshold, bool valid)
    {
        NotificationRule.TryValidate(Input(notificationEvent, threshold: threshold), ChannelType.Webhook, out _, out var errors).Should().Be(valid);

        if (!valid)
        {
            errors.Should().ContainKey("threshold");
        }
    }

    [Fact]
    public void AThreshold_IsDropped_OnAnEventWithout()
    {
        NotificationRule.TryValidate(Input(threshold: 12), ChannelType.Webhook, out var rule, out _).Should().BeTrue();

        rule.Threshold.Should().BeNull();
    }

    [Theory]
    [InlineData(-1, 0, "cooldownMinutes")]
    [InlineData(1441, 0, "cooldownMinutes")]
    [InlineData(0, -1, "groupSeconds")]
    [InlineData(0, 3601, "groupSeconds")]
    public void TheAntiBurstSettings_AreBounded(int cooldown, int group, string field)
    {
        NotificationRule.TryValidate(Input(cooldown: cooldown, group: group), ChannelType.Webhook, out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey(field);
    }

    [Fact]
    public void TheRecovery_OnlyExistsForFailuresLateJobsAndOfflineAgents()
    {
        NotificationRule.TryValidate(Input("runSucceeded"), ChannelType.Webhook, out var success, out _).Should().BeTrue();
        success.NotifyRecovery.Should().BeFalse();

        NotificationRule.TryValidate(Input("agentOffline", threshold: 15), ChannelType.Webhook, out var offline, out _).Should().BeTrue();
        offline.NotifyRecovery.Should().BeTrue();
    }

    [Fact]
    public void Recipients_AreOnlyForAnEmailChannel()
    {
        NotificationRule.TryValidate(Input(recipients: ["ops@example.org"]), ChannelType.Email, out var rule, out _).Should().BeTrue();
        rule.Recipients.Should().Equal("ops@example.org");

        NotificationRule.TryValidate(Input(recipients: ["ops@example.org"]), ChannelType.Slack, out _, out var errors).Should().BeFalse();
        errors.Should().ContainKey("recipients");
    }

    [Fact]
    public void AMonitorChannel_WatchesExactlyOneJob_OnRunsOnly_WithoutAntiBurst()
    {
        var job = Guid.NewGuid();

        NotificationRule.TryValidate(Input("jobLate", new RuleFilterInput(null, null, [job])), ChannelType.UptimeKuma, out _, out var errors).Should().BeFalse();
        errors.Should().ContainKey("event");

        NotificationRule.TryValidate(Input(), ChannelType.Healthchecks, out _, out errors).Should().BeFalse();
        errors.Should().ContainKey("filter");

        NotificationRule.TryValidate(Input(filter: new RuleFilterInput(null, null, [job]), cooldown: 60, group: 120, recovery: true), ChannelType.Healthchecks, out var rule, out _)
            .Should().BeTrue();
        rule.CooldownMinutes.Should().Be(0);
        rule.GroupSeconds.Should().Be(0);
        rule.NotifyRecovery.Should().BeFalse();
    }

    [Fact]
    public void AnEmptyFilter_MatchesEverything()
    {
        Rule(new RuleFilterInput(null, null, null)).Matches(null, null, []).Should().BeTrue();
    }

    [Fact]
    public void AJobFilter_MatchesThatJobOnly()
    {
        var job = Guid.NewGuid();
        var rule = Rule(new RuleFilterInput(null, null, [job]));

        rule.Matches(Guid.NewGuid(), job, []).Should().BeTrue();
        rule.Matches(Guid.NewGuid(), Guid.NewGuid(), []).Should().BeFalse();
        rule.Matches(Guid.NewGuid(), null, []).Should().BeFalse();
    }

    [Fact]
    public void AnAgentAndGroupFilter_MatchesTheAgentsOfTheGroup()
    {
        var group = Guid.NewGuid();
        var rule = Rule(new RuleFilterInput(null, [group], null));

        rule.Matches(Guid.NewGuid(), null, [group]).Should().BeTrue();
        rule.Matches(Guid.NewGuid(), null, [Guid.NewGuid()]).Should().BeFalse();
        rule.Matches(null, null, [group]).Should().BeFalse();

        var agent = Guid.NewGuid();
        var byAgent = Rule(new RuleFilterInput([agent], null, null));
        byAgent.Matches(agent, Guid.NewGuid(), []).Should().BeTrue();
        byAgent.Matches(Guid.NewGuid(), null, []).Should().BeFalse();
    }
}
