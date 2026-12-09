using System.Diagnostics;
using System.Runtime.Versioning;
using BackupHub.Agent.Browsing;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Tests.Browsing;

/// <summary>Phase 03, sub-step 03a: one level, metadata only, pages, unreadable entries listed anyway.</summary>
public sealed class DirectoryListerTests : IDisposable
{
    private readonly BrowsingTree _tree = new();

    public void Dispose() => _tree.Dispose();

    private static DirectoryListing List(DirectoryLister lister, string path, uint pageSize = 0, string token = "") =>
        lister.List(path, pageSize, token, CancellationToken.None);

    private static List<FsEntry> ListAll(DirectoryLister lister, string path, uint pageSize)
    {
        var all = new List<FsEntry>();
        var token = string.Empty;
        do
        {
            var page = List(lister, path, pageSize, token);
            page.Entries.Count.Should().BeLessThanOrEqualTo((int)pageSize);
            all.AddRange(page.Entries);
            token = page.NextPageToken;
        }
        while (token.Length > 0);

        return all;
    }

    [Fact]
    public void AnEmptyPath_ListsTheRoots()
    {
        var missing = Path.Join(_tree.Base, "missing-root");
        var lister = new DirectoryLister(new PathGuard([_tree.Root, missing], new BrowsingExclusions([])));

        var listing = List(lister, string.Empty);

        listing.Path.Should().BeEmpty();
        listing.Entries.Select(e => e.Name).Should().BeEquivalentTo([_tree.Root, missing]);
        listing.Entries.Should().OnlyContain(e => e.Type == FsEntryType.Directory);
        listing.Entries.Single(e => e.Name == _tree.Root).Readable.Should().BeTrue();
        listing.Entries.Single(e => e.Name == missing).Readable.Should().BeFalse();
        listing.NextPageToken.Should().BeEmpty();
    }

    [Fact]
    public void OneLevel_DirectoriesFirst_ThenFiles_ByNameIgnoringCase()
    {
        _tree.Dir("root", "beta");
        _tree.Dir("root", "Alpha");
        _tree.Dir("root", "alpha", "deeper");
        _tree.FileAt("12345", "root", "b.txt");
        _tree.FileAt("1", "root", "A.txt");

        var listing = List(_tree.Lister(), _tree.Root);

        listing.Path.Should().Be(_tree.Root);
        var names = listing.Entries.Select(e => e.Name).ToList();
        if (OperatingSystem.IsWindows())
        {
            names.Should().Equal("Alpha", "beta", "A.txt", "b.txt");
        }
        else
        {
            names.Should().Equal("Alpha", "alpha", "beta", "A.txt", "b.txt");
        }

        names.Should().NotContain("deeper", "only one level is listed");
    }

    [Fact]
    public void Metadata_AreNameTypeSizeDateAndReadability()
    {
        var file = _tree.FileAt("12345", "root", "data.bin");
        var date = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(file, date);
        _tree.Dir("root", "folder");

        var entries = List(_tree.Lister(), _tree.Root).Entries;

        var fileEntry = entries.Single(e => e.Name == "data.bin");
        fileEntry.Type.Should().Be(FsEntryType.File);
        fileEntry.SizeBytes.Should().Be(5);
        fileEntry.ModifiedUnixMs.Should().Be(new DateTimeOffset(date).ToUnixTimeMilliseconds());
        fileEntry.Readable.Should().BeTrue();
        var folder = entries.Single(e => e.Name == "folder");
        folder.Type.Should().Be(FsEntryType.Directory);
        folder.SizeBytes.Should().Be(0);
    }

    [Fact]
    public void ALink_IsListedAsALink_AndNotFollowed()
    {
        Directory.CreateSymbolicLink(Path.Join(_tree.Root, "to-outside"), _tree.Outside);
        File.CreateSymbolicLink(Path.Join(_tree.Root, "to-secret"), Path.Join(_tree.Outside, "secret.txt"));

        var entries = List(_tree.Lister(), _tree.Root).Entries;

        entries.Select(e => e.Name).Should().BeEquivalentTo(["to-outside", "to-secret"]);
        entries.Should().OnlyContain(e => e.Type == FsEntryType.Symlink && e.SizeBytes == 0);
        var act = () => List(_tree.Lister(), Path.Join(_tree.Root, "to-outside"));
        act.Should().Throw<BrowsingException>().Which.Status.Should().Be(ResponseStatus.ErrorForbiddenPath);
    }

    [Fact]
    public void ExcludedEntries_AreLeftOut()
    {
        _tree.Dir("root", ".ssh");
        _tree.Dir("root", "docs");
        _tree.FileAt("k", "root", "docs", "ssh_host_key");
        _tree.FileAt("t", "root", "docs", "notes.txt");
        var lister = _tree.Lister(Path.Join(_tree.Root, ".ssh"), Path.Join(_tree.Root, "docs", "ssh_host_*"));

        List(lister, _tree.Root).Entries.Select(e => e.Name).Should().Equal("docs");
        List(lister, Path.Join(_tree.Root, "docs")).Entries.Select(e => e.Name).Should().Equal("notes.txt");
    }

    [Fact]
    public void TenThousandEntries_ArePagedWithoutRepetitionOrGap()
    {
        var dir = _tree.Dir("root", "big");
        var expected = new List<string>();
        for (var i = 0; i < 9_990; i++)
        {
            var name = $"file-{i:D5}.txt";
            File.Create(Path.Join(dir, name)).Dispose();
            expected.Add(name);
        }

        for (var i = 0; i < 10; i++)
        {
            Directory.CreateDirectory(Path.Join(dir, $"dir-{i}"));
        }

        var watch = Stopwatch.StartNew();
        var all = ListAll(_tree.Lister(), dir, 200);
        watch.Stop();

        all.Should().HaveCount(10_000);
        all.Take(10).Should().OnlyContain(e => e.Type == FsEntryType.Directory);
        all.Skip(10).Select(e => e.Name).Should().Equal(expected);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30));
    }

    [Theory]
    [InlineData(0u, DirectoryLister.DefaultPageSize)]
    [InlineData(10u, 10)]
    [InlineData(100_000u, DirectoryLister.MaxPageSize)]
    public void PageSize_DefaultsTo200_AndIsCappedAt500(uint asked, int expected)
    {
        var dir = _tree.Dir("root", "many");
        for (var i = 0; i < 600; i++)
        {
            File.Create(Path.Join(dir, $"{i:D3}")).Dispose();
        }

        var page = List(_tree.Lister(), dir, asked);

        page.Entries.Should().HaveCount(expected);
        page.NextPageToken.Should().NotBeEmpty();
    }

    [Fact]
    public void AFolderChangingBetweenPages_NeitherRepeatsNorSkipsTheEntriesThatStay()
    {
        var dir = _tree.Dir("root", "moving");
        foreach (var name in new[] { "a", "b", "c", "d", "e", "f" })
        {
            File.Create(Path.Join(dir, name)).Dispose();
        }

        var lister = _tree.Lister();
        var first = List(lister, dir, 3);
        File.Delete(Path.Join(dir, "a"));
        File.Create(Path.Join(dir, "0")).Dispose();
        File.Create(Path.Join(dir, "z")).Dispose();
        var second = List(lister, dir, 10, first.NextPageToken);

        first.Entries.Select(e => e.Name).Should().Equal("a", "b", "c");
        second.Entries.Select(e => e.Name).Should().Equal("d", "e", "f", "z");
        second.NextPageToken.Should().BeEmpty();
    }

    [Theory]
    [InlineData("not base64 !")]
    [InlineData("AAAA")]
    [InlineData("MQ")]
    [InlineData("MjBh")]
    public void AnAlteredPageToken_IsRefused(string token)
    {
        var act = () => List(_tree.Lister(), _tree.Root, 0, token);

        act.Should().Throw<BrowsingException>().Which.Status.Should().Be(ResponseStatus.ErrorInvalid);
    }

    [Fact]
    public void ATooLongPageToken_IsRefused()
    {
        var act = () => List(_tree.Lister(), _tree.Root, 0, new string('A', EntryKey.MaxTokenLength + 1));

        act.Should().Throw<BrowsingException>().Which.Status.Should().Be(ResponseStatus.ErrorInvalid);
    }

    [Fact]
    public void APageToken_NamingAnotherDirectory_IsRefused()
    {
        var token = new EntryKey(1, Path.Join("..", "outside")).ToToken();

        EntryKey.TryParseToken(token, out _).Should().BeFalse();
    }

    [Fact]
    public void PageTokens_RoundTrip()
    {
        var key = new EntryKey(1, "café \U0001F4C1.txt");

        EntryKey.TryParseToken(key.ToToken(), out var parsed).Should().BeTrue();
        parsed.Should().Be(key);
    }

    [Theory]
    [InlineData("café")]
    [InlineData("café")]
    [InlineData("\U0001F4C1 docs")]
    public void UnicodeNames_AreListedAsTheyAre(string name)
    {
        _tree.Dir("root", name);

        List(_tree.Lister(), _tree.Root).Entries.Select(e => e.Name).Should().Equal(name);
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void UnreadableEntries_AreListed_AndTheRestToo()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes; Windows has its own test.");
        var file = _tree.FileAt("secret", "root", "locked.txt");
        var dir = _tree.Dir("root", "locked-dir");
        _tree.FileAt("ok", "root", "open.txt");
        File.SetUnixFileMode(file, UnixFileMode.None);
        File.SetUnixFileMode(dir, UnixFileMode.None);
        Assert.SkipWhen(CanStillRead(file), "Running as root: the system reads everything.");

        var entries = List(_tree.Lister(), _tree.Root).Entries;

        entries.Select(e => e.Name).Should().Equal("locked-dir", "locked.txt", "open.txt");
        entries.Single(e => e.Name == "locked.txt").Readable.Should().BeFalse();
        entries.Single(e => e.Name == "locked.txt").SizeBytes.Should().Be(6);
        entries.Single(e => e.Name == "locked-dir").Readable.Should().BeFalse();
        entries.Single(e => e.Name == "open.txt").Readable.Should().BeTrue();
    }

    [Fact]
    public void ALockedWindowsFile_IsListed_AsNotReadable()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows sharing modes.");
        var file = _tree.FileAt("secret", "root", "locked.txt");
        _tree.FileAt("ok", "root", "open.txt");
        using var exclusive = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var entries = List(_tree.Lister(), _tree.Root).Entries;

        entries.Single(e => e.Name == "locked.txt").Readable.Should().BeFalse();
        entries.Single(e => e.Name == "locked.txt").SizeBytes.Should().Be(6);
        entries.Single(e => e.Name == "open.txt").Readable.Should().BeTrue();
    }

    [Fact]
    public async Task AFifo_IsListedWithoutBeingOpened()
    {
        // Opening a FIFO for reading blocks until a writer comes: the listing would hang if it read any content.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "FIFOs are a Unix feature.");
        var fifo = Path.Join(_tree.Root, "pipe");
        using (var mkfifo = Process.Start("mkfifo", [fifo]))
        {
            await mkfifo.WaitForExitAsync(TestContext.Current.CancellationToken);
            mkfifo.ExitCode.Should().Be(0);
        }

        var listing = Task.Run(() => List(_tree.Lister(), _tree.Root), TestContext.Current.CancellationToken);
        var finished = await Task.WhenAny(listing, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        finished.Should().BeSameAs(listing, "listing never opens an entry for reading");
        (await listing).Entries.Select(e => e.Name).Should().Equal("pipe");
    }

    private static bool CanStillRead(string file)
    {
        try
        {
            File.ReadAllBytes(file);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
