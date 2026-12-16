using BackupHub.Domain.Branding;

namespace BackupHub.Domain.Tests.Branding;

/// <summary>
/// Every brand versioned in <c>branding/</c> can be mounted as is by a server: a complete <c>brand.json</c> whose
/// values are all accepted, and images the server would serve.
/// </summary>
public sealed class RepositoryBrandsTests
{
    public static TheoryData<string> Brands()
    {
        var data = new TheoryData<string>();
        foreach (var directory in Directory.GetDirectories(BrandingRoot()))
        {
            data.Add(Path.GetFileName(directory));
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Brands))]
    public void Brand_IsComplete_AndItsImagesAreAccepted(string brand)
    {
        var directory = Path.Combine(BrandingRoot(), brand);

        // The reader drops a value it refuses: a missing key is either absent or invalid.
        var content = BrandJsonReader.Read(File.ReadAllText(Path.Combine(directory, "brand.json")));

        content.Values.Keys.Should().BeEquivalentTo(BrandFields.All.Select(f => f.Key));
        content.Logos.Keys.Should().BeEquivalentTo(Enum.GetValues<BrandAssetSlot>());
        foreach (var (slot, fileName) in content.Logos)
        {
            var image = File.ReadAllBytes(Path.Combine(directory, fileName));
            BrandAssetInspector.Inspect(image, BrandAssetInspector.DefaultMaxBytes).IsValid.Should().BeTrue($"{slot} is {fileName}");
        }
    }

    private static string BrandingRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "BackupHub.sln")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory?.FullName ?? throw new InvalidOperationException("BackupHub.sln not found above the test binaries."), "branding");
    }
}
