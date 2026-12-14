using MapaTur.Application.Terrain;
using MapaTur.OrthoBake;

namespace MapaTur.Application.Tests.Terrain;

public sealed class OrthoLayerVerificationTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("ortho-crc-");

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void Should_verify_all_packs_and_count_each_page_once(int workers)
    {
        WriteLayer();

        var counts = OrthoLayerVerification.Check(root.FullName, workers);

        Assert.Equal(16, counts.Ok);
        Assert.True(counts.Passed);
    }

    [Fact]
    public void Should_fail_when_any_worker_finds_a_corrupt_page()
    {
        WriteLayer();
        string path = Pack(6);
        byte[] content = File.ReadAllBytes(path);
        content[^1] ^= 0x80;
        File.WriteAllBytes(path, content);

        var counts = OrthoLayerVerification.Check(root.FullName, 4);

        Assert.Equal(1, counts.Bad);
        Assert.False(counts.Passed);
    }

    [Fact]
    public void Should_flag_a_payload_overlapping_the_table_of_contents()
    {
        WriteLayer();
        string path = Pack(4);
        byte[] content = File.ReadAllBytes(path);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(content.AsSpan(36), 32);
        File.WriteAllBytes(path, content);

        var counts = OrthoLayerVerification.Check(root.FullName, 4);

        Assert.Equal(1, counts.LayoutBad);
    }

    [Fact]
    public void Should_reject_an_extra_file_outside_the_index()
    {
        WriteLayer();
        File.Copy(Pack(1), Pack(10));

        Assert.False(OrthoLayerVerification.Check(root.FullName, 4).Passed);
    }

    private string Pack(int i) => Path.Combine(root.FullName, $"{i}_0.opk");

    private void WriteLayer()
    {
        var cells = new List<OrthoPackIndex.CellEntry>();
        var tiles = new List<(int, int)>();
        for (int i = 0; i < 8; i++)
        {
            OrthoPagePack.Write(Pack(i), 4096,
                [new(0, 0, [1, 2, 3], 1), new(1, 0, [4, 5, 6], 2)]);
            cells.Add(new(i, 0, 4096, 2, new FileInfo(Pack(i)).Length));
            tiles.Add((i * 8, 0));
            tiles.Add((i * 8, 1));
        }

        OrthoPackIndex.Write(Path.Combine(root.FullName, "index.bin"), 8, cells, tiles);
    }

    public void Dispose() => root.Delete(recursive: true);
}
