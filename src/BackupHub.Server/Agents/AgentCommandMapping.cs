using BackupHub.Application.Agents;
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
            RunJobNow = new RunJobNow { Job = ToDefinition(run) },
        },
        CancelRunRequest cancel => new ServerMessage
        {
            CorrelationId = outgoing.CorrelationId,
            CancelRun = new CancelRun { RunId = cancel.RunId.ToString() },
        },
        _ => throw new ArgumentOutOfRangeException(nameof(outgoing), "Unknown request type."),
    };

    /// <summary>What the agent needs to run the job (04c-2: fields 1 to 5 and 11); scheduling comes in phase 05.</summary>
    private static JobDefinition ToDefinition(RunJobNowRequest run)
    {
        var definition = new JobDefinition
        {
            JobId = run.JobId.ToString(),
            Name = run.Name,
            Enabled = run.Enabled,
            DestinationId = run.DestinationId.ToString(),
        };
        definition.Sources.Add(run.Sources);
        definition.Excludes.Add(run.Excludes);
        if (run.Bandwidth is { } bandwidth)
        {
            definition.Bandwidth = ToBandwidth(bandwidth);
        }

        return definition;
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
}
