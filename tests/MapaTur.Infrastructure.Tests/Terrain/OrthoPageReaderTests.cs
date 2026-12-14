using MapaTur.Application.Terrain;
using MapaTur.Infrastructure.Terrain;

namespace MapaTur.Infrastructure.Tests.Terrain;

public sealed class OrthoPageReaderTests : IDisposable
{
    private const int TilePixels = 512;
    private readonly string directory = Directory.CreateTempSubdirectory("opk-page-reader-").FullName;

    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Theory]
    [InlineData(16, 16, 0, 0, false)]
    [InlineData(6, 8, 1, 1, true)]
    [InlineData(6, 8, -1, -1, true)]
    public void should_reconstruct_reference_mips_from_independent_uploads(
        int pitch, int coverage, int ci, int cj, bool sparse)
    {
        int cellPixels = coverage * TilePixels;
        if (sparse)
        {
            WritePack(coverage, 0, 0, [(6, 7)], 1, 0x11);
            WritePack(coverage, 0, 1, [(7, 0)], 2, 0x22);
            WritePack(coverage, 1, 0, [(0, 6)], 1, 0x33);
            WritePack(coverage, 1, 1, [(0, 0), (5, 5)], 2, 0x44);
            WritePack(coverage, -1, -1, [(2, 2), (7, 7)], 1, 0x55);
        }
        else
        {
            var pages = from x in Enumerable.Range(0, coverage)
                        from y in Enumerable.Range(0, coverage)
                        select (x, y);
            WritePack(coverage, 0, 0, pages, 2, 0x7F);
        }

        var expected = new byte[Bc1MipChain.ByteSize(cellPixels)];
        Assert.True(OrthoPageWindowAssembler.TryAssembleDet25Window(
            directory, ci, cj, pitch, coverage, coverage, expected, out _));
        var reader = new OrthoPageReader(directory, pitch, coverage, cacheBytes: 0);

        byte[] reconstructed = ReconstructCell(reader, ci, cj, cellPixels);

        Assert.True(expected.AsSpan().SequenceEqual(reconstructed));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_treat_invalid_pages_as_transparent_and_invalid_tail_as_absent(bool tail)
    {
        const int Coverage = 8;
        string path = WritePack(Coverage, 0, 0, [(0, 0)], 2, 0x77, zstd: 0);
        ushort pageId = tail ? OrthoPagePack.TailPageId : (ushort)0;
        long offset;
        using (OrthoPagePack pack = OrthoPagePack.Open(path, Coverage * TilePixels)!)
        {
            offset = pack.Entries.Single(entry => entry.PageId == pageId).Offset;
        }

        using (FileStream stream = File.OpenWrite(path))
        {
            stream.Position = offset;
            stream.WriteByte(0xFD);
        }

        var reader = new OrthoPageReader(directory, 6, Coverage, cacheBytes: 0);
        byte[]? upload = reader.Read(0, 0, tail ? -1 : 0);

        if (tail)
        {
            Assert.Null(upload);
        }
        else
        {
            Assert.NotNull(upload);
            Assert.All(Enumerable.Range(0, upload.Length / 8),
                block => Assert.Equal(0xFFFFFFFF00000000UL, BitConverter.ToUInt64(upload, block * 8)));
        }
    }

    [Fact]
    public void should_keep_recent_payloads_within_the_byte_budget()
    {
        const int RegionPixels = 1024;
        long regionBytes = Size(RegionPixels) + Size(RegionPixels / 2);
        var reader = new OrthoPageReader(directory, 6, 8, cacheBytes: 2 * regionBytes);
        byte[] first = reader.Read(0, 0, 0)!;
        byte[] second = reader.Read(0, 0, 1)!;

        Assert.Same(first, reader.Read(0, 0, 0));
        _ = reader.Read(0, 0, 2);

        Assert.Same(first, reader.Read(0, 0, 0));
        Assert.NotSame(second, reader.Read(0, 0, 1));
    }

    [Fact]
    public async Task should_share_cached_payload_across_concurrent_requests()
    {
        WritePack(8, 0, 0, [(0, 0)], 2, 0x77);
        var reader = new OrthoPageReader(directory, 6, 8, cacheBytes: 2 * 1024 * 1024);

        byte[][] payloads = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => reader.Read(0, 0, 0)!)));

        Assert.All(payloads, payload => Assert.Same(payloads[0], payload));
    }

    private static byte[] ReconstructCell(OrthoPageReader reader, int ci, int cj, int cellPixels)
    {
        int cellMip0Bytes = Size(cellPixels);
        int cellMip1Bytes = Size(cellPixels / 2);
        var reconstructed = new byte[Bc1MipChain.ByteSize(cellPixels)];
        byte[]? tail = reader.Read(ci, cj, -1);
        Assert.NotNull(tail);
        Assert.Equal(reconstructed.Length - cellMip0Bytes - cellMip1Bytes, tail.Length);
        tail.CopyTo(reconstructed, cellMip0Bytes + cellMip1Bytes);

        int regionPixels = cellPixels / 4;
        int regionMip0Bytes = Size(regionPixels);
        int regionMip1Bytes = Size(regionPixels / 2);
        for (int region = 0; region < 16; region++)
        {
            byte[]? payload = reader.Read(ci, cj, region);
            Assert.NotNull(payload);
            Assert.Equal(regionMip0Bytes + regionMip1Bytes, payload.Length);
            for (int mip = 0; mip < 2; mip++)
            {
                int blockRows = regionPixels >> (mip + 2);
                int rowBytes = blockRows * 8;
                int cellStride = rowBytes * 4;
                int srcStart = mip == 0 ? 0 : regionMip0Bytes;
                int dstStart = (mip == 0 ? 0 : cellMip0Bytes)
                    + (region / 4 * blockRows * cellStride) + (region % 4 * rowBytes);
                for (int row = 0; row < blockRows; row++)
                {
                    payload.AsSpan(srcStart + (row * rowBytes), rowBytes)
                        .CopyTo(reconstructed.AsSpan(dstStart + (row * cellStride), rowBytes));
                }
            }
        }

        return reconstructed;
    }

    private string WritePack(int coverage, int gi, int gj, IEnumerable<(int X, int Y)> present,
        byte firstTailLevel, byte seed, int zstd = 1)
    {
        int cellPixels = coverage * TilePixels;
        byte[] tail = new byte[Bc1MipChain.ByteSize(cellPixels >> firstTailLevel)];
        int offset = 0;
        for (int size = cellPixels >> firstTailLevel, level = firstTailLevel; size >= 1; size /= 2, level++)
        {
            int mipBytes = Size(size);
            for (int block = 0; block < mipBytes / 8; block++)
            {
                tail.AsSpan(offset + (block * 8), 8).Fill((byte)(seed + level + block));
            }

            offset += mipBytes;
        }

        var pages = new List<OrthoPagePack.PageData> { new(OrthoPagePack.TailPageId, firstTailLevel, tail, 0) };
        int mip0Bytes = Size(TilePixels);
        int mip1Bytes = Size(TilePixels / 2);
        foreach ((int x, int y) in present)
        {
            byte[] payload = new byte[mip0Bytes + mip1Bytes];
            byte tile = (byte)((x * coverage) + y + seed);
            payload.AsSpan(0, mip0Bytes).Fill(tile);
            payload.AsSpan(mip0Bytes, mip1Bytes).Fill((byte)(tile + 100));
            pages.Add(new OrthoPagePack.PageData((ushort)((x * coverage) + y), 0, payload, 0));
        }

        string path = Path.Combine(directory, $"{gi}_{gj}.opk");
        OrthoPagePack.Write(path, cellPixels, pages, zstd);
        return path;
    }

    private static int Size(int pixels) => Bc1Encoder.EncodedSize(pixels, pixels);
}