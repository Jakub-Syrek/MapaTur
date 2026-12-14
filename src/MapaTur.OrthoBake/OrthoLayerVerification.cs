using MapaTur.Application.Terrain;

namespace MapaTur.OrthoBake;

internal static class OrthoLayerVerification
{
    internal readonly record struct Counts(int Packs, long Ok, long Bad, long LayoutBad, long Duplicates, int Orphans)
    {
        internal bool Passed => Bad == 0 && LayoutBad == 0 && Duplicates == 0 && Orphans == 0;
    }

    internal static Counts Check(string directory, int workers)
    {
        var index = OrthoPackIndex.Load(Path.Combine(directory, "index.bin"))
            ?? throw new InvalidDataException("Nie można wczytać index.bin");
        var keys = new HashSet<(int, int)>();
        foreach (var cell in index.Cells)
        {
            if (!keys.Add((cell.Ci, cell.Cj)))
            {
                throw new InvalidDataException($"Powtórzony klucz indeksu ({cell.Ci},{cell.Cj})");
            }
        }

        long ok = 0, bad = 0, layoutBad = 0, duplicates = 0;
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(workers, 1, 16) };
        Parallel.ForEach(index.Cells, options, cell =>
        {
            string path = Path.Combine(directory, $"{cell.Ci}_{cell.Cj}.opk");
            using var pack = OrthoPagePack.Open(path, cell.CellPx);
            if (pack is null || pack.PageCount != cell.PageCount)
            {
                Console.Error.WriteLine($"[verify-full] Nie można otworzyć pakietu lub zła liczba stron: {path}");
                Interlocked.Increment(ref layoutBad);
                return;
            }

            var counts = CheckPack(path, pack);
            Interlocked.Add(ref ok, counts.Ok);
            Interlocked.Add(ref bad, counts.Bad);
            Interlocked.Add(ref layoutBad, counts.LayoutBad);
            Interlocked.Add(ref duplicates, counts.Duplicates);
        });

        int orphans = Directory.EnumerateFiles(directory, "*.opk").Count() - index.Cells.Count;
        return new Counts(index.Cells.Count, ok, bad, layoutBad, duplicates, orphans);
    }

    private static Counts CheckPack(string path, OrthoPagePack pack)
    {
        long fileLen = new FileInfo(path).Length;
        const int headerBytes = 32, tocEntryBytes = 32;
        long firstPayload = headerBytes + ((long)pack.PageCount * tocEntryBytes);
        var ids = new HashSet<ushort>();
        var regions = new List<(long Start, long End)>();
        int ok = 0, bad = 0, layoutBad = 0, duplicates = 0;
        foreach (var entry in pack.Entries)
        {
            if (!ids.Add(entry.PageId)) { duplicates++; }
            long len = entry.ZstdBytes > 0 ? entry.ZstdBytes : entry.RawBytes;
            if (entry.Offset < firstPayload || entry.Offset > fileLen - len || entry.RawBytes <= 0 || entry.ZstdBytes < 0)
            {
                layoutBad++;
                continue;
            }

            regions.Add((entry.Offset, entry.Offset + len));
            if (pack.TryReadPage(entry.PageId, out _)) { ok++; }
            else
            {
                bad++;
                Console.Error.WriteLine($"[verify-full] BAD strona {entry.PageId} w {path}");
            }
        }

        regions.Sort();
        for (int i = 1; i < regions.Count; i++)
        {
            if (regions[i].Start < regions[i - 1].End) { layoutBad++; }
        }

        return new Counts(1, ok, bad, layoutBad, duplicates, 0);
    }
}
