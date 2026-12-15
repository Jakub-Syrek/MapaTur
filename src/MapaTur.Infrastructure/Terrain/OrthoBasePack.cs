using System.Security.Cryptography;

using MapaTur.Application.Terrain;

namespace MapaTur.Infrastructure.Terrain;

/// <summary>Versioned, GPU-ready BC1a base orthophoto sidecar for one source mosaic.</summary>
public sealed class OrthoBasePack
{
    private const uint Magic = 0x3150424F; // OBP1, little endian.
    private const int HeaderBytes = 32;
    private const int DigestBytes = 32;
    private const int EntryBytes = 2 * sizeof(int) + DigestBytes;
    private const int AlignedLayout = 1 << 30;

    public const int MaximumPageBytes = 1024 * 1024;

    private OrthoBasePack(int width, int height, byte[] chain)
    {
        Width = width;
        Height = height;
        Chain = chain;
    }

    public int Width { get; }
    public int Height { get; }
    public int StorageWidth => Align(Width);
    public int StorageHeight => Align(Height);

    private static int Align(int size) => (size + 3) & ~3;

    /// <summary>Top-row-first BC1a levels, largest first, tightly packed to 1×1.</summary>
    public byte[] Chain { get; }

    public static string GetSidecarPath(string sourcePath) => sourcePath + ".obp1";

    /// <summary>
    /// Reads the sidecar's header only: its size and whether it still belongs to the source. Null for a
    /// missing, stale or wrongly sized sidecar. The pixel pages are not read, so their digests are not
    /// checked here; <see cref="TryLoad"/> does that when the chain is needed.
    /// </summary>
    public static OrthoBasePackInfo? TryProbe(string sourcePath)
    {
        try
        {
            using var stream = File.Open(GetSidecarPath(sourcePath), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            if (stream.Length < HeaderBytes || reader.ReadUInt32() != Magic)
            {
                return null;
            }

            int width = reader.ReadInt32();
            int height = reader.ReadInt32();
            int count = reader.ReadInt32();
            long sourceBytes = reader.ReadInt64();
            long sourceTicks = reader.ReadInt64();
            if (!HasValidDimensions(width, height) || (count & AlignedLayout) == 0
                || !MatchesSource(sourcePath, sourceBytes, sourceTicks))
            {
                return null;
            }

            OrthoBaseLayout.Page[] pages = OrthoBaseLayout.GetPages(Align(width), Align(height));
            int chainBytes = pages[^1].End;
            return (count ^ AlignedLayout) == pages.Length
                && stream.Length == HeaderBytes + (pages.Length * EntryBytes) + chainBytes
                ? new OrthoBasePackInfo(sourcePath, width, height, Align(width), Align(height), chainBytes)
                : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Returns null for a missing, stale or invalid sidecar. The source PNG is never decoded here.</summary>
    public static OrthoBasePack? TryLoad(string sourcePath)
    {
        try
        {
            long sourceBytes;
            long sourceTicks;
            int width;
            int height;
            int count;
            using var stream = File.Open(GetSidecarPath(sourcePath), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using (var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                if (reader.ReadUInt32() != Magic)
                {
                    return null;
                }

                width = reader.ReadInt32();
                height = reader.ReadInt32();
                count = reader.ReadInt32();
                sourceBytes = reader.ReadInt64();
                sourceTicks = reader.ReadInt64();
            }

            if (!HasValidDimensions(width, height) || !MatchesSource(sourcePath, sourceBytes, sourceTicks))
            {
                return null;
            }

            if ((count & AlignedLayout) == 0) { return null; }
            byte[]? chain = ReadPages(stream, OrthoBaseLayout.GetPages(Align(width), Align(height)), count ^ AlignedLayout);
            return chain is not null && MatchesSource(sourcePath, sourceBytes, sourceTicks)
                ? new OrthoBasePack(width, height, chain)
                : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Bakes a straight-alpha RGBA8 source into an atomically published sidecar.</summary>
    public static void Bake(string sourcePath, byte[] rgba, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (rgba.Length % 4 != 0 || (long)width * height != rgba.Length / 4)
        {
            throw new ArgumentException("Expected tightly packed RGBA8 pixels.", nameof(rgba));
        }

        using FileStream source = File.Open(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        long sourceTicks = File.GetLastWriteTimeUtc(source.SafeFileHandle).Ticks;
        (byte[] pixels, width, height) = OrthoBaseMipBuilder.ResizeToNearCap(rgba, width, height);
        string destination = GetSidecarPath(sourcePath);
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            WritePack(temporary, source.Length, sourceTicks, pixels, width, height);
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static bool HasValidDimensions(int width, int height)
        => width is > 0 and <= OrthoDistanceTier.NearCapPx
            && height is > 0 and <= OrthoDistanceTier.NearCapPx;

    private static bool MatchesSource(string path, long length, long ticks)
    {
        var source = new FileInfo(path);
        return source.Exists && source.Length == length && source.LastWriteTimeUtc.Ticks == ticks;
    }

    private static byte[]? ReadPages(FileStream stream, OrthoBaseLayout.Page[] pages, int count)
    {
        int chainBytes = pages[^1].End;
        int directoryBytes = pages.Length * EntryBytes;
        int payloadStart = HeaderBytes + directoryBytes;
        if (count != pages.Length || stream.Length != payloadStart + chainBytes)
        {
            return null;
        }

        var directory = new byte[directoryBytes];
        stream.ReadExactly(directory);
        byte[] chain = GC.AllocateUninitializedArray<byte>(chainBytes);
        Span<byte> digest = stackalloc byte[DigestBytes];
        for (int i = 0; i < pages.Length; i++)
        {
            OrthoBaseLayout.Page page = pages[i];
            ReadOnlySpan<byte> entry = directory.AsSpan(i * EntryBytes, EntryBytes);
            if (System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(entry) != payloadStart + page.Offset
                || System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(entry[sizeof(int)..]) != page.Length)
            {
                return null;
            }

            Span<byte> payload = chain.AsSpan(page.Offset, page.Length);
            stream.ReadExactly(payload);
            SHA256.HashData(payload, digest);
            if (!digest.SequenceEqual(entry[(2 * sizeof(int))..]))
            {
                return null;
            }
        }

        return chain;
    }

    private static void WritePack(string path, long sourceBytes, long sourceTicks, byte[] rgba, int width, int height)
    {
        int storageWidth = Align(width);
        int storageHeight = Align(height);
        OrthoBaseLayout.Page[] pages = OrthoBaseLayout.GetPages(storageWidth, storageHeight);
        using var stream = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(stream);
        writer.Write(Magic);
        writer.Write(width);
        writer.Write(height);
        writer.Write(pages.Length | AlignedLayout);
        writer.Write(sourceBytes);
        writer.Write(sourceTicks);

        int payloadStart = HeaderBytes + (pages.Length * EntryBytes);
        stream.Position = payloadStart;
        byte[] aligned = OrthoBaseMipBuilder.ExtendEdges(rgba, width, height, storageWidth, storageHeight);
        byte[] hashes = WritePages(stream, pages, aligned, storageWidth, storageHeight);
        stream.Position = HeaderBytes;
        for (int i = 0; i < pages.Length; i++)
        {
            writer.Write(payloadStart + pages[i].Offset);
            writer.Write(pages[i].Length);
            writer.Write(hashes.AsSpan(i * DigestBytes, DigestBytes));
        }

        writer.Flush();
        stream.Flush(flushToDisk: true);
    }

    private static byte[] WritePages(FileStream stream, OrthoBaseLayout.Page[] pages, byte[] rgba, int width, int height)
    {
        var buffer = new byte[MaximumPageBytes];
        var hashes = new byte[pages.Length * DigestBytes];
        int mip = 0;
        for (int i = 0; i < pages.Length; i++)
        {
            OrthoBaseLayout.Page page = pages[i];
            if (page.Mip != mip)
            {
                (rgba, width, height) = OrthoBaseMipBuilder.NextMip(rgba, width, height);
                mip = page.Mip;
            }

            ReadOnlySpan<byte> pixels = rgba.AsSpan((page.Y * width) * 4, (page.Height * width) * 4);
            Span<byte> payload = buffer.AsSpan(0, page.Length);
            Bc1Encoder.Encode(pixels, width, page.Height, payload);
            stream.Write(payload);
            SHA256.HashData(payload, hashes.AsSpan(i * DigestBytes, DigestBytes));
        }

        return hashes;
    }
}