using MapaTur.OrthoBake;

namespace MapaTur.Application.Tests.Terrain;

public sealed class OrthoBakeSourcesTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("ortho-sources-");

    [Fact]
    public void Should_use_only_overlay_replacements_and_preserve_unaffected_hashes()
    {
        string source = MakeTile("original", 1, [1]);
        string other = MakeTile("original", 2, [2]);
        string replacement = MakeTile("patch", 1, [3, 4]);
        var old = OrthoBakeSources.Scan(Folder("original"));

        var merged = OrthoBakeSources.Scan(Folder("original"), Folder("patch"));

        Assert.Equal(2, merged.Count);
        Assert.Equal(replacement, merged[(3, 1)].Path);
        Assert.Equal(other, merged[(3, 2)].Path);
        Assert.Equal(old[(3, 2)].SrcHash, merged[(3, 2)].SrcHash);
        Assert.NotEqual(old[(3, 1)].SrcHash, merged[(3, 1)].SrcHash);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
    }

    [Fact]
    public void Should_reject_overlay_outside_live_coverage()
    {
        MakeTile("original", 1, [1]);
        MakeTile("patch", 2, [2]);

        Assert.Throws<InvalidDataException>(() =>
            OrthoBakeSources.Scan(Folder("original"), Folder("patch")));
    }

    [Fact]
    public void Should_invalidate_changed_page_even_with_same_size_and_timestamp()
    {
        string source = MakeTile("original", 1, [1]);
        string replacement = MakeTile("patch", 1, [2]);
        File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(source));
        var old = OrthoBakeSources.Scan(Folder("original"));

        var merged = OrthoBakeSources.Scan(Folder("original"), Folder("patch"));

        Assert.NotEqual(old[(3, 1)].SrcHash, merged[(3, 1)].SrcHash);
    }

    private string Folder(string name) => Path.Combine(root.FullName, name);

    private string MakeTile(string name, int id, byte[] payload)
    {
        string dir = Directory.CreateDirectory(Path.Combine(Folder(name), "3")).FullName;
        string path = Path.Combine(dir, $"{id}.webp");
        File.WriteAllBytes(path, payload);
        return path;
    }

    public void Dispose() => root.Delete(recursive: true);
}
