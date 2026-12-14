using BackupHub.Application.Agents;
using BackupHub.Application.Databases;
using BackupHub.Application.Jobs;
using BackupHub.Contracts.V1;
using DirectoryListing = BackupHub.Application.Agents.DirectoryListing;
using FsEntry = BackupHub.Application.Agents.FsEntry;
using SnapshotInfo = BackupHub.Application.Agents.SnapshotInfo;

namespace BackupHub.Server.Agents;

/// <summary>Maps the requests to the protocol and the agent's answers back; an unreadable answer maps to null.</summary>
internal static class AgentCommandMapping
{
    /// <summary>Longest correlation id accepted back: the server sends 32 characters.</summary>
    internal const int CorrelationIdMaxLength = 64;

    /// <summary>Longest run or job id accepted from the agent before parsing (a GUID has 36 characters).</summary>
    internal const int RunIdMaxLength = 64;

    public static ServerMessage ToServerMessage(OutgoingAgentRequest outgoing) => outgoing.Request switch
    {
        ListDirectoryRequest list => new ServerMessage
        {
            CorrelationId = outgoing.CorrelationId,
            // Page size 0: the agent's default (PROTOCOL.md).
            ListDirectory = new ListDirectory { Path = list.Path, PageToken = list.PageToken },
        },
        TestDestinationRequest test => new ServerMessage
        {
            CorrelationId = outgoing.CorrelationId,
            TestDestination = new TestDestination { DestinationId = test.DestinationId.ToString() },
        },
        RunJobNowRequest run => new ServerMessage
        {
            CorrelationId = outgoing.CorrelationId,
            RunJobNow = new RunJobNow { Job = ToDefinition(run.Job, Index(run.Instances), run.MinimumRetentionDays) },
        },
        SyncScheduleRequest sync => new ServerMessage
        {
            CorrelationId = outgoing.CorrelationId,
            SyncSchedule = ToSchedule(sync),
        },
        GetRepositoryStatsRequest stats => new ServerMessage
        {
            CorrelationId = outgoing.CorrelationId,
            GetRepositoryStats = new GetRepositoryStats { JobId = stats.JobId.ToString() },
        },
        DiscoverDockerRequest => new ServerMessage
        {
            CorrelationId = outgoing.CorrelationId,
            DiscoverDocker = new DiscoverDocker(),
        },
        CancelRunRequest cancel => new ServerMessage
        {
            CorrelationId = outgoing.CorrelationId,
            CancelRun = new CancelRun { RunId = cancel.RunId.ToString() },
        },
        RestoreDatabaseRequest restore => new ServerMessage
        {
            CorrelationId = outgoing.CorrelationId,
            RestoreDatabase = new RestoreDatabase
            {
                RestoreId = restore.RestoreId.ToString("D"),
                JobId = restore.JobId.ToString("D"),
                SourceInstanceId = restore.SourceInstanceId.ToString("D"),
                Database = restore.Database,
                Snapshot = restore.Snapshot,
                Target = ToParameters(restore.Target, new DatabaseSource { InstanceId = restore.Target.Id.ToString("D") }),
                TargetDatabase = restore.TargetDatabase,
                Overwrite = restore.Overwrite,
            },
        },
        RestoreFilesRequest files => new ServerMessage
        {
            CorrelationId = outgoing.CorrelationId,
            RestoreFiles = ToRestoreFiles(files),
        },
        ListSnapshotsRequest list => new ServerMessage
        {
            CorrelationId = outgoing.CorrelationId,
            ListSnapshots = new ListSnapshots
            {
                JobId = list.JobId.ToString("D"),
                Kind = list.Kind switch
                {
                    SnapshotKindFilter.Paths => SnapshotKind.Paths,
                    SnapshotKindFilter.Database => SnapshotKind.Database,
                    SnapshotKindFilter.Compose => SnapshotKind.Compose,
                    _ => SnapshotKind.Unspecified,
                },
                InstanceId = list.InstanceId?.ToString("D") ?? string.Empty,
                Database = list.Database ?? string.Empty,
                Project = list.Project ?? string.Empty,
            },
        },
        ListSnapshotDirectoryRequest browse => new ServerMessage
        {
            CorrelationId = outgoing.CorrelationId,
            // Page size 0: the agent's default (PROTOCOL.md).
            ListSnapshotDirectory = new ListSnapshotDirectory
            {
                JobId = browse.JobId.ToString("D"),
                SnapshotId = browse.SnapshotId,
                Path = browse.Path,
                PageToken = browse.PageToken,
            },
        },
        DiffSnapshotsRequest diff => new ServerMessage
        {
            CorrelationId = outgoing.CorrelationId,
            DiffSnapshots = new DiffSnapshots
            {
                JobId = diff.JobId.ToString("D"),
                FromSnapshotId = diff.FromSnapshotId,
                ToSnapshotId = diff.ToSnapshotId,
            },
        },
        CheckRepositoryRequest check => new ServerMessage
        {
            CorrelationId = outgoing.CorrelationId,
            CheckRepository = new CheckRepository { CheckId = check.CheckId.ToString("D"), JobId = check.JobId.ToString("D"), ReadDataPercent = (uint)check.ReadDataPercent },
        },
        VerifyRestoreRequest test => new ServerMessage
        {
            CorrelationId = outgoing.CorrelationId,
            VerifyRestore = new VerifyRestore { TestId = test.TestId.ToString("D"), JobId = test.JobId.ToString("D"), SampleSize = (uint)test.SampleSize },
        },
        ForgetSnapshotsRequest deletion => new ServerMessage
        {
            CorrelationId = outgoing.CorrelationId,
            ForgetSnapshots = new ForgetSnapshots
            {
                DeletionId = deletion.DeletionId.ToString("D"),
                JobId = deletion.JobId.ToString("D"),
                SnapshotIds = { deletion.SnapshotIds },
                MinimumAgeDays = (uint)deletion.MinimumAgeDays,
            },
        },
        UpdateAgentRequest update => new ServerMessage
        {
            CorrelationId = outgoing.CorrelationId,
            UpdateAgent = new UpdateAgent
            {
                UpdateId = update.UpdateId.ToString("D"),
                Version = update.Version,
                SizeBytes = (ulong)update.SizeBytes,
                Sha256 = update.Sha256,
                Signature = update.Signature,
            },
        },
        _ => throw new ArgumentOutOfRangeException(nameof(outgoing), "Unknown request type."),
    };

