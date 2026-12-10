using BackupHub.Agent.Configuration;
using BackupHub.Agent.Enrollment;
using BackupHub.Agent.Jobs;
using BackupHub.Agent.Tools;
using BackupHub.Contracts;
using BackupHub.Contracts.V1;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Connection;

/// <summary>
/// The first message of each connection: the machine, the versions of restic and rclone (detected again each time, so
/// that an upgrade shows after the next reconnection) and what <c>agent.json</c> declares, for display only (S2).
/// </summary>
public sealed class AgentHelloFactory(IOptions<AgentOptions> options, ToolVersionDetector tools, ScheduleState schedule)
{
    public async Task<Hello> CreateAsync(CancellationToken cancellationToken)
    {
        var info = AgentInfoFactory.Create();
        info.ResticVersion = await tools.DetectAsync(AgentTool.Restic, cancellationToken);
        info.RcloneVersion = await tools.DetectAsync(AgentTool.Rclone, cancellationToken);
        var settings = options.Value;
        return new Hello
        {
            ProtocolVersion = AgentProtocol.Version,
            Info = info,
            AllowedRoots = { settings.AllowedRoots },
            AvailableHooks = { settings.Hooks.Keys.Order(StringComparer.Ordinal) },
            // The server sends the schedule again only when this is not its current revision.
            ScheduleRevision = schedule.Revision,
        };
    }
}
