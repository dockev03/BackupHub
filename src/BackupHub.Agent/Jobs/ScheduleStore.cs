using BackupHub.Agent.Identity;
using BackupHub.Contracts.V1;
using Google.Protobuf;

namespace BackupHub.Agent.Jobs;

/// <summary>
/// The last schedule the agent accepted, on disk (<c>schedule.bin</c> in the data directory, the <c>SyncSchedule</c>
/// message as received): the agent runs its jobs after a restart without the server, and announces the revision in
/// <c>Hello</c>. It holds no secret (PROTOCOL.md); it is still owner-only, as everything in the data directory.
/// Written atomically: a crash leaves the previous file.
/// </summary>
public sealed class ScheduleStore(string dataDirectory)
{
    public const string FileName = "schedule.bin";

    /// <summary>Far above 1 000 jobs: a larger file is not ours.</summary>
    public const int MaxFileBytes = 16 * 1024 * 1024;

    public string FilePath { get; } = Path.Combine(dataDirectory, FileName);

    /// <summary>The stored schedule; null when there is none.</summary>
    /// <exception cref="InvalidDataException">The file cannot be read as a schedule.</exception>
    public SyncSchedule? Load()
    {
        var file = new FileInfo(FilePath);
        if (!file.Exists)
        {
            return null;
        }

        if (file.Length > MaxFileBytes)
        {
            throw new InvalidDataException("The stored schedule is too large.");
        }

        try
        {
            return SyncSchedule.Parser.ParseFrom(File.ReadAllBytes(FilePath));
        }
        catch (InvalidProtocolBufferException e)
        {
            throw new InvalidDataException("The stored schedule cannot be read.", e);
        }
    }

    public void Save(SyncSchedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        SecureFiles.WriteAtomically(FilePath, schedule.ToByteArray());
    }
}