    private static RestoreFiles ToRestoreFiles(RestoreFilesRequest files)
    {
        var message = new RestoreFiles
        {
            RestoreId = files.RestoreId.ToString("D"),
            JobId = files.JobId.ToString("D"),
            SnapshotId = files.SnapshotId,
        };
        message.Paths.Add(files.Paths);
        return message;
    }

    private static SyncSchedule ToSchedule(SyncScheduleRequest sync)
    {
        var schedule = new SyncSchedule { Revision = sync.Revision };
        var instances = Index(sync.Instances);
        schedule.Jobs.Add(sync.Jobs.Select(job => ToDefinition(job, instances, sync.MinimumRetentionDays)));
        return schedule;
    }

    private static Dictionary<Guid, DatabaseInstanceDto> Index(IReadOnlyList<DatabaseInstanceDto>? instances) =>
        (instances ?? []).ToDictionary(i => i.Id);

    /// <summary>What the agent needs to run the job, on demand or on its schedule. Never a secret (S5).</summary>
    private static JobDefinition ToDefinition(BackupJobDto job, Dictionary<Guid, DatabaseInstanceDto> instances, int minimumRetentionDays)
    {
        var definition = new JobDefinition
        {
            JobId = job.Id.ToString(),
            Name = job.Name,
            Enabled = job.Enabled,
            DestinationId = job.DestinationId.ToString(),
            Cron = job.Schedule?.Cron ?? string.Empty,
            Timezone = job.Schedule?.TimeZone ?? string.Empty,
            CatchUp = job.Schedule?.CatchUp ?? false,
            PreHook = job.Hooks.PreHook ?? string.Empty,
            PostHook = job.Hooks.PostHook ?? string.Empty,
            ContinueOnPreHookFailure = job.Hooks.ContinueOnPreHookFailure,
            Retention = new RetentionPolicy
            {
                KeepLast = (uint)job.Retention.KeepLast,
                KeepDaily = (uint)job.Retention.KeepDaily,
                KeepWeekly = (uint)job.Retention.KeepWeekly,
                KeepMonthly = (uint)job.Retention.KeepMonthly,
                KeepYearly = (uint)job.Retention.KeepYearly,
                PruneMode = string.Equals(job.Retention.PruneMode, "eachRun", StringComparison.Ordinal) ? PruneMode.EachRun : PruneMode.Weekly,
                // 07b (S15, F26): every retention keeps the snapshots younger than the tenant's minimum.
                KeepWithinDays = (uint)Math.Max(1, minimumRetentionDays),
            },
        };
        definition.Sources.Add(job.Sources.Select(source => ToSource(source, instances)));
        definition.Excludes.Add(job.Excludes);
        if (job.Bandwidth is { } bandwidth)
        {
            definition.Bandwidth = ToBandwidth(bandwidth);
        }

        if (job.DockerConsistency is { } consistency)
        {
            definition.DockerConsistency = new DockerConsistency { Project = consistency.Project, MaxStopSeconds = (uint)consistency.MaxStopSeconds };
        }

        return definition;
    }

