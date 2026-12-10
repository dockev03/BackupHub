using System.Buffers.Binary;
using BackupHub.Agent.Identity;
using BackupHub.Contracts.V1;
using Google.Protobuf;

namespace BackupHub.Agent.Jobs;

/// <summary>
/// The <c>JobEvent</c> messages not sent yet, on disk (<c>job-events.bin</c> in the data directory, owner-only,
/// rewritten atomically, or appended to): a header, then each event as a length-prefixed protobuf message, oldest
/// first. A record cut by a crash during an append ends the file: the events before it are kept. No secret is in
/// them (error messages are masked before they are built).
/// </summary>
public sealed class JobEventStore(string dataDirectory)
{
    public const string FileName = "job-events.bin";

    /// <summary>One event is a few hundred bytes; its error message is bounded far below.</summary>
    public const int MaxEventBytes = 64 * 1024;

    /// <summary>Above <see cref="JobEventOutbox.MaxPending"/> events of the largest size: a larger file is not ours.</summary>
    public const long MaxFileBytes = 256L * 1024 * 1024;

    private static readonly byte[] Magic = "BHEV"u8.ToArray();

    private const byte FormatVersion = 1;

    public string FilePath { get; } = Path.Combine(dataDirectory, FileName);

    /// <exception cref="InvalidDataException">The file cannot be read as stored events.</exception>
    public IReadOnlyList<JobEvent> Load()
    {
        var file = new FileInfo(FilePath);
        if (!file.Exists)
        {
            return [];
        }

        if (file.Length > MaxFileBytes)
        {
            throw new InvalidDataException("The stored events are too large.");
        }

        var data = File.ReadAllBytes(FilePath);
        if (data.Length < Magic.Length + 1 || !data.AsSpan(0, Magic.Length).SequenceEqual(Magic) || data[Magic.Length] != FormatVersion)
        {
            throw new InvalidDataException("Unknown stored events format.");
        }

        var events = new List<JobEvent>();
        var position = Magic.Length + 1;
        while (position < data.Length)
        {
            if (data.Length - position < 4)
            {
                break;
            }

            var length = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(position));
            position += 4;
            if (length <= 0 || length > MaxEventBytes)
            {
                throw new InvalidDataException("Invalid stored event.");
            }

            if (length > data.Length - position)
            {
                // The last append did not finish.
                break;
            }

            try
            {
                events.Add(JobEvent.Parser.ParseFrom(data, position, length));
            }
            catch (InvalidProtocolBufferException e)
            {
                throw new InvalidDataException("A stored event cannot be read.", e);
            }

            position += length;
        }

        return events;
    }

    /// <summary>Adds <paramref name="jobEvent"/> at the end of the file (created when missing), flushed to disk.</summary>
    public void Append(JobEvent jobEvent)
    {
        ArgumentNullException.ThrowIfNull(jobEvent);
        var bytes = jobEvent.ToByteArray();
        if (bytes.Length > MaxEventBytes)
        {
            return;
        }

        if (!File.Exists(FilePath))
        {
            Save([jobEvent]);
            return;
        }

        using var stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.None);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
        stream.Write(length);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    /// <summary>Replaces the file; no event at all removes it.</summary>
    public void Save(IEnumerable<JobEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        using var buffer = new MemoryStream();
        buffer.Write(Magic);
        buffer.WriteByte(FormatVersion);
        Span<byte> length = stackalloc byte[4];
        var any = false;
        foreach (var jobEvent in events)
        {
            var bytes = jobEvent.ToByteArray();
            if (bytes.Length > MaxEventBytes)
            {
                continue;
            }

            BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
            buffer.Write(length);
            buffer.Write(bytes);
            any = true;
        }

        if (!any)
        {
            File.Delete(FilePath);
            return;
        }

        SecureFiles.WriteAtomically(FilePath, buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
    }
}
