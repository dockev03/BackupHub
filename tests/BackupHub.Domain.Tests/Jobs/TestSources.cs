using BackupHub.Domain.Jobs;

namespace BackupHub.Domain.Tests.Jobs;

internal static class TestSources
{
    /// <summary>Path source inputs, as the API receives them.</summary>
    public static JobSourceInput[] Paths(params string[] paths) => [.. paths.Select(p => new JobSourceInput(JobSource.PathType, p))];
}
