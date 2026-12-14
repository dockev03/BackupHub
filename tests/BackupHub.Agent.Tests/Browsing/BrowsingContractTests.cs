using BackupHub.Contracts.V1;
using Google.Protobuf.Reflection;

namespace BackupHub.Agent.Tests.Browsing;

/// <summary>
/// Phase 03 acceptance criterion « aucune commande permettant de lire le contenu d'un fichier n'existe dans le
/// protocole », as an automated review: a new server command or a byte field fails here and must be reviewed.
/// </summary>
public sealed class BrowsingContractTests
{
    [Fact]
    public void TheServerCommands_AreAClosedSet()
    {
        var commands = ServerMessage.Descriptor.Oneofs.Single(o => o.Name == "payload").Fields.Select(f => f.Name);

        commands.Should().BeEquivalentTo(["welcome", "list_directory", "sync_schedule", "test_destination", "run_job_now", "cancel_run", "get_repository_stats", "discover_docker", "restore_database", "restore_files", "list_snapshots", "list_snapshot_directory", "diff_snapshots", "check_repository", "verify_restore", "forget_snapshots", "update_agent"]);
    }

    /// <summary>
    /// 06a-2: the Docker discovery carries nothing the agent could run (S10), and its answer has no field able to
    /// carry the value of an environment variable: only whether credentials exist (S9).
    /// </summary>
    [Fact]
    public void DiscoverDocker_CarriesNothing_AndIsAnsweredWithoutVariables()
    {
        DiscoverDocker.Descriptor.Fields.InDeclarationOrder().Should().BeEmpty();
        DockerDatabaseContainer.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name)
            .Should().Equal("container_id", "name", "image", "engine", "engine_version", "compose_project", "port", "has_credentials");
        DockerComposeProject.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("name", "working_dir", "running_containers");
        DockerDiscoveryResult.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("docker_version", "containers", "projects", "truncated");
    }

    /// <summary>
    /// 07a-1: the snapshot readings name a job, snapshot ids, a tree path and filter parameters the agent checks; the
    /// answers carry metadata and paths, never content (S4): no field of bytes, a listing made of FsEntry.
    /// </summary>
    [Fact]
    public void TheSnapshotReadings_CarryIdsAndParameters_AndAreAnsweredWithMetadata()
    {
        ListSnapshots.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("job_id", "kind", "instance_id", "database", "project");
        ListSnapshotDirectory.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("job_id", "snapshot_id", "path", "page_size", "page_token");
        DiffSnapshots.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("job_id", "from_snapshot_id", "to_snapshot_id");
        CommandResponse.Descriptor.FindFieldByName("snapshot_directory").MessageType.Should().Be(DirectoryListing.Descriptor);
        SnapshotChange.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("path", "kind");
        SnapshotDiff.Descriptor.Fields.InDeclarationOrder().Should().OnlyContain(f => f.Name == "changes" || f.FieldType != FieldType.String);
    }

    /// <summary>
    /// 07a-2: a file restore names a job, a snapshot and paths of the snapshot, never a target folder (the agent's
    /// local restoreDirectory decides it, S4), an option or a secret (GetRestoreSecrets, S5).
    /// </summary>
    [Fact]
    public void RestoreFiles_CarriesIdsAndSnapshotPaths_NeverATarget()
    {
        RestoreFiles.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("restore_id", "job_id", "snapshot_id", "paths");
        ServerMessage.Descriptor.FindFieldByName("restore_files").FieldNumber.Should().Be(7);
        JobEvent.Descriptor.FindFieldByName("restore_directory").FieldNumber.Should().Be(9);
    }

    /// <summary>
    /// 07b (F20, F23, F26): the integrity check, the restore test and the deletion name a job and numbers or snapshot ids
    /// the agent checks; never a path, an option, a command or a secret (S4, S5). The answers come back in the run's
    /// events: an integrity result and a report of paths, sizes and results, never a content or a checksum (S4).
    /// </summary>
    [Fact]
    public void TheMaintenanceCommands_CarryIdsAndNumbers_AndAreAnsweredWithoutContent()
    {
        CheckRepository.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("check_id", "job_id", "read_data_percent");
        VerifyRestore.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("test_id", "job_id", "sample_size");
        ForgetSnapshots.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("deletion_id", "job_id", "snapshot_ids", "minimum_age_days");
        ServerMessage.Descriptor.FindFieldByName("check_repository").FieldNumber.Should().Be(16);
        ServerMessage.Descriptor.FindFieldByName("verify_restore").FieldNumber.Should().Be(17);
        ServerMessage.Descriptor.FindFieldByName("forget_snapshots").FieldNumber.Should().Be(18);
        JobEvent.Descriptor.FindFieldByName("integrity").FieldNumber.Should().Be(10);
        JobEvent.Descriptor.FindFieldByName("restore_test").FieldNumber.Should().Be(11);
        IntegrityResult.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("damaged", "error_count", "broken_packs", "errors", "read_data_percent");
        RestoreTestReport.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("snapshot_id", "candidate_files", "files", "temporary_files_left");
        RestoreTestFile.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("snapshot_id", "path", "size", "result");
        Enum.GetNames<RunTrigger>().Should().Contain(["IntegrityCheck", "RestoreTest", "SnapshotDeletion"]);
    }

    /// <summary>05b: the statistics of a repository are asked for by job id only, and answered with numbers only (F13).</summary>
    [Fact]
    public void GetRepositoryStats_CarriesAJobIdOnly_AndIsAnsweredWithNumbers()
    {
        GetRepositoryStats.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("job_id");
        RepositoryStatsResult.Descriptor.Fields.InDeclarationOrder().Should().OnlyContain(f => f.FieldType == FieldType.UInt64);
    }

    /// <summary>
    /// 04c-2, 05a-1 and 05b: a run and a schedule carry what to back up, when and what to keep, never a secret (fetched
    /// with GetJobSecrets, S5) nor a command: hooks are names the agent looks up in its own agent.json, no restic option as text.
    /// </summary>
    [Fact]
    public void RunJobNow_AndSyncSchedule_CarryJobDefinitionsOnly()
    {
        RunJobNow.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("job");
        SyncSchedule.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("revision", "jobs");
        JobDefinition.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name)
            .Should().Equal(
                "job_id", "name", "enabled", "excludes", "cron", "timezone", "retention", "pre_hook", "post_hook", "destination_id", "bandwidth", "catch_up", "continue_on_pre_hook_failure", "sources", "docker_consistency");
        JobDefinition.Descriptor.FindFieldByName("sources").FieldNumber.Should().Be(16, "field 4 (paths as text) is reserved");
        CancelRun.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("run_id");
    }

    /// <summary>
    /// 06a-1, 06a-3 and 06c: the kinds of source are a closed set; a database source carries parameters, never a command;
    /// a Compose source and the project to stop carry a project NAME, never a folder or a docker argument (S10).
    /// </summary>
    [Fact]
    public void JobSources_AreAClosedSetOfKinds()
    {
        JobSource.Descriptor.Oneofs.Should().ContainSingle().Which.Fields.Select(f => f.Name).Should().Equal("path", "database", "compose");
        ComposeProjectSource.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("project", "include_env_files");
        DockerConsistency.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("project", "max_stop_seconds");
        PathSource.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("path");
        DatabaseSource.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal(
            "instance_id", "engine", "mode", "container_id", "host", "port", "credentials_from_container", "databases", "username", "has_password", "file_path");
    }

    /// <summary>05a-1: the retention is counts and a mode, so the server cannot pass a restic flag through it (S4).</summary>
    [Fact]
    public void TheRetention_CarriesNumbersOnly()
    {
        RetentionPolicy.Descriptor.Fields.InDeclarationOrder().Should().OnlyContain(f => f.FieldType == FieldType.UInt32 || f.FieldType == FieldType.Enum);
    }

    /// <summary>
    /// 04d-2: the upload limit is numbers and a time zone: no restic option as text, so the server cannot pass a flag
    /// through it (SECURITY.md S4). The only string is the IANA time zone, which the agent looks up and never runs.
    /// </summary>
    [Fact]
    public void TheBandwidthLimit_CarriesNumbersAndATimeZoneOnly()
    {
        BandwidthLimit.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("default_kib_per_second", "time_zone", "windows");
        BandwidthWindow.Descriptor.Fields.InDeclarationOrder().Should().OnlyContain(f => f.FieldType == FieldType.Int32);
    }

    /// <summary>
    /// 10b-2 (F41, S11): an update names a package by its id, size, checksum and signature; never a URL, a path or a
    /// command. The package comes on the agent's own channel (DownloadUpdate) and the signature decides.
    /// </summary>
    [Fact]
    public void UpdateAgent_CarriesNoUrlNorCommand()
    {
        UpdateAgent.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("update_id", "version", "size_bytes", "sha256", "signature");
        ServerMessage.Descriptor.FindFieldByName("update_agent").FieldNumber.Should().Be(19);
        AgentMessage.Descriptor.FindFieldByName("update_event").FieldNumber.Should().Be(5);
        UpdateEvent.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("update_id", "state", "version", "reason", "timestamp_unix_ms");
        DownloadUpdateRequest.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("update_id");
    }

    /// <summary>04c-2: progress carries counters, never a file name.</summary>
    [Fact]
    public void Progress_CarriesNoFileName()
    {
        ProgressInfo.Descriptor.Fields.InDeclarationOrder().Should().OnlyContain(f => f.FieldType != FieldType.String);
    }

    /// <summary>04a-2: a test names its destination only; the secrets never travel on the stream (S5).</summary>
    [Fact]
    public void TestDestination_CarriesTheDestinationIdOnly()
    {
        TestDestination.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name).Should().Equal("destination_id");
    }

    [Fact]
    public void NoServerCommand_CarriesOrAsksForContent()
    {
        FieldsReachableFrom(ServerMessage.Descriptor).Should().NotContain(f => f.FieldType == FieldType.Bytes);
    }

    [Fact]
    public void AListing_CarriesMetadataOnly()
    {
        FsEntry.Descriptor.Fields.InDeclarationOrder().Select(f => f.Name)
            .Should().Equal("name", "type", "size_bytes", "modified_unix_ms", "readable");
        FieldsReachableFrom(CommandResponse.Descriptor).Should().NotContain(f => f.FieldType == FieldType.Bytes);
    }

    private static List<FieldDescriptor> FieldsReachableFrom(MessageDescriptor root)
    {
        var seen = new HashSet<string>();
        var fields = new List<FieldDescriptor>();
        var pending = new Stack<MessageDescriptor>([root]);
        while (pending.Count > 0)
        {
            var message = pending.Pop();
            if (!seen.Add(message.FullName))
            {
                continue;
            }

            foreach (var field in message.Fields.InDeclarationOrder())
            {
                fields.Add(field);
                if (field.FieldType == FieldType.Message)
                {
                    pending.Push(field.MessageType);
                }
            }
        }

        return fields;
    }
}
