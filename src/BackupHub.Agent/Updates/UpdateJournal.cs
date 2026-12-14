using System.Text.Json;
using System.Text.Json.Serialization;
using BackupHub.Agent.Identity;

namespace BackupHub.Agent.Updates;

/// <summary>Where an update stands on the machine, kept across the restart of the service.</summary>
public enum UpdatePhase
{
    /// <summary>Checked and handed to the guard: installing, then waiting for the new version to connect.</summary>
    Installing,

    /// <summary>The new version connected to the server: kept.</summary>
    Committed,

    /// <summary>The previous version was put back (installation failed, or no connection in time).</summary>
    RolledBack,
}

/// <summary>
/// The update handed to the guard (10b-2): written by the agent before it starts the guard, read by the guard and by
/// the agent that starts next. Paths are the agent's own, never values of the server.
/// </summary>
/// <param name="PackagePath">The checked package, in the agent's data folder.</param>
/// <param name="TargetPath">The installed executable of the agent, replaced on Linux.</param>
/// <param name="GuardPath">Copy of the previous executable: it runs the guard and is put back on a rollback.</param>
/// <param name="Reported">The final state was sent to the server.</param>
public sealed record UpdateRecord(
    Guid UpdateId,
    string FromVersion,
    string ToVersion,
    UpdatePhase Phase,
    string Reason,
    string PackagePath,
    string TargetPath,
    string GuardPath,
    string ServiceName,
    int RollbackAfterMinutes,
    DateTimeOffset HandedOverAt,
    bool Reported);

/// <summary>
/// <c>update-state.json</c> in the data folder (owner only). Written atomically: the guard and the agent may read it
/// at any time. An unreadable file reads as none: nothing is rolled back on a guess.
/// </summary>
public sealed class UpdateJournal(string dataDirectory)
{
    public const string FileName = "update-state.json";

    /// <summary>Folder of the downloaded package and of the guard.</summary>
    public string WorkDirectory { get; } = Path.Combine(dataDirectory, "updates");

    private string FilePath { get; } = Path.Combine(dataDirectory, FileName);

    public UpdateRecord? Read()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize(File.ReadAllBytes(FilePath), UpdateJournalJson.Default.UpdateRecord) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void Write(UpdateRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        SecureFiles.WriteAtomically(FilePath, JsonSerializer.SerializeToUtf8Bytes(record, UpdateJournalJson.Default.UpdateRecord));
    }

    /// <summary>The folder of the package, owner only; created empty.</summary>
    public void ResetWorkDirectory()
    {
        DeleteWorkDirectory();
        SecureFiles.CreateDirectory(WorkDirectory);
    }

    /// <summary>Best effort: a file still in use (the guard's own executable under Windows) stays until next time.</summary>
    public void DeleteWorkDirectory()
    {
        try
        {
            if (Directory.Exists(WorkDirectory))
            {
                Directory.Delete(WorkDirectory, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(UpdateRecord))]
internal sealed partial class UpdateJournalJson : JsonSerializerContext;
