using MapaTur.Application.Terrain;

namespace MapaTur.Infrastructure.Terrain;

internal static class OrthoBaseMipBuilder
{
    // ANGLE/D3D11 requires the top BC1 image to be block aligned. Repeat edge texels
    // before generating any mip, keeping the source rectangle at its original origin.
    internal static byte[] ExtendEdges(byte[] rgba, int width, int height, int storageWidth, int storageHeight)
    {
        if (width == storageWidth && height == storageHeight) { return rgba; }
        byte[] output = GC.AllocateUninitializedArray<byte>(storageWidth * storageHeight * 4);
        for (int y = 0; y < storageHeight; y++)
        {
            var source = rgba.AsSpan(Math.Min(y, height - 1) * width * 4, width * 4);
            var row = output.AsSpan(y * storageWidth * 4, storageWidth * 4);
            source.CopyTo(row);
            for (int x = width; x < storageWidth; x++)
            {
                source[^4..].CopyTo(row[(x * 4)..]);
            }
        }

        return output;
    }

    internal static (byte[] Rgba, int Width, int Height) ResizeToNearCap(byte[] rgba, int width, int height)
    {
        int cap = OrthoDistanceTier.NearCapPx;
        if (OrthoCellDownsampler.DownscaleFactor(width, height, cap) == 1)
        {
            return (rgba, width, height);
        }

        // The shared box downsampler takes independent channels. Filter premultiplied colours so RGB
        // under transparent texels cannot bleed into a visible boundary, then return to straight alpha.
        byte[] premultiplied = new byte[rgba.Length];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            int alpha = rgba[i + 3];
            premultiplied[i] = (byte)(((rgba[i] * alpha) + 127) / 255);
            premultiplied[i + 1] = (byte)(((rgba[i + 1] * alpha) + 127) / 255);
            premultiplied[i + 2] = (byte)(((rgba[i + 2] * alpha) + 127) / 255);
            premultiplied[i + 3] = (byte)alpha;
        }

        (byte[] resized, width, height) = OrthoCellDownsampler.Downsample(premultiplied, width, height, cap);
        Unpremultiply(resized);
        return (resized, width, height);
    }

    internal static (byte[] Rgba, int Width, int Height) NextMip(byte[] rgba, int width, int height)
    {
        int w = Math.Max(1, width >> 1);
        int h = Math.Max(1, height >> 1);
        var next = new byte[w * h * 4];
        var horizontal = new FilterAxis(width, w);
        var vertical = new FilterAxis(height, h);
        for (int y = 0; y < h; y++)
        {
            FilterSpan rows = vertical.At(y);
            for (int x = 0; x < w; x++)
            {
                FilterSpan cols = horizontal.At(x);
                WriteTexel(rgba, width, rows, cols, next.AsSpan(((y * w) + x) * 4, 4));
            }
        }

        return (next, w, h);
    }

    private static void Unpremultiply(byte[] rgba)
    {
        for (int i = 0; i < rgba.Length; i += 4)
        {
            int alpha = rgba[i + 3];
            if (alpha != 0)
            {
                rgba[i] = (byte)(((rgba[i] * 255) + (alpha / 2)) / alpha);
                rgba[i + 1] = (byte)(((rgba[i + 1] * 255) + (alpha / 2)) / alpha);
                rgba[i + 2] = (byte)(((rgba[i + 2] * 255) + (alpha / 2)) / alpha);
            }
        }
    }

    private static void WriteTexel(byte[] rgba, int width, FilterSpan rows, FilterSpan cols, Span<byte> destination)
    {
        long alpha = 0, red = 0, green = 0, blue = 0;
        for (int y = rows.First; y <= rows.Last; y++)
        {
            int rowWeight = rows.Overlap(y);
            for (int x = cols.First; x <= cols.Last; x++)
            {
                int index = ((y * width) + x) * 4;
                long coverage = (long)rowWeight * cols.Overlap(x) * rgba[index + 3];
                alpha += coverage;
                red += rgba[index] * coverage;
                green += rgba[index + 1] * coverage;
                blue += rgba[index + 2] * coverage;
            }
        }

        if (alpha > 0)
        {
            destination[0] = RoundAverage(red, alpha);
            destination[1] = RoundAverage(green, alpha);
            destination[2] = RoundAverage(blue, alpha);
        }

        destination[3] = RoundAverage(alpha, (long)rows.Length * cols.Length);
    }

    private static byte RoundAverage(long sum, long weight) => (byte)((sum + (weight / 2)) / weight);

    // Measure coverage on an integer grid. For an odd dimension the fractional source
    // texel at each boundary contributes to both children, including the final edge.
    private readonly record struct FilterAxis(int SourceSize, int DestinationSize)
    {
        internal FilterSpan At(int pixel)
            => new(pixel * SourceSize, (pixel + 1) * SourceSize, DestinationSize);
    }

    private readonly record struct FilterSpan(int Begin, int End, int Unit)
    {
        internal int First => Begin / Unit;
        internal int Last => (End - 1) / Unit;
        internal int Length => End - Begin;

        internal int Overlap(int pixel)
            => Math.Min(End, (pixel + 1) * Unit) - Math.Max(Begin, pixel * Unit);
    }
}