using BackupHub.Application.Configuration;
using BackupHub.Application.Jobs;
using BackupHub.Domain.Alerts;
using BackupHub.Domain.Databases;
using BackupHub.Domain.Jobs;
using BackupHub.Domain.Notifications;

namespace BackupHub.Application.Tests.Configuration;

/// <summary>Phase 10, sub-step 10a-2: how an import matches the file to the target and what it reports (F45).</summary>
public sealed class ImportPlannerTests
{
    private static readonly Guid AgentA = Guid.Parse("01930000-0000-7000-8000-00000000000a");
    private static readonly Guid AgentB = Guid.Parse("01930000-0000-7000-8000-00000000000b");
    private static readonly Guid OtherAgent = Guid.Parse("01930000-0000-7000-8000-0000000000c0");
    private static readonly Guid DriveId = Guid.Parse("01930000-0000-7000-8000-0000000000d1");
    private static readonly Guid RepoId = Guid.Parse("01930000-0000-7000-8000-0000000000e1");
    private static readonly Guid JobId = Guid.Parse("01930000-0000-7000-8000-0000000000f1");
    private static readonly Guid InstanceId = Guid.Parse("01930000-0000-7000-8000-0000000000a1");
    private static readonly Guid ChannelId = Guid.Parse("01930000-0000-7000-8000-0000000000c1");
    private static readonly Guid RuleId = Guid.Parse("01930000-0000-7000-8000-0000000000c2");
    private static readonly Guid GroupId = Guid.Parse("01930000-0000-7000-8000-0000000000b1");

    private static readonly DestinationSecretsExport DriveSecrets = new("client", "secret", "drive.file", "{\"access_token\":\"x\"}");

    private static JobInput JobSettings(string name = "Documents", Guid? instance = null) => new(
        name,
        true,
        instance is { } id ? [new JobSourceInput("database", null, id)] : [new JobSourceInput("path", "/srv/docs")],
        ["*.tmp"],
        null,
        new JobScheduleInput("0 3 * * *", "Europe/Paris", true),
        new RetentionInput(0, 7, 4, 0, 0, "weekly"),
        new JobHooksInput(null, null, false),
        new JobAlertsInput(true, false, true, ["ops@example.org"], null));

    /// <summary>One agent, a destination with its repository and a job on it, as an export with secrets gives them.</summary>
    private static ConfigurationPayload Source(Guid? agent = null) => new()
    {
        ExportedAt = DateTimeOffset.UnixEpoch,
        IncludesSecrets = true,
        Agents = [new AgentReference(agent ?? AgentA, "srv-01", "srv-01.lan")],
        Labels = [new LabelExport(GroupId, "group", "Serveurs", "blue", [agent ?? AgentA])],
        Destinations = [new DestinationExport(DriveId, "Drive", "BackupHub", DriveSecrets)],
        Repositories = [new RepositoryExport(RepoId, agent ?? AgentA, DriveId, $"BackupHub/{agent ?? AgentA}", "restic-password", null, new IntegrityExport(true, 7, 5, false))],
        Jobs = [new JobExport(JobId, agent ?? AgentA, DriveId, JobSettings(), new RestoreTestExport(true, 7, 10))],
    };

    private static readonly ConfigurationPayload Empty = new() { IncludesSecrets = true };

    private static TargetAgent Target(Guid id, string name = "srv-01", string host = "srv-01.lan", bool active = true) => new(id, name, host, active);

    private static ImportPlan Plan(ConfigurationPayload source, ConfigurationPayload target, ImportMode mode = ImportMode.Merge, IReadOnlyDictionary<Guid, Guid>? map = null, params TargetAgent[] agents) =>
        ImportPlanner.Plan(source, target, agents, mode, map);

    private static ImportItem Item(ImportPlan plan, string kind) => plan.Items.Single(i => i.Kind == kind);

    [Fact]
    public void OnAnEmptyTarget_WithTheSameAgent_EverythingIsAdded()
    {
        var plan = Plan(Source(), Empty, agents: Target(AgentA));

        plan.Agents.Should().ContainSingle().Which.Match.Should().Be(AgentMatch.SameId);
        plan.Items.Select(i => (i.Kind, i.Action)).Should().BeEquivalentTo(new[]
        {
            (ImportKinds.Label, ImportAction.Add),
            (ImportKinds.Destination, ImportAction.Add),
            (ImportKinds.Repository, ImportAction.Add),
            (ImportKinds.Job, ImportAction.Add),
        });
    }

    [Fact]
    public void ImportingAnExportOfTheTargetItself_ChangesNothing()
    {
        var plan = Plan(Source(), Source(), agents: Target(AgentA));

        plan.Items.Should().OnlyContain(i => i.Action == ImportAction.Unchanged);
        plan.Ids[JobId].Should().Be(JobId);
    }

    [Fact]
    public void AnAgentWithAnotherIdentifier_IsUnresolved_AndItsEntriesAreSkipped_WithCandidates()
    {
        var plan = Plan(Source(), Empty, agents: [Target(AgentB), Target(OtherAgent, "autre", "autre.lan")]);

        var agent = plan.Agents.Single();
        agent.Match.Should().Be(AgentMatch.Unresolved);
        agent.Candidates.Should().Equal(AgentB);
        Item(plan, ImportKinds.Repository).Should().Match<ImportItem>(i => i.Action == ImportAction.Skip && i.Reason == ImportReasons.AgentUnresolved);
        Item(plan, ImportKinds.Job).Should().Match<ImportItem>(i => i.Action == ImportAction.Skip && i.Reason == ImportReasons.AgentUnresolved);
        Item(plan, ImportKinds.Destination).Action.Should().Be(ImportAction.Add, "a destination belongs to no agent");
        plan.Items.Should().NotContain(i => i.Action == ImportAction.Conflict);
    }

    [Fact]
    public void TheAgentMap_ResolvesAnAgent_AndRewritesTheReferences()
    {
        // The agent was enrolled again under another identifier: its repository keeps the path of the backups made.
        var target = Source(AgentB) with { Jobs = [], Labels = [], Repositories = [Source().Repositories[0] with { AgentId = AgentB }] };

        var plan = Plan(Source(), target, map: new Dictionary<Guid, Guid> { [AgentA] = AgentB }, agents: Target(AgentB));

        plan.Agents.Single().Should().Match<AgentResolution>(a => a.Match == AgentMatch.Mapped && a.TargetId == AgentB);
        plan.Ids[AgentA].Should().Be(AgentB);
        Item(plan, ImportKinds.Repository).Action.Should().Be(ImportAction.Unchanged, "the repository of the pair is the same");
        Item(plan, ImportKinds.Job).Action.Should().Be(ImportAction.Add);
    }

    [Fact]
    public void AMapToAnUnknownOrRevokedAgent_IsAConflict()
    {
        var plan = Plan(Source(), Empty, map: new Dictionary<Guid, Guid> { [AgentA] = AgentB }, agents: Target(AgentB, active: false));

        plan.Items.Should().Contain(i => i.Kind == ImportKinds.Agent && i.Action == ImportAction.Conflict && i.Reason == ImportReasons.AgentMapInvalid);
    }

    [Fact]
    public void TwoAgentsOfTheFileOnTheSameTargetAgent_IsAConflict()
    {
        var source = Source() with { Agents = [new AgentReference(AgentA, "a", "a"), new AgentReference(AgentB, "b", "b")] };

        var plan = Plan(source, Empty, map: new Dictionary<Guid, Guid> { [AgentB] = AgentA }, agents: Target(AgentA));

        plan.Items.Where(i => i.Reason == ImportReasons.AgentMappedTwice).Should().HaveCount(2);
    }

    [Fact]
    public void EntriesAreMatchedByName_WhenTheirIdentifierDiffers_AndChangedFieldsAreNamed()
    {
        var target = Source() with
        {
            Destinations = [new DestinationExport(Guid.NewGuid(), "DRIVE", "Sauvegardes", DriveSecrets with { ClientSecret = "other" })],
            Labels = [new LabelExport(Guid.NewGuid(), "group", "serveurs", "red", [])],
            Repositories = [],
            Jobs = [],
        };

        var plan = Plan(Source(), target, agents: Target(AgentA));

        Item(plan, ImportKinds.Destination).Should().Match<ImportItem>(i => i.Action == ImportAction.Update && i.TargetId == target.Destinations[0].Id);
        Item(plan, ImportKinds.Destination).Fields.Should().Equal("name", "rootFolder", ImportKinds.SecretField);
        Item(plan, ImportKinds.Label).Fields.Should().Equal("name", "color", "agents");
    }

    [Fact]
    public void ASecret_IsReportedByItsFieldName_NeverByItsValue()
    {
        var target = Source() with { Destinations = [new DestinationExport(DriveId, "Drive", "BackupHub", DriveSecrets with { TokenJson = "{}" })] };

        var plan = Plan(Source(), target, agents: Target(AgentA));

        var item = Item(plan, ImportKinds.Destination);
        item.Fields.Should().Equal(ImportKinds.SecretField);
        item.ToString().Should().NotContain("secret\"").And.NotContain("access_token");
    }

    [Fact]
    public void WithoutSecrets_ANewDestination_IsSkipped_WithWhatUsesIt()
    {
        var source = Source() with
        {
            IncludesSecrets = false,
            Destinations = [new DestinationExport(DriveId, "Drive", "BackupHub", null)],
            Repositories = [Source().Repositories[0] with { Password = null }],
        };

        var plan = Plan(source, Empty with { IncludesSecrets = false }, agents: Target(AgentA));

        Item(plan, ImportKinds.Destination).Should().Match<ImportItem>(i => i.Action == ImportAction.Skip && i.Reason == ImportReasons.SecretMissing);
        Item(plan, ImportKinds.Repository).Should().Match<ImportItem>(i => i.Action == ImportAction.Skip && i.Reason == ImportReasons.DestinationMissing);
        Item(plan, ImportKinds.Job).Should().Match<ImportItem>(i => i.Action == ImportAction.Skip && i.Reason == ImportReasons.DestinationMissing);
    }

    [Fact]
    public void WithoutSecrets_ARepositoryMissingOnTheTarget_IsSkipped_AndSoAreItsJobs()
    {
        var source = Source() with
        {
            IncludesSecrets = false,
            Destinations = [new DestinationExport(DriveId, "Drive", "BackupHub", null)],
            Repositories = [Source().Repositories[0] with { Password = null }],
        };
        var target = Empty with { IncludesSecrets = false, Destinations = [new DestinationExport(DriveId, "Drive", "BackupHub", null)] };

        var plan = Plan(source, target, agents: Target(AgentA));

        Item(plan, ImportKinds.Destination).Action.Should().Be(ImportAction.Unchanged, "the target keeps its own client and token");
        Item(plan, ImportKinds.Repository).Should().Match<ImportItem>(i => i.Action == ImportAction.Skip && i.Reason == ImportReasons.RepositoryMissing);
        Item(plan, ImportKinds.Job).Should().Match<ImportItem>(i => i.Action == ImportAction.Skip && i.Reason == ImportReasons.RepositoryMissing);
    }

    [Fact]
    public void ARepositoryWithAnotherPasswordOrPath_IsAConflict_NeverReplaced()
    {
        var otherPassword = Source() with { Repositories = [Source().Repositories[0] with { Id = Guid.NewGuid(), Password = "another" }] };
        var otherPath = Source() with { Repositories = [Source().Repositories[0] with { Path = "Ailleurs/x" }] };

        Item(Plan(Source(), otherPassword, agents: Target(AgentA)), ImportKinds.Repository)
            .Should().Match<ImportItem>(i => i.Action == ImportAction.Conflict && i.Reason == ImportReasons.RepositoryPasswordDiffers);
        Item(Plan(Source(), otherPath, agents: Target(AgentA)), ImportKinds.Repository)
            .Should().Match<ImportItem>(i => i.Action == ImportAction.Conflict && i.Reason == ImportReasons.RepositoryPathDiffers);
    }

    [Fact]
    public void AJobOnAnotherDestinationOfTheTarget_IsAConflict()
    {
        var otherDrive = Guid.NewGuid();
        var target = Source() with
        {
            Destinations = [.. Source().Destinations, new DestinationExport(otherDrive, "Autre", "Autre", DriveSecrets)],
            Jobs = [Source().Jobs[0] with { DestinationId = otherDrive }],
        };

        var plan = Plan(Source(), target, agents: Target(AgentA));

        Item(plan, ImportKinds.Job).Should().Match<ImportItem>(i => i.Action == ImportAction.Conflict && i.Reason == ImportReasons.JobDestinationDiffers);
    }

    [Fact]
    public void AJobChange_IsReported_WithItsInstanceRewritten()
    {
        var targetInstance = Guid.NewGuid();
        var instance = new DatabaseInstanceExport(InstanceId, AgentA, new DatabaseInstanceInput("pg", "postgresql", "local", Host: null, Port: 5432, Username: "postgres"), "pw", true);
        var source = Source() with { DatabaseInstances = [instance], Jobs = [Source().Jobs[0] with { Settings = JobSettings(instance: InstanceId) }] };
        var target = source with
        {
            DatabaseInstances = [instance with { Id = targetInstance }],
            Jobs = [Source().Jobs[0] with { Settings = JobSettings(instance: targetInstance) }],
        };

        var unchanged = Plan(source, target, agents: Target(AgentA));
        var changed = Plan(source with { Jobs = [source.Jobs[0] with { Settings = source.Jobs[0].Settings with { Enabled = false } }] }, target, agents: Target(AgentA));

        Item(unchanged, ImportKinds.DatabaseInstance).Action.Should().Be(ImportAction.Unchanged);
        Item(unchanged, ImportKinds.Job).Action.Should().Be(ImportAction.Unchanged, "the instance identifier is rewritten before the comparison");
        Item(changed, ImportKinds.Job).Fields.Should().Equal("settings");
    }

    [Fact]
    public void AJobOnASkippedInstance_IsSkipped()
    {
        var source = Source() with
        {
            Agents = [.. Source().Agents, new AgentReference(AgentB, "srv-02", "srv-02.lan")],
            DatabaseInstances = [new DatabaseInstanceExport(InstanceId, AgentB, new DatabaseInstanceInput("pg", "postgresql", "local"), null, false)],
            Jobs = [Source().Jobs[0] with { Settings = JobSettings(instance: InstanceId) }],
        };

        var plan = Plan(source, Empty, agents: Target(AgentA));

        Item(plan, ImportKinds.Job).Should().Match<ImportItem>(i => i.Action == ImportAction.Skip && i.Reason == ImportReasons.InstanceSkipped);
    }

    [Fact]
    public void Merge_DeletesNothing_Replace_DeletesWhatTheFileDoesNotCarry()
    {
        var stray = new JobExport(Guid.NewGuid(), AgentA, DriveId, JobSettings("Ancien"), new RestoreTestExport(true, 7, 10));
        var target = Source() with
        {
            Jobs = [.. Source().Jobs, stray],
            JobTemplates = [new JobTemplateExport(Guid.NewGuid(), new JobTemplateInput("Modèle", null, [], new JobTemplateDefinition([])))],
            MessageTemplates = [new MessageTemplateExport("runFailed", "fr", "text", new MessageTemplateInput(null, null, "x"))],
            AlertThresholds = new AlertThresholdsExport(80, 2),
        };

        var merge = Plan(Source(), target, agents: Target(AgentA));
        var replace = Plan(Source(), target, ImportMode.Replace, agents: Target(AgentA));

        merge.Items.Should().NotContain(i => i.Action == ImportAction.Delete);
        replace.Items.Where(i => i.Action == ImportAction.Delete).Select(i => (i.Kind, i.Key)).Should().BeEquivalentTo(new[]
        {
            (ImportKinds.Job, "Ancien"),
            (ImportKinds.JobTemplate, "Modèle"),
            (ImportKinds.MessageTemplate, "runFailed/fr/text"),
            (ImportKinds.AlertThresholds, ImportKinds.AlertThresholds),
        });
        replace.Items.Should().NotContain(i => i.Kind == ImportKinds.Repository && i.Action == ImportAction.Delete, "a repository is never deleted");
    }

    [Fact]
    public void Replace_NeverDeletesTheDefaultChannel()
    {
        var target = Empty with
        {
            Channels = [new ChannelExport(Guid.NewGuid(), "email", "E-mail", true, true, [], null, null, null)],
        };

        var plan = Plan(Empty, target, ImportMode.Replace);

        plan.Items.Should().BeEmpty();
    }

    [Fact]
    public void TheDefaultChannel_MatchesTheTargetsDefault_WhateverItsIdentifier()
    {
        var source = Empty with { Channels = [new ChannelExport(ChannelId, "email", "E-mail", true, true, ["a@example.org"], null, null, null)] };
        var target = Empty with { Channels = [new ChannelExport(Guid.NewGuid(), "email", "Courriel", true, true, [], null, null, null)] };

        var plan = Plan(source, target);

        Item(plan, ImportKinds.Channel).Should().Match<ImportItem>(i => i.Action == ImportAction.Update && i.TargetId == target.Channels[0].Id);
        Item(plan, ImportKinds.Channel).Fields.Should().Equal("name", "recipients");
    }

    [Fact]
    public void AChannelOfAnotherType_IsAConflict_AndItsRulesAreSkipped()
    {
        var rule = new RuleExport(RuleId, new NotificationRuleInput("Échecs", "runFailed", ChannelId, true, null, null, null, null, null, null));
        var source = Empty with { Channels = [new ChannelExport(ChannelId, "slack", "Ops", true, false, [], null, "hooks.slack.com", new ChannelSecretsExport("https://hooks.slack.com/x", null))], Rules = [rule] };
        var target = Empty with { Channels = [new ChannelExport(ChannelId, "discord", "Ops", true, false, [], null, "discord.com", null)] };

        var plan = Plan(source, target);

        Item(plan, ImportKinds.Channel).Reason.Should().Be(ImportReasons.ChannelTypeDiffers);
        Item(plan, ImportKinds.Rule).Should().Match<ImportItem>(i => i.Action == ImportAction.Skip && i.Reason == ImportReasons.ChannelSkipped);
    }

    [Fact]
    public void ARuleWhoseFilterCannotBeResolved_IsSkipped_RatherThanWidened()
    {
        var channel = new ChannelExport(ChannelId, "email", "E-mail", true, true, [], null, null, null);
        var rule = new RuleExport(RuleId, new NotificationRuleInput("Agent", "agentOffline", ChannelId, true, new RuleFilterInput([AgentA], null, null), null, 15, null, null, null));
        var source = Source() with { Channels = [channel], Rules = [rule] };

        var unresolved = Plan(source, Empty, agents: Target(AgentB));
        var resolved = Plan(source, Empty, agents: Target(AgentA));

        Item(unresolved, ImportKinds.Rule).Should().Match<ImportItem>(i => i.Action == ImportAction.Skip && i.Reason == ImportReasons.FilterUnresolved);
        Item(resolved, ImportKinds.Rule).Action.Should().Be(ImportAction.Add);
    }

    [Fact]
    public void ARuleChange_IsComparedWithItsReferencesRewritten()
    {
        var targetChannel = Guid.NewGuid();
        var targetGroup = Guid.NewGuid();
        var settings = new NotificationRuleInput("Groupe", "runFailed", ChannelId, true, new RuleFilterInput(null, [GroupId], null), null, null, 30, 0, true);
        var source = Source() with
        {
            Channels = [new ChannelExport(ChannelId, "email", "Équipe", true, false, ["a@example.org"], null, null, null)],
            Rules = [new RuleExport(RuleId, settings)],
        };
        var target = source with
        {
            Labels = [source.Labels[0] with { Id = targetGroup }],
            Channels = [source.Channels[0] with { Id = targetChannel }],
            Rules = [new RuleExport(Guid.NewGuid(), settings with { ChannelId = targetChannel, Filter = new RuleFilterInput(null, [targetGroup], null) })],
        };

        var plan = Plan(source, target, agents: Target(AgentA));

        Item(plan, ImportKinds.Rule).Action.Should().Be(ImportAction.Unchanged);
    }

    [Fact]
    public void TheBrand_IsMergedOrReplaced()
    {
        var source = Empty with { Brand = new BrandExport(new Dictionary<string, string> { ["name"] = "Coffre" }, [new BrandAssetExport("light", [1, 2])]) };
        var target = Empty with { Brand = new BrandExport(new Dictionary<string, string> { ["name"] = "Ancien", ["supportUrl"] = "https://x" }, [new BrandAssetExport("dark", [3])]) };

        var merge = Plan(source, target);
        var replace = Plan(source, target, ImportMode.Replace);

        Item(merge, ImportKinds.Brand).Fields.Should().Equal("name");
        Item(replace, ImportKinds.Brand).Fields.Should().Equal("name", "supportUrl");
        merge.Items.Where(i => i.Kind == ImportKinds.BrandAsset).Select(i => (i.Key, i.Action)).Should().Equal(("light", ImportAction.Add));
        replace.Items.Where(i => i.Kind == ImportKinds.BrandAsset).Select(i => (i.Key, i.Action)).Should().BeEquivalentTo(new[] { ("light", ImportAction.Add), ("dark", ImportAction.Delete) });
    }

    [Fact]
    public void TheSettings_AreAddedChangedOrLeft()
    {
        var source = Empty with
        {
            NotificationSettings = new NotificationSettingsInput("monday", 8, "Europe/Paris", 5),
            Email = new EmailExport("smtp.example.org", 587, "startTls", "user", "bh@example.org", null, true, "pw"),
        };
        var target = Empty with { Email = new EmailExport("smtp.example.org", 587, "startTls", "user", "bh@example.org", null, true, "other") };

        var plan = Plan(source, target);

        Item(plan, ImportKinds.NotificationSettings).Action.Should().Be(ImportAction.Add);
        Item(plan, ImportKinds.Email).Fields.Should().Equal(ImportKinds.SecretField);
    }

    [Fact]
    public void ThePlan_IsTheSameForTheSameInputs()
    {
        var first = Plan(Source(), Empty, agents: Target(AgentA));
        var second = Plan(Source(), Empty, agents: Target(AgentA));

        first.Items.Should().Equal(second.Items, (a, b) => a.Kind == b.Kind && a.Key == b.Key && a.Action == b.Action && a.Fields.SequenceEqual(b.Fields));
    }
}