    private static JobSource ToSource(JobSourceDto source, Dictionary<Guid, DatabaseInstanceDto> instances) => source.Type switch
    {
        Domain.Jobs.JobSource.PathType => new JobSource { Path = new PathSource { Path = source.Path } },
        Domain.Jobs.JobSource.DatabaseType => new JobSource { Database = ToDatabase(source, instances) },
        Domain.Jobs.JobSource.ComposeType => new JobSource
        {
            Compose = new ComposeProjectSource { Project = source.Project, IncludeEnvFiles = source.IncludeEnvFiles ?? true },
        },
        _ => throw new ArgumentOutOfRangeException(nameof(source), source.Type, "Unknown source type."),
    };

    /// <summary>
    /// The instance's parameters, never its password (S5, S9). An instance missing from the set (deleted meanwhile)
    /// goes with its id only: the agent fails the run with a clear message.
    /// </summary>
    private static DatabaseSource ToDatabase(JobSourceDto source, Dictionary<Guid, DatabaseInstanceDto> instances)
    {
        var instanceId = source.InstanceId ?? Guid.Empty;
        var message = new DatabaseSource { InstanceId = instanceId.ToString("D") };
        message.Databases.Add(source.Databases ?? []);
        return instances.TryGetValue(instanceId, out var instance) ? ToParameters(instance, message) : message;
    }

    /// <summary>The instance's parameters in <paramref name="message"/>: never its password, only whether one is stored (S5, S9).</summary>
    private static DatabaseSource ToParameters(DatabaseInstanceDto instance, DatabaseSource message)
    {
        message.Engine = instance.Engine switch
        {
            Domain.Databases.DatabaseEngine.MariaDb => DbEngine.Mariadb,
            Domain.Databases.DatabaseEngine.MySql => DbEngine.Mysql,
            Domain.Databases.DatabaseEngine.PostgreSql => DbEngine.Postgresql,
            Domain.Databases.DatabaseEngine.MongoDb => DbEngine.Mongodb,
            Domain.Databases.DatabaseEngine.Redis => DbEngine.Redis,
            Domain.Databases.DatabaseEngine.Sqlite => DbEngine.Sqlite,
            _ => DbEngine.Unspecified,
        };
        message.Mode = instance.Mode switch
        {
            Domain.Databases.DatabaseAccessMode.DockerContainer => DbAccessMode.DockerContainer,
            Domain.Databases.DatabaseAccessMode.Local => DbAccessMode.Local,
            Domain.Databases.DatabaseAccessMode.Remote => DbAccessMode.Remote,
            _ => DbAccessMode.Unspecified,
        };
        message.ContainerId = instance.ContainerId ?? string.Empty;
        message.Host = instance.Host ?? string.Empty;
        message.Port = (uint)(instance.Port ?? 0);
        message.CredentialsFromContainer = instance.CredentialsFromContainer;
        message.Username = instance.Username ?? string.Empty;
        message.HasPassword = instance.HasStoredPassword;
        message.FilePath = instance.FilePath ?? string.Empty;
        return message;
    }

    /// <summary>The job's upload limit: 0 means unlimited, the times are minutes since midnight, the days a mask (Monday is bit 0).</summary>
    private static BandwidthLimit ToBandwidth(BandwidthLimitDto limit)
    {
        var message = new BandwidthLimit
        {
            DefaultKibPerSecond = limit.DefaultKiBPerSecond ?? 0,
            TimeZone = limit.TimeZone,
        };
        foreach (var window in limit.Windows)
        {
            message.Windows.Add(new BandwidthWindow
            {
                StartMinute = Minutes(window.Start),
                EndMinute = Minutes(window.End),
                Days = window.Days.Aggregate(0, (mask, name) => mask | DayBit(name)),
                KibPerSecond = window.KiBPerSecond ?? 0,
            });
        }

        return message;
    }

    private static int Minutes(string time)
    {
        var parsed = TimeOnly.ParseExact(time, "HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        return (parsed.Hour * 60) + parsed.Minute;
    }

    private static int DayBit(string name) => name switch
    {
        "mon" => 1,
        "tue" => 2,
        "wed" => 4,
        "thu" => 8,
        "fri" => 16,
        "sat" => 32,
        "sun" => 64,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown day."),
    };

    public static AgentReply? ToReply(CommandResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        AgentReplyStatus? status = response.Status switch
        {
            ResponseStatus.Ok => AgentReplyStatus.Ok,
            ResponseStatus.ErrorInvalid => AgentReplyStatus.Invalid,
            ResponseStatus.ErrorForbiddenPath => AgentReplyStatus.ForbiddenPath,
            ResponseStatus.ErrorNotFound => AgentReplyStatus.NotFound,
            ResponseStatus.ErrorBusy => AgentReplyStatus.Busy,
            ResponseStatus.ErrorUnsupported => AgentReplyStatus.Unsupported,
            ResponseStatus.ErrorDisabled => AgentReplyStatus.Disabled,
            ResponseStatus.ErrorInternal => AgentReplyStatus.Internal,
            ResponseStatus.ErrorDestination => AgentReplyStatus.Destination,
            _ => null,
        };
        if (status is null)
        {
            return null;
        }

        var message = response.Message;
        if (response.ResultCase == CommandResponse.ResultOneofCase.None)
        {
            return new AgentReply(status.Value, Message: message);
        }

        if (response.ResultCase == CommandResponse.ResultOneofCase.Ack)
        {
            return new AgentReply(status.Value, Acknowledged: true, Message: message);
        }

        if (response.ResultCase == CommandResponse.ResultOneofCase.RunAccepted)
        {
            var runId = response.RunAccepted.RunId;
            return runId.Length <= RunIdMaxLength && Guid.TryParse(runId, out var parsed) && parsed != Guid.Empty
                ? new AgentReply(status.Value, Message: message, RunId: parsed)
                : null;
        }

        if (response.ResultCase == CommandResponse.ResultOneofCase.RepositoryStats)
        {
            var stats = response.RepositoryStats;
            return new AgentReply(status.Value, Message: message, Stats: new RepositoryStatsReply(
                stats.StoredBytes,
                stats.UncompressedBytes,
                stats.SnapshotCount,
                stats.HasQuotaTotalBytes ? stats.QuotaTotalBytes : null,
                stats.HasQuotaUsedBytes ? stats.QuotaUsedBytes : null,
                stats.HasQuotaFreeBytes ? stats.QuotaFreeBytes : null,
                stats.HasQuotaTrashedBytes ? stats.QuotaTrashedBytes : null));
        }

        if (response.ResultCase == CommandResponse.ResultOneofCase.DockerDiscovery)
        {
            return ToDockerReply(response.DockerDiscovery) is { } docker ? new AgentReply(status.Value, Message: message, Docker: docker) : null;
        }

        if (response.ResultCase == CommandResponse.ResultOneofCase.Snapshots)
        {
            return ToSnapshotList(response.Snapshots) is { } snapshots ? new AgentReply(status.Value, Message: message, Snapshots: snapshots) : null;
        }

        if (response.ResultCase == CommandResponse.ResultOneofCase.SnapshotDiff)
        {
            return ToDiff(response.SnapshotDiff) is { } diff ? new AgentReply(status.Value, Message: message, Diff: diff) : null;
        }

        if (response.ResultCase == CommandResponse.ResultOneofCase.SnapshotDirectory)
        {
            return ToListing(response.SnapshotDirectory) is { } inSnapshot ? new AgentReply(status.Value, Message: message, SnapshotDirectory: inSnapshot) : null;
        }

        if (response.ResultCase != CommandResponse.ResultOneofCase.Directory)
        {
            return null;
        }

        return ToListing(response.Directory) is { } listing ? new AgentReply(status.Value, listing, Message: message) : null;
    }

    /// <summary>A listing of the file browser or of a snapshot; null when an entry is out of range.</summary>
    private static DirectoryListing? ToListing(Contracts.V1.DirectoryListing directory)
    {
        if (directory.Entries.Count > AgentReply.MaxEntries)
        {
            return null;
        }

        var entries = new List<FsEntry>(directory.Entries.Count);
        foreach (var entry in directory.Entries)
        {
            FsEntryKind? kind = entry.Type switch
            {
                FsEntryType.File => FsEntryKind.File,
                FsEntryType.Directory => FsEntryKind.Directory,
                FsEntryType.Symlink => FsEntryKind.Symlink,
                FsEntryType.Other => FsEntryKind.Other,
                _ => null,
            };
            if (kind is null || entry.ModifiedUnixMs < 0 || entry.ModifiedUnixMs > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
            {
                return null;
            }

            var modified = entry.ModifiedUnixMs == 0 ? (DateTimeOffset?)null : DateTimeOffset.FromUnixTimeMilliseconds(entry.ModifiedUnixMs);
            entries.Add(new FsEntry(entry.Name, kind.Value, entry.SizeBytes, modified, entry.Readable));
        }

        var next = directory.NextPageToken;
        return new DirectoryListing(directory.Path, entries, next.Length == 0 ? null : next);
    }

    /// <summary>The snapshots of a job; null when there are too many or a date is out of range (forms: <c>AgentReply.Answers</c>).</summary>
    private static SnapshotListReply? ToSnapshotList(SnapshotList list)
    {
        if (list.Snapshots.Count > SnapshotRequests.MaxSnapshots)
        {
            return null;
        }

        var snapshots = new List<SnapshotInfo>(list.Snapshots.Count);
        foreach (var snapshot in list.Snapshots)
        {
            if (snapshot.TimeUnixMs < DateTimeOffset.MinValue.ToUnixTimeMilliseconds() || snapshot.TimeUnixMs > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
            {
                return null;
            }

            snapshots.Add(new SnapshotInfo(
                snapshot.Id,
                DateTimeOffset.FromUnixTimeMilliseconds(snapshot.TimeUnixMs),
                snapshot.Hostname,
                [.. snapshot.Paths],
                [.. snapshot.Tags],
                snapshot.Parent.Length == 0 ? null : snapshot.Parent,
                snapshot.HasTotalFilesProcessed ? snapshot.TotalFilesProcessed : null,
                snapshot.HasTotalBytesProcessed ? snapshot.TotalBytesProcessed : null,
                snapshot.HasDataAddedBytes ? snapshot.DataAddedBytes : null));
        }

        return new SnapshotListReply(snapshots, list.Truncated);
    }

    /// <summary>The comparison; null when there are too many changes or a kind is unknown.</summary>
    private static SnapshotDiffReply? ToDiff(SnapshotDiff diff)
    {
        if (diff.Changes.Count > SnapshotRequests.MaxChanges)
        {
            return null;
        }

        var changes = new List<Application.Agents.SnapshotChange>(diff.Changes.Count);
        foreach (var change in diff.Changes)
        {
            Application.Agents.SnapshotChangeKind? kind = change.Kind switch
            {
                Contracts.V1.SnapshotChangeKind.Added => Application.Agents.SnapshotChangeKind.Added,
                Contracts.V1.SnapshotChangeKind.Removed => Application.Agents.SnapshotChangeKind.Removed,
                Contracts.V1.SnapshotChangeKind.Modified => Application.Agents.SnapshotChangeKind.Modified,
                Contracts.V1.SnapshotChangeKind.TypeChanged => Application.Agents.SnapshotChangeKind.TypeChanged,
                Contracts.V1.SnapshotChangeKind.Metadata => Application.Agents.SnapshotChangeKind.Metadata,
                _ => null,
            };
            if (kind is null)
            {
                return null;
            }

            changes.Add(new Application.Agents.SnapshotChange(change.Path, kind.Value));
        }

        return new SnapshotDiffReply(
            changes,
            diff.Truncated,
            diff.ChangedFiles,
            diff.AddedFiles,
            diff.AddedDirs,
            diff.AddedOthers,
            diff.AddedBytes,
            diff.RemovedFiles,
            diff.RemovedDirs,
            diff.RemovedOthers,
            diff.RemovedBytes);
    }

    /// <summary>The agent's discovery; null when an engine is unknown or a figure out of range (the forms are checked by <c>AgentReply.Answers</c>).</summary>
    private static DockerDiscoveryReply? ToDockerReply(DockerDiscoveryResult result)
    {
        if (result.Containers.Count > Domain.Databases.DockerDiscovery.MaxContainers || result.Projects.Count > Domain.Databases.DockerDiscovery.MaxProjects)
        {
            return null;
        }

        var containers = new List<Domain.Databases.DockerDatabaseContainer>(result.Containers.Count);
        foreach (var container in result.Containers)
        {
            Domain.Databases.DatabaseEngine? engine = container.Engine switch
            {
                DbEngine.Mariadb => Domain.Databases.DatabaseEngine.MariaDb,
                DbEngine.Mysql => Domain.Databases.DatabaseEngine.MySql,
                DbEngine.Postgresql => Domain.Databases.DatabaseEngine.PostgreSql,
                DbEngine.Mongodb => Domain.Databases.DatabaseEngine.MongoDb,
                DbEngine.Redis => Domain.Databases.DatabaseEngine.Redis,
                _ => null,
            };
            if (engine is null || container.Port > 65535)
            {
                return null;
            }

            containers.Add(new Domain.Databases.DockerDatabaseContainer(
                container.ContainerId,
                container.Name,
                container.Image,
                engine.Value,
                container.EngineVersion.Length == 0 ? null : container.EngineVersion,
                container.ComposeProject.Length == 0 ? null : container.ComposeProject,
                (int)container.Port,
                container.HasCredentials));
        }

        var projects = new List<Domain.Databases.DockerComposeProject>(result.Projects.Count);
        foreach (var project in result.Projects)
        {
            if (project.RunningContainers > int.MaxValue)
            {
                return null;
            }

            projects.Add(new Domain.Databases.DockerComposeProject(
                project.Name, project.WorkingDir.Length == 0 ? null : project.WorkingDir, (int)project.RunningContainers));
        }

        return new DockerDiscoveryReply(result.DockerVersion, result.Truncated, containers, projects);
    }
}
