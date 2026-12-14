using System.Buffers;

using MapaTur.Application.Terrain;

namespace MapaTur.Infrastructure.Terrain;

/// <summary>Reads upload-sized BC1 payloads from prebaked orthophoto packs on a streaming worker.</summary>
public sealed class OrthoPageReader
{
    private const int TilePixels = 512;
    private const int RegionsPerSide = 4;
    private const int TailRegion = -1;
    private static readonly int PageMip0Bytes = LevelBytes(TilePixels);
    private static readonly int PageBytes = PageMip0Bytes + LevelBytes(TilePixels / 2);

    private readonly string directory;
    private readonly int pitchTiles;
    private readonly int coverageTiles;
    private readonly int cellPixels;
    private readonly int regionTiles;
    private readonly int regionMip0Bytes;
    private readonly int regionBytes;
    private readonly int tailBytes;
    private readonly int legacyTailPrefix;
    private readonly ByteBudgetLruCache<ReadKey> cache;

    public OrthoPageReader(string directory, int pitchTiles, int coverageTiles, long cacheBytes)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pitchTiles);
        ArgumentOutOfRangeException.ThrowIfNegative(cacheBytes);
        if (coverageTiles is not (8 or 16))
        {
            throw new ArgumentOutOfRangeException(nameof(coverageTiles));
        }

        this.directory = directory;
        this.pitchTiles = pitchTiles;
        this.coverageTiles = coverageTiles;
        cache = new ByteBudgetLruCache<ReadKey>(cacheBytes);
        cellPixels = coverageTiles * TilePixels;
        regionTiles = coverageTiles / RegionsPerSide;
        int regionPixels = regionTiles * TilePixels;
        regionMip0Bytes = LevelBytes(regionPixels);
        regionBytes = regionMip0Bytes + LevelBytes(regionPixels / 2);
        tailBytes = Bc1MipChain.ByteSize(cellPixels / 4);
        legacyTailPrefix = LevelBytes(cellPixels / 2);
    }

    /// <summary>
    /// Reads the packed L2 through 1×1 chain for region -1, or L0 followed by L1 for a region in
    /// the row-major 4×4 grid. Missing fine pages become transparent. A missing or invalid tail
    /// returns null when no overlapping group supplies one. Callers must treat the array as read-only.
    /// </summary>
    public byte[]? Read(int ci, int cj, int region)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(region, TailRegion);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(region, RegionsPerSide * RegionsPerSide);
        var key = new ReadKey(ci, cj, region);
        if (cache.TryGet(key) is { } hit)
        {
            return hit;
        }

        int x = checked(ci * pitchTiles);
        int y = checked(cj * pitchTiles);
        byte[]? payload = region == TailRegion
            ? ReadTail(new TileWindow(x, y, coverageTiles))
            : ReadFine(new TileWindow(
                checked(x + ((region % RegionsPerSide) * regionTiles)),
                checked(y + ((region / RegionsPerSide) * regionTiles)),
                regionTiles));
        return payload is null ? null : cache.Add(key, payload);
    }

    private byte[] ReadFine(TileWindow window)
    {
        byte[] destination = TransparentPayload(regionBytes);
        byte[] page = MeshBufferPool.Shared.RentBytes(PageBytes);
        byte[] scratch = MeshBufferPool.Shared.RentBytes(PageBytes);
        try
        {
            foreach ((int gx, int gy, CopyRegion slice) in window.PackSlices(coverageTiles))
            {
                using OrthoPagePack? pack = OpenPack(gx, gy);
                if (pack is not null)
                {
                    ReadFinePages(pack, slice, page, scratch, destination);
                }
            }

            return destination;
        }
        finally
        {
            MeshBufferPool.Shared.Return(page);
            MeshBufferPool.Shared.Return(scratch);
        }
    }

    private void ReadFinePages(OrthoPagePack pack, CopyRegion slice, byte[] page, byte[] scratch, byte[] destination)
    {
        int regionPixels = regionTiles * TilePixels;
        foreach (OrthoPagePack.Entry entry in pack.Entries)
        {
            int lx = entry.PageId / coverageTiles;
            int ly = entry.PageId % coverageTiles;
            if (!slice.Contains(lx, ly) || entry.Level != 0 || !HasExpectedLength(entry, PageBytes)
                || !pack.TryReadPageInto(entry.PageId, page, scratch, out int length) || length != PageBytes)
            {
                continue;
            }

            var tile = new CopyRegion(0, 0,
                slice.DestX + lx - slice.SourceX, slice.DestY + ly - slice.SourceY, 1, 1);
            BlitRows(page, destination, TilePixels, regionPixels, tile, TilePixels);
            BlitRows(page.AsSpan(PageMip0Bytes), destination.AsSpan(regionMip0Bytes),
                TilePixels / 2, regionPixels / 2, tile, TilePixels / 2);
        }
    }

    private byte[]? ReadTail(TileWindow window)
    {
        byte[]? destination = null;
        int dominantX = FloorDiv(checked(window.X + (coverageTiles / 2)), coverageTiles);
        int dominantY = FloorDiv(checked(window.Y + (coverageTiles / 2)), coverageTiles);
        foreach ((int gx, int gy, CopyRegion slice) in window.PackSlices(coverageTiles))
        {
            using OrthoPagePack? pack = OpenPack(gx, gy);
            if (pack is null || !TryGetTailEntry(pack, out OrthoPagePack.Entry entry))
            {
                continue;
            }

            if (slice.Width == coverageTiles && slice.Height == coverageTiles && entry.Level == 2)
            {
                var payload = GC.AllocateUninitializedArray<byte>(tailBytes);
                return ReadTailPage(pack, entry, payload) ? payload : null;
            }

            byte[] tail = ArrayPool<byte>.Shared.Rent(entry.RawBytes);
            try
            {
                if (ReadTailPage(pack, entry, tail))
                {
                    ReadOnlySpan<byte> compactTail = tail.AsSpan(entry.RawBytes - tailBytes, tailBytes);
                    destination ??= TransparentPayload(tailBytes);
                    BlitTail(compactTail, destination, slice, gx == dominantX && gy == dominantY);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(tail);
            }
        }

        return destination;
    }

    private bool TryGetTailEntry(OrthoPagePack pack, out OrthoPagePack.Entry tail)
    {
        foreach (OrthoPagePack.Entry entry in pack.Entries)
        {
            if (entry.PageId != OrthoPagePack.TailPageId)
            {
                continue;
            }

            tail = entry;
            int expected = tailBytes + (entry.Level == 1 ? legacyTailPrefix : 0);
            return entry.Level is 1 or 2 && HasExpectedLength(entry, expected);
        }

        tail = default;
        return false;
    }

    private static bool ReadTailPage(OrthoPagePack pack, OrthoPagePack.Entry entry, byte[] payload)
    {
        byte[]? scratch = entry.ZstdBytes > 0 ? ArrayPool<byte>.Shared.Rent(entry.ZstdBytes) : null;
        try
        {
            return pack.TryReadPageInto(entry.PageId, payload, scratch, out int length) && length == entry.RawBytes;
        }
        finally
        {
            if (scratch is not null)
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }
    }

    private void BlitTail(ReadOnlySpan<byte> source, byte[] destination, CopyRegion slice, bool dominant)
    {
        int offset = 0;
        int tilePixels = TilePixels / 4;
        for (int pixels = cellPixels / 4; pixels > 0; pixels /= 2, tilePixels /= 2)
        {
            int bytes = LevelBytes(pixels);
            ReadOnlySpan<byte> sourceLevel = source.Slice(offset, bytes);
            Span<byte> destLevel = destination.AsSpan(offset, bytes);
            if (slice.IsBlockAligned(tilePixels))
            {
                BlitRows(sourceLevel, destLevel, pixels, pixels, slice, tilePixels);
            }
            else if (dominant)
            {
                // At the coarsest mips an overlapping tile window can bisect a BC1 block.
                // Use the center group's whole mip, matching the full-cell assembler.
                sourceLevel.CopyTo(destLevel);
            }

            offset += bytes;
        }
    }

    private static void BlitRows(ReadOnlySpan<byte> source, Span<byte> dest, int sourcePixels, int destPixels,
        CopyRegion slice, int tilePixels)
    {
        const int BlockBytes = 8;
        int sourceStride = sourcePixels / 4 * BlockBytes;
        int destStride = destPixels / 4 * BlockBytes;
        int sourceOffset = (slice.SourceY * tilePixels / 4 * sourceStride)
            + (slice.SourceX * tilePixels / 4 * BlockBytes);
        int destOffset = (slice.DestY * tilePixels / 4 * destStride) + (slice.DestX * tilePixels / 4 * BlockBytes);
        int rowBytes = slice.Width * tilePixels / 4 * BlockBytes;
        int rows = slice.Height * tilePixels / 4;
        for (int row = 0; row < rows; row++)
        {
            source.Slice(sourceOffset, rowBytes).CopyTo(dest.Slice(destOffset, rowBytes));
            sourceOffset += sourceStride;
            destOffset += destStride;
        }
    }

    private OrthoPagePack? OpenPack(int x, int y) =>
        OrthoPagePack.Open(Path.Combine(directory, $"{x}_{y}.opk"), cellPixels);

    private static bool HasExpectedLength(OrthoPagePack.Entry entry, int bytes) =>
        entry.RawBytes == bytes && entry.ZstdBytes >= 0 && entry.ZstdBytes <= bytes;

    private static byte[] TransparentPayload(int bytes)
    {
        byte[] payload = GC.AllocateUninitializedArray<byte>(bytes);
        Bc1TransparentFill.Fill(payload, 0, bytes);
        return payload;
    }

    private static int LevelBytes(int pixels) => Bc1Encoder.EncodedSize(pixels, pixels);

    private static int FloorDiv(int value, int divisor) => (int)Math.Floor((double)value / divisor);

    private readonly record struct ReadKey(int Ci, int Cj, int Region);

    private readonly record struct CopyRegion(int SourceX, int SourceY, int DestX, int DestY, int Width, int Height)
    {
        public bool Contains(int x, int y) =>
            x >= SourceX && x - SourceX < Width && y >= SourceY && y - SourceY < Height;

        public bool IsBlockAligned(int tilePixels) =>
            tilePixels > 0 && (((SourceX | SourceY | DestX | DestY | Width | Height) * tilePixels) % 4) == 0;
    }

    private readonly record struct TileWindow(int X, int Y, int Size)
    {
        public IEnumerable<(int X, int Y, CopyRegion Slice)> PackSlices(int groupTiles)
        {
            int endX = checked(X + Size);
            int endY = checked(Y + Size);
            int lastX = FloorDiv(endX - 1, groupTiles);
            int lastY = FloorDiv(endY - 1, groupTiles);
            for (int gx = FloorDiv(X, groupTiles); gx <= lastX; gx++)
            {
                for (int gy = FloorDiv(Y, groupTiles); gy <= lastY; gy++)
                {
                    int originX = gx * groupTiles;
                    int originY = gy * groupTiles;
                    int fromX = Math.Max(X, originX);
                    int fromY = Math.Max(Y, originY);
                    yield return (gx, gy, new CopyRegion(
                        fromX - originX, fromY - originY, fromX - X, fromY - Y,
                        Math.Min(endX - originX, groupTiles) - (fromX - originX),
                        Math.Min(endY - originY, groupTiles) - (fromY - originY)));
                }
            }
        }
    }
}