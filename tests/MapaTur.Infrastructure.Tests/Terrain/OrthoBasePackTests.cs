using MapaTur.Application.Terrain;
using MapaTur.Infrastructure.Terrain;

namespace MapaTur.Infrastructure.Tests.Terrain;

public sealed class OrthoBasePackTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("mapatur-obp-").FullName;

    [Theory]
    [InlineData(9, 5, 80)] // ANGLE storage 12×8, 6×4, 3×2, 1×1.
    [InlineData(1, 9, 56)] // 4×12, 2×6, 1×3, 1×1.
    [InlineData(1, 1, 24)]
    public void Should_round_trip_complete_rectangular_bc1_chain(int width, int height, int bytes)
    {
        string source = CreateSource();
        byte[] rgba = new byte[width * height * 4];

        OrthoBasePack.Bake(source, rgba, width, height);
        OrthoBasePack? pack = OrthoBasePack.TryLoad(source);

        Assert.NotNull(pack);
        Assert.Equal((width, height, bytes), (pack.Width, pack.Height, pack.Chain.Length));
    }

    [Fact]
    public void Should_include_last_row_and_column_and_exclude_transparent_color_in_mips()
    {
        string source = CreateSource();
        byte[] rgba =
        [
            0, 0, 255, 0, 0, 0, 255, 0, 255, 0, 0, 255,
            0, 0, 255, 0, 0, 0, 255, 0, 255, 0, 0, 255,
            255, 0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 255,
        ];
        var opaqueRed = new byte[8];
        Bc1Encoder.Encode(new byte[] { 255, 0, 0, 255 }, 1, 1, opaqueRed);

        OrthoBasePack.Bake(source, rgba, 3, 3);

        Assert.Equal(opaqueRed, OrthoBasePack.TryLoad(source)!.Chain[^8..]);
    }

    [Fact]
    public void Should_align_storage_for_angle_without_shifting_the_southern_edge()
    {
        string source = CreateSource();
        OrthoBasePack.Bake(source, new byte[8 * 5462 * 4], 8, 5462);

        var pack = OrthoBasePack.TryLoad(source)!;

        Assert.Equal((8, 5464, 5462), (pack.StorageWidth, pack.StorageHeight, pack.Height));
    }

    [Fact]
    public void Should_preserve_punch_through_mask_in_the_top_mip()
    {
        string source = CreateSource();
        byte[] rgba = [255, 0, 0, 255, 0, 0, 255, 0];
        var expected = new byte[8];
        Bc1Encoder.Encode(rgba, 2, 1, expected);

        OrthoBasePack.Bake(source, rgba, 2, 1);

        Assert.Equal(expected, OrthoBasePack.TryLoad(source)!.Chain[..8]);
    }

    [Fact]
    public void Should_reassemble_multiple_pages_into_a_contiguous_mip()
    {
        string source = CreateSource();
        const int width = 8192;
        const int height = 257;
        var rgba = new byte[width * height * 4];
        rgba[^1] = 255; // Distinguish the partial final strip from the first one.
        var expected = new byte[Bc1Encoder.EncodedSize(width, height)];
        Bc1Encoder.Encode(rgba, width, height, expected);

        OrthoBasePack.Bake(source, rgba, width, height);

        Assert.Equal(expected, OrthoBasePack.TryLoad(source)!.Chain[..expected.Length]);
    }

    [Fact]
    public void Should_filter_to_the_near_cap_with_the_partial_edge_intact()
    {
        string source = CreateSource();
        int width = OrthoDistanceTier.NearCapPx + 1;
        var rgba = new byte[width * 4];
        rgba[^1] = 255;
        var expected = new byte[8];
        Bc1Encoder.Encode(new byte[] { 0, 0, 0, 255 }, 1, 1, expected);

        OrthoBasePack.Bake(source, rgba, width, 1);
        OrthoBasePack pack = OrthoBasePack.TryLoad(source)!;

        Assert.Equal((width + 1) / 2, pack.Width);
        int lastBlock = Bc1Encoder.EncodedSize(pack.Width, 1) - expected.Length;
        Assert.Equal(expected, pack.Chain[lastBlock..(lastBlock + expected.Length)]);
    }

    [Fact]
    public void Should_probe_the_size_of_a_valid_sidecar_without_its_pixels()
    {
        string source = CreateSource();
        OrthoBasePack.Bake(source, new byte[10 * 7 * 4], 10, 7);
        OrthoBasePack pack = OrthoBasePack.TryLoad(source)!;

        OrthoBasePackInfo? info = OrthoBasePack.TryProbe(source);

        Assert.Equal(
            new OrthoBasePackInfo(source, 10, 7, pack.StorageWidth, pack.StorageHeight, pack.Chain.Length), info);
    }

    [Fact]
    public void Should_not_probe_a_missing_sidecar()
    {
        Assert.Null(OrthoBasePack.TryProbe(CreateSource()));
    }

    [Fact]
    public void Should_not_probe_a_truncated_sidecar()
    {
        string source = CreateSource();
        OrthoBasePack.Bake(source, new byte[10 * 7 * 4], 10, 7);
        string sidecar = OrthoBasePack.GetSidecarPath(source);
        File.WriteAllBytes(sidecar, File.ReadAllBytes(sidecar)[..^1]);

        Assert.Null(OrthoBasePack.TryProbe(source));
    }

    [Fact]
    public void Should_not_probe_a_sidecar_of_a_changed_source()
    {
        string source = CreateSource();
        OrthoBasePack.Bake(source, new byte[10 * 7 * 4], 10, 7);
        File.AppendAllText(source, "x");

        Assert.Null(OrthoBasePack.TryProbe(source));
    }

    [Fact]
    public void Should_reject_missing_sidecar()
    {
        string source = CreateSource();

        Assert.Null(OrthoBasePack.TryLoad(source));
    }

    [Fact]
    public void Should_reject_sidecar_after_source_changes()
    {
        string source = CreateSource();
        OrthoBasePack.Bake(source, [0, 0, 0, 255], 1, 1);

        File.SetLastWriteTimeUtc(source, File.GetLastWriteTimeUtc(source).AddHours(1));

        Assert.Null(OrthoBasePack.TryLoad(source));
    }

    [Theory]
    [InlineData(0)] // Header.
    [InlineData(33)] // First page's directory entry.
    [InlineData(-1)] // Payload.
    public void Should_reject_corrupt_sidecar(int offset)
    {
        string source = CreateSource();
        OrthoBasePack.Bake(source, new byte[9 * 5 * 4], 9, 5);
        string sidecar = OrthoBasePack.GetSidecarPath(source);
        byte[] bytes = File.ReadAllBytes(sidecar);

        bytes[offset < 0 ? bytes.Length + offset : offset] ^= 0x80;
        File.WriteAllBytes(sidecar, bytes);

        Assert.Null(OrthoBasePack.TryLoad(source));
    }

    [Fact]
    public void Should_reject_sidecar_with_trailing_bytes()
    {
        string source = CreateSource();
        OrthoBasePack.Bake(source, [0, 0, 0, 255], 1, 1);

        using (var stream = File.Open(OrthoBasePack.GetSidecarPath(source), FileMode.Append))
        {
            stream.WriteByte(0);
        }

        Assert.Null(OrthoBasePack.TryLoad(source));
    }

    [Fact]
    public void Should_replace_existing_sidecar_without_changing_source()
    {
        string source = CreateSource();
        OrthoBasePack.Bake(source, [0, 0, 0, 255], 1, 1);
        var rgba = new byte[] { 255, 0, 0, 255 };
        var expected = new byte[8];
        Bc1Encoder.Encode(rgba, 1, 1, expected);

        OrthoBasePack.Bake(source, rgba, 1, 1);

        Assert.Equal([.. expected, .. expected, .. expected], OrthoBasePack.TryLoad(source)!.Chain);
        Assert.Equal("unchanged", File.ReadAllText(source));
        Assert.Equal(2, Directory.GetFiles(_directory).Length);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string CreateSource()
    {
        string path = Path.Combine(_directory, "source.png");
        File.WriteAllText(path, "unchanged");
        return path;
    }
}
