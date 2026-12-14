using MapaTur.Application.Terrain;

namespace MapaTur.Infrastructure.Terrain;

internal static class OrthoBaseLayout
{
    internal readonly record struct Page(int Mip, int Y, int Height, int Offset, int Length)
    {
        internal int End => Offset + Length;
    }

    internal static Page[] GetPages(int width, int height)
    {
        var pages = new List<Page>();
        int offset = 0;
        int levels = System.Numerics.BitOperations.Log2((uint)Math.Max(width, height)) + 1;
        for (int mip = 0; mip < levels; mip++)
        {
            int w = Math.Max(1, width >> mip);
            int h = Math.Max(1, height >> mip);
            int rowsPerPage = (OrthoBasePack.MaximumPageBytes / Bc1Encoder.EncodedSize(w, 4)) * 4;
            for (int y = 0; y < h; y += rowsPerPage)
            {
                int pageHeight = Math.Min(h - y, rowsPerPage);
                int bytes = Bc1Encoder.EncodedSize(w, pageHeight);
                pages.Add(new Page(mip, y, pageHeight, offset, bytes));
                offset += bytes;
            }
        }

        return pages.ToArray();
    }
}