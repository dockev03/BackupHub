using BackupHub.Agent.Ipc;

namespace BackupHub.Tray.Tests;

internal static class TestData
{
    public static readonly DateTimeOffset Now = new(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);

    public static IpcJobStatus Job(
        string name = "Documents",
        bool enabled = true,
        DateTimeOffset? lastSuccess = null,
        IpcRunOutcome? outcome = null,
        DateTimeOffset? nextRun = null,
        Guid? id = null) =>
        new(id ?? Guid.NewGuid(), name, enabled, lastSuccess, outcome, lastSuccess, nextRun);

    public static IpcStatus Status(
        IEnumerable<IpcJobStatus>? jobs = null,
        IpcConnectionState connection = IpcConnectionState.Connected,
        IpcRunProgress? running = null,
        string? serverUrl = "https://backup.example:9443") =>
        new(connection, "1.4.2", [.. jobs ?? [Job(lastSuccess: Now.AddHours(-2), outcome: IpcRunOutcome.Succeeded, nextRun: Now.AddHours(10))]], running, serverUrl);
}
