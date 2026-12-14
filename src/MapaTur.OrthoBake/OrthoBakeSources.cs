using System.Buffers.Binary;
using System.Security.Cryptography;

namespace MapaTur.OrthoBake;

internal static class OrthoBakeSources
{
    internal static Dictionary<(int Ti, int Tj), (string Path, ulong SrcHash)> Scan(
        string source, string? overlay = null)
    {
        var tiles = new Dictionary<(int, int), (string, ulong)>();
        foreach (var (key, path) in EnumerateTiles(source))
        {
            var file = new FileInfo(path);
            ulong hash = unchecked(((ulong)file.Length * 0x9E3779B97F4A7C15UL) ^ (ulong)file.LastWriteTimeUtc.Ticks);
            tiles.Add(key, (path, hash));
        }

        if (overlay is not null)
        {
            ApplyReplacements(tiles, overlay);
        }

        return tiles;
    }

    private static void ApplyReplacements(
        Dictionary<(int, int), (string Path, ulong SrcHash)> tiles, string overlay)
    {
        var seen = new HashSet<(int, int)>();
        foreach (var (key, path) in EnumerateTiles(overlay))
        {
            if (!tiles.TryGetValue(key, out var source) || !seen.Add(key))
            {
                throw new InvalidDataException($"Replacement must match exactly one existing source: {path}");
            }

            // Copies can inherit a timestamp and size. Fingerprint only the sparse replacements by content.
            using var stream = File.OpenRead(path);
            ulong hash = BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(stream));
            tiles[key] = (path, hash == source.SrcHash ? ~hash : hash);
        }

        if (seen.Count == 0)
        {
            throw new InvalidDataException($"No replacement tiles in {overlay}");
        }
    }

    private static IEnumerable<((int, int) Key, string Path)> EnumerateTiles(string root)
    {
        foreach (string column in Directory.EnumerateDirectories(root))
        {
            if (!int.TryParse(Path.GetFileName(column), out int ti)) { continue; }
            foreach (string file in Directory.EnumerateFiles(column, "*.webp"))
            {
                if (int.TryParse(Path.GetFileNameWithoutExtension(file), out int tj))
                {
                    yield return ((ti, tj), file);
                }
            }
        }
    }
}
