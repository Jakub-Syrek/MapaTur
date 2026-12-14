using System.Runtime.InteropServices;

namespace MapaTur.Application.Terrain;

public static class Bc1TransparentFill
{
    private static readonly byte[] TransparentBlock = { 0, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF };
    private static readonly ulong TransparentBlockValue = BitConverter.ToUInt64(TransparentBlock);

    public static void Fill(byte[] destination, int offset, int length)
    {
        Span<ulong> blocks = MemoryMarshal.Cast<byte, ulong>(destination.AsSpan(offset, length));
        blocks.Fill(TransparentBlockValue);
    }
}