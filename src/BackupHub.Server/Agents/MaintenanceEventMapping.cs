using BackupHub.Application.Maintenance;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Maintenance;

namespace BackupHub.Server.Agents;

/// <summary>A protocol event of a maintenance operation (07b) as the application reads it; bounds are the domain's.</summary>
internal static class MaintenanceEventMapping
{
    /// <summary>A result the domain does not know: the file is dropped from the report, which then fails (a faulty agent).</summary>
    private const RestoreTestFileResult UnknownResult = (RestoreTestFileResult)(-1);

    public static MaintenanceEvent From(Guid operationId, Guid jobId, JobEvent jobEvent)
    {
        ArgumentNullException.ThrowIfNull(jobEvent);
        var kind = jobEvent.Trigger switch
        {
            Contracts.V1.RunTrigger.IntegrityCheck => MaintenanceKind.IntegrityCheck,
            Contracts.V1.RunTrigger.RestoreTest => MaintenanceKind.RestoreTest,
            Contracts.V1.RunTrigger.SnapshotDeletion => MaintenanceKind.SnapshotDeletion,
            _ => throw new ArgumentOutOfRangeException(nameof(jobEvent), jobEvent.Trigger, "Not a maintenance trigger."),
        };
        var status = jobEvent.Type switch
        {
            JobEventType.Started => OperationStatus.Running,
            JobEventType.Succeeded => OperationStatus.Succeeded,
            JobEventType.Failed => OperationStatus.Failed,
            _ => OperationStatus.Cancelled,
        };
        var succeeded = status == OperationStatus.Succeeded;
        return new MaintenanceEvent(
            operationId,
            jobId,
            kind,
            status,
            jobEvent.TimestampUnixMs,
            succeeded ? jobEvent.Summary?.DurationMs : null,
            status is OperationStatus.Failed or OperationStatus.Succeeded ? jobEvent.ErrorMessage : null)
        {
            Integrity = succeeded && kind == MaintenanceKind.IntegrityCheck && jobEvent.Integrity is { } integrity
                ? new IntegrityFindings(integrity.Damaged, integrity.ErrorCount, [.. integrity.BrokenPacks], [.. integrity.Errors])
                : null,
            RestoreTest = succeeded && kind == MaintenanceKind.RestoreTest && jobEvent.RestoreTest is { } report
                ? new RestoreTestFindings(
                    report.SnapshotId.Length == 0 ? null : report.SnapshotId,
                    (long)Math.Min(report.CandidateFiles, long.MaxValue),
                    [.. report.Files.Select(f => new Domain.Maintenance.RestoreTestFile(f.SnapshotId, f.Path, (long)Math.Min(f.Size, long.MaxValue), ToResult(f.Result)))],
                    report.TemporaryFilesLeft)
                : null,
        };
    }

    private static RestoreTestFileResult ToResult(RestoreTestResult result) => result switch
    {
        RestoreTestResult.Identical => RestoreTestFileResult.Identical,
        RestoreTestResult.Verified => RestoreTestFileResult.Verified,
        RestoreTestResult.Different => RestoreTestFileResult.Different,
        RestoreTestResult.Missing => RestoreTestFileResult.Missing,
        _ => UnknownResult,
    };
}
