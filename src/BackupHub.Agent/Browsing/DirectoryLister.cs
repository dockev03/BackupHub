using System.IO.Enumeration;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Browsing;

/// <summary>
/// Lists one level of a directory accepted by <see cref="PathGuard"/>, page by page (PROTOCOL.md, "Navigateur de
/// fichiers"). Only metadata: name, type, size, modification date and whether the agent may read the entry. Links are
/// never followed while listing, no file is opened for reading, and excluded entries are left out. An entry whose
/// metadata cannot be read is still listed, as not readable.
/// </summary>
public sealed class DirectoryLister(PathGuard guard)
{
    public const int DefaultPageSize = 200;

    public const int MaxPageSize = 500;

    private static readonly EnumerationOptions Options = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
    };

    public DirectoryListing List(string path, uint pageSize, string pageToken, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(pageToken);
        EntryKey? after = null;
        if (pageToken.Length > 0)
        {
            after = EntryKey.TryParseToken(pageToken, out var key)
                ? key
                : throw new BrowsingException(ResponseStatus.ErrorInvalid, "Invalid page token.");
        }

        var size = pageSize == 0 ? DefaultPageSize : (int)Math.Min(pageSize, MaxPageSize);
        return path.Length == 0 ? ListRoots(after, size) : ListDirectory(guard.Resolve(path), after, size, cancellationToken);
    }

    private DirectoryListing ListRoots(EntryKey? after, int size)
    {
        var listing = new DirectoryListing { Path = string.Empty };
        var roots = guard.Roots
            .Select(root => new EntryKey(0, root))
            .Where(key => after is not { } cursor || key > cursor)
            .Order()
            .ToList();
        foreach (var key in roots.Take(size))
        {
            listing.Entries.Add(RootEntry(key.Name));
        }

        if (roots.Count > size)
        {
            listing.NextPageToken = roots[size - 1].ToToken();
        }

        return listing;
    }

    private static FsEntry RootEntry(string root)
    {
        var entry = new FsEntry { Name = root, Type = FsEntryType.Directory };
        try
        {
            var info = new DirectoryInfo(root);
            if (info.Exists)
            {
                entry.ModifiedUnixMs = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                entry.Readable = NativePaths.CanRead(root, isDirectory: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            entry.Readable = false;
        }

        return entry;
    }

    private DirectoryListing ListDirectory(ResolvedDirectory directory, EntryKey? after, int size, CancellationToken cancellationToken)
    {
        // The page is the 'size' smallest keys after the cursor: a max-heap of that size, whatever the folder holds.
        var page = new PriorityQueue<Candidate, EntryKey>(size + 1, Comparer<EntryKey>.Create((a, b) => b.CompareTo(a)));
        var more = false;
        var seen = 0;
        try
        {
            var entries = new FileSystemEnumerable<Candidate>(
                directory.RealPath,
                (ref FileSystemEntry entry) => Candidate.From(ref entry),
                Options);
            foreach (var candidate in entries)
            {
                if (++seen % 1024 == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if ((after is { } cursor && candidate.Key <= cursor) || IsExcluded(directory, candidate.Key.Name))
                {
                    continue;
                }

                page.Enqueue(candidate, candidate.Key);
                if (page.Count > size)
                {
                    page.Dequeue();
                    more = true;
                }
            }
        }
        catch (UnauthorizedAccessException e)
        {
            throw new BrowsingException(ResponseStatus.ErrorForbiddenPath, "Access denied by the system.", e);
        }
        catch (DirectoryNotFoundException e)
        {
            throw new BrowsingException(ResponseStatus.ErrorNotFound, "Directory not found.", e);
        }

        var selected = new List<Candidate>(page.Count);
        while (page.Count > 0)
        {
            selected.Add(page.Dequeue());
        }

        selected.Reverse();
        var listing = new DirectoryListing { Path = directory.Path };
        foreach (var candidate in selected)
        {
            listing.Entries.Add(Describe(Path.Join(directory.RealPath, candidate.Key.Name), candidate));
        }

        if (more)
        {
            listing.NextPageToken = selected[^1].Key.ToToken();
        }

        return listing;
    }

    private bool IsExcluded(ResolvedDirectory directory, string name) =>
        guard.Exclusions.IsExcluded(Path.Join(directory.Path, name)) || guard.Exclusions.IsExcluded(Path.Join(directory.RealPath, name));

    private static FsEntry Describe(string fullPath, Candidate candidate)
    {
        var entry = new FsEntry { Name = candidate.Key.Name, Type = FsEntryType.Other };
        try
        {
            FileSystemInfo info = candidate.IsDirectory ? new DirectoryInfo(fullPath) : new FileInfo(fullPath);
            entry.Type = TypeOf(info, candidate);
            if (entry.Type == FsEntryType.File)
            {
                entry.SizeBytes = ((FileInfo)info).Length;
            }

            entry.ModifiedUnixMs = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();
            // A link is described, never followed: following it is a new request, checked against the roots.
            entry.Readable = entry.Type == FsEntryType.Symlink || NativePaths.CanRead(fullPath, candidate.IsDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Listed anyway: one unreadable entry never hides the rest of the folder.
            entry.SizeBytes = 0;
            entry.Readable = false;
        }

        return entry;
    }

    private static FsEntryType TypeOf(FileSystemInfo info, Candidate candidate)
    {
        if (candidate.IsReparsePoint && info.LinkTarget is not null)
        {
            return FsEntryType.Symlink;
        }

        if (candidate.IsDirectory)
        {
            return FsEntryType.Directory;
        }

        return candidate.IsReparsePoint ? FsEntryType.Other : FsEntryType.File;
    }

    private readonly record struct Candidate(EntryKey Key, bool IsDirectory, bool IsReparsePoint)
    {
        public static Candidate From(ref FileSystemEntry entry)
        {
            var isReparse = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
            var isDirectory = entry.IsDirectory;
            // Real directories first; a link sorts with the files, whatever it points to.
            return new Candidate(new EntryKey(isDirectory && !isReparse ? 0 : 1, entry.FileName.ToString()), isDirectory, isReparse);
        }
    }
}
