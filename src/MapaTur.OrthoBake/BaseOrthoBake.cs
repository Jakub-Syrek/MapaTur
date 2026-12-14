using System.Diagnostics;

using MapaTur.Infrastructure.Terrain;

using SkiaSharp;

internal static class BaseOrthoBake
{
    internal static int Run(string? directory, string? pattern, bool verifyOnly)
    {
        pattern ??= "tatry-ortho-r*-c*.png";
        if (!Directory.Exists(directory)
            || Path.GetFileName(pattern) != pattern
            || !pattern.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("Usage: --base <PNG directory> [--pattern <*.png glob>] [--verify-base]");
            return 2;
        }

        string[] sources = Directory.EnumerateFiles(directory, pattern)
            .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (sources.Length == 0)
        {
            Console.Error.WriteLine($"[base] No source mosaics match {pattern}.");
            return 1;
        }

        var sw = Stopwatch.StartNew();
        int failures = 0;
        foreach (string source in sources)
        {
            if (!ProcessSource(source, verifyOnly))
            {
                failures++;
            }
        }

        Console.WriteLine($"[base] valid={sources.Length - failures}/{sources.Length} time={sw.Elapsed.TotalSeconds:F1}s");
        return failures == 0 ? 0 : 1;
    }

    private static bool ProcessSource(string source, bool verifyOnly)
    {
        string name = Path.GetFileName(source);
        try
        {
            using FileStream guard = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read);
            OrthoBasePack? pack = OrthoBasePack.TryLoad(source);
            if (pack is not null)
            {
                Console.WriteLine($"[base] OK {name} {pack.Width}x{pack.Height}, {pack.Chain.Length} B");
                return true;
            }

            if (!verifyOnly)
            {
                BakeSource(source);
                pack = OrthoBasePack.TryLoad(source);
                if (pack is not null)
                {
                    Console.WriteLine($"[base] Wrote {name} {pack.Width}x{pack.Height}, {pack.Chain.Length} B");
                    return true;
                }
            }

            Console.Error.WriteLine($"[base] {name}: no valid BC1a pack.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[base] {name}: {ex.Message}");
        }

        return false;
    }

    private static void BakeSource(string path)
    {
        using var codec = SKCodec.Create(path);
        if (codec is null || codec.EncodedFormat != SKEncodedImageFormat.Png)
        {
            throw new InvalidDataException("Cannot read the PNG image.");
        }

        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap(info);
        if (codec.GetPixels(info, bitmap.GetPixels()) != SKCodecResult.Success)
        {
            throw new InvalidDataException("Cannot decode the PNG image to RGBA8.");
        }

        OrthoBasePack.Bake(path, bitmap.Bytes, info.Width, info.Height);
    }
}