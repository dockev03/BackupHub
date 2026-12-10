using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using BackupHub.Agent.Identity;
using BackupHub.Contracts.V1;
using Google.Protobuf;
using Microsoft.Extensions.Logging;

namespace BackupHub.Agent.Jobs;

/// <summary>
/// The secrets of the scheduled jobs, kept encrypted on disk so that a run goes on while the server is unreachable
/// (ADR-0005, SECURITY.md S5): <c>job-secrets.bin</c> in the data directory (owner-only, written atomically), one
/// entry per job, each the <c>GetJobSecretsResponse</c> sealed by <see cref="ISecretSealer"/> with the job id as
/// associated data. Refreshed by each successful <c>GetJobSecrets</c>; an entry leaves with its job's removal from
/// the schedule, a refusal of the server, or the agent's revocation. Nothing is ever decrypted except for a run.
/// </summary>
public sealed partial class JobSecretCache : IDisposable
{
    public const string FileName = "job-secrets.bin";

    /// <summary>Far above <see cref="ScheduleState.MaxJobs"/> entries of real secrets: a larger file is not ours.</summary>
    public const int MaxFileBytes = 16 * 1024 * 1024;

    /// <summary>A password, a token and a few rclone variables fit far below.</summary>
    public const int MaxEntryBytes = 256 * 1024;

    private static readonly byte[] Magic = "BHSC"u8.ToArray();

    private const byte FormatVersion = 1;

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, byte[]> _entries = [];
    private readonly ISecretSealer _sealer;
    private readonly ScheduleState _schedule;
    private readonly ILogger _logger;

    public JobSecretCache(string dataDirectory, ISecretSealer sealer, ScheduleState schedule, ILogger<JobSecretCache> logger)
    {
        ArgumentNullException.ThrowIfNull(sealer);
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(logger);
        FilePath = Path.Combine(dataDirectory, FileName);
        _sealer = sealer;
        _schedule = schedule;
        _logger = logger;
        try
        {
            Load();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _entries.Clear();
            LogUnreadable(logger, e);
        }

        Prune();
        schedule.Changed += OnScheduleChanged;
    }

    public string FilePath { get; }

    /// <summary>The jobs that have an entry.</summary>
    public IReadOnlyCollection<Guid> Jobs
    {
        get
        {
            lock (_gate)
            {
                return [.. _entries.Keys];
            }
        }
    }

    /// <summary>Keeps <paramref name="secrets"/> for <paramref name="jobId"/> when the job is in the current schedule.</summary>
    /// <returns>False when the job is not scheduled (a manual run of another job): nothing is kept.</returns>
    public bool Store(Guid jobId, GetJobSecretsResponse secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        if (!IsScheduled(jobId))
        {
            return false;
        }

        var plaintext = secrets.ToByteArray();
        try
        {
            var sealedEntry = _sealer.Seal(plaintext, AssociatedData(jobId));
            lock (_gate)
            {
                _entries[jobId] = sealedEntry;
                Save();
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        return true;
    }

    /// <summary>The kept secrets of <paramref name="jobId"/>; null when there are none or they no longer open (dropped).</summary>
    public GetJobSecretsResponse? TryGet(Guid jobId)
    {
        byte[]? sealedEntry;
        lock (_gate)
        {
            _entries.TryGetValue(jobId, out sealedEntry);
        }

        if (sealedEntry is null)
        {
            return null;
        }

        byte[]? plaintext = null;
        try
        {
            plaintext = _sealer.Open(sealedEntry, AssociatedData(jobId));
            return GetJobSecretsResponse.Parser.ParseFrom(plaintext);
        }
        catch (Exception e) when (e is CryptographicException or InvalidProtocolBufferException or IOException or UnauthorizedAccessException)
        {
            LogEntryUnreadable(_logger, jobId, e.GetType().Name);
            Remove(jobId);
            return null;
        }
        finally
        {
            if (plaintext is not null)
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
    }

    public void Remove(Guid jobId)
    {
        lock (_gate)
        {
            if (_entries.Remove(jobId))
            {
                Save();
                LogRemoved(_logger, jobId);
            }
        }
    }

    /// <summary>The agent is revoked: the file and its key go.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            try
            {
                File.Delete(FilePath);
                _sealer.DestroyKey();
                LogCleared(_logger);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                LogClearFailed(_logger, e);
            }
        }
    }

    public void Dispose() => _schedule.Changed -= OnScheduleChanged;

    private void OnScheduleChanged(object? sender, EventArgs e) => Prune();

    private bool IsScheduled(Guid jobId) =>
        _schedule.Jobs.Any(j => Guid.TryParseExact(j.JobId, "D", out var id) && id == jobId);

    /// <summary>Drops the entries of the jobs no longer in the schedule.</summary>
    private void Prune()
    {
        var scheduled = _schedule.Jobs
            .Select(j => Guid.TryParseExact(j.JobId, "D", out var id) ? id : Guid.Empty)
            .ToHashSet();
        lock (_gate)
        {
            var gone = _entries.Keys.Where(id => !scheduled.Contains(id)).ToList();
            if (gone.Count == 0)
            {
                return;
            }

            foreach (var id in gone)
            {
                _entries.Remove(id);
                LogRemoved(_logger, id);
            }

            Save();
        }
    }

    private static byte[] AssociatedData(Guid jobId) =>
        Encoding.ASCII.GetBytes("BackupHub.Agent.JobSecrets.v1:" + jobId.ToString("D"));

    /// <summary>Under the lock. A failed write keeps the entries in memory (used until the agent restarts).</summary>
    private void Save()
    {
        try
        {
            if (_entries.Count == 0)
            {
                File.Delete(FilePath);
                return;
            }

            using var buffer = new MemoryStream();
            buffer.Write(Magic);
            buffer.WriteByte(FormatVersion);
            Span<byte> number = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(number, _entries.Count);
            buffer.Write(number);
            Span<byte> id = stackalloc byte[16];
            foreach (var (jobId, entry) in _entries)
            {
                jobId.TryWriteBytes(id);
                buffer.Write(id);
                BinaryPrimitives.WriteInt32LittleEndian(number, entry.Length);
                buffer.Write(number);
                buffer.Write(entry);
            }

            SecureFiles.WriteAtomically(FilePath, buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogStoreFailed(_logger, e);
        }
    }

    private void Load()
    {
        var file = new FileInfo(FilePath);
        if (!file.Exists)
        {
            return;
        }

        if (file.Length > MaxFileBytes)
        {
            throw new InvalidDataException("The secret cache is too large.");
        }

        ReadOnlySpan<byte> data = File.ReadAllBytes(FilePath);
        if (data.Length < Magic.Length + 5 || !data[..Magic.Length].SequenceEqual(Magic) || data[Magic.Length] != FormatVersion)
        {
            throw new InvalidDataException("Unknown secret cache format.");
        }

        var position = Magic.Length + 1;
        var count = BinaryPrimitives.ReadInt32LittleEndian(data[position..]);
        position += 4;
        if (count < 0 || count > ScheduleState.MaxJobs)
        {
            throw new InvalidDataException("Invalid secret cache entry count.");
        }

        for (var i = 0; i < count; i++)
        {
            if (data.Length - position < 20)
            {
                throw new InvalidDataException("Truncated secret cache.");
            }

            var jobId = new Guid(data.Slice(position, 16));
            var length = BinaryPrimitives.ReadInt32LittleEndian(data[(position + 16)..]);
            position += 20;
            if (length <= 0 || length > MaxEntryBytes || length > data.Length - position)
            {
                throw new InvalidDataException("Invalid secret cache entry.");
            }

            _entries[jobId] = data.Slice(position, length).ToArray();
            position += length;
        }

        if (position != data.Length)
        {
            throw new InvalidDataException("Trailing data in the secret cache.");
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Secret cache unreadable, ignored: offline runs wait for the next secrets from the server")]
    private static partial void LogUnreadable(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cached secrets of job {JobId} cannot be opened ({Reason}), dropped")]
    private static partial void LogEntryUnreadable(ILogger logger, Guid jobId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Cached secrets of job {JobId} removed")]
    private static partial void LogRemoved(ILogger logger, Guid jobId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Secret cache cleared")]
    private static partial void LogCleared(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "The secret cache could not be cleared")]
    private static partial void LogClearFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The secret cache could not be written; kept in memory")]
    private static partial void LogStoreFailed(ILogger logger, Exception exception);
}
