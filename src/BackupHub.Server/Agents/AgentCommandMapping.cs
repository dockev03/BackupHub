using BackupHub.Application.Agents;
using BackupHub.Application.Databases;
using BackupHub.Application.Jobs;
using BackupHub.Contracts.V1;
using DirectoryListing = BackupHub.Application.Agents.DirectoryListing;
using FsEntry = BackupHub.Application.Agents.FsEntry;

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
            RunJobNow = new RunJobNow { Job = ToDefinition(run.Job, Index(run.Instances)) },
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
        _ => throw new ArgumentOutOfRangeException(nameof(outgoing), "Unknown request type."),
    };

    private static SyncSchedule ToSchedule(SyncScheduleRequest sync)
    {
        var schedule = new SyncSchedule { Revision = sync.Revision };
        var instances = Index(sync.Instances);
        schedule.Jobs.Add(sync.Jobs.Select(job => ToDefinition(job, instances)));
        return schedule;
    }

    private static Dictionary<Guid, DatabaseInstanceDto> Index(IReadOnlyList<DatabaseInstanceDto>? instances) =>
        (instances ?? []).ToDictionary(i => i.Id);

    /// <summary>What the agent needs to run the job, on demand or on its schedule. Never a secret (S5).</summary>
    private static JobDefinition ToDefinition(BackupJobDto job, Dictionary<Guid, DatabaseInstanceDto> instances)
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

        if (response.ResultCase != CommandResponse.ResultOneofCase.Directory
            || response.Directory.Entries.Count > AgentReply.MaxEntries)
        {
            return null;
        }

        var entries = new List<FsEntry>(response.Directory.Entries.Count);
        foreach (var entry in response.Directory.Entries)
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

        var next = response.Directory.NextPageToken;
        return new AgentReply(status.Value, new DirectoryListing(response.Directory.Path, entries, next.Length == 0 ? null : next), Message: message);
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
