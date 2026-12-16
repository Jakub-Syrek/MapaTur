using System.Diagnostics;
using System.Numerics;

using MapaTur.Application.Terrain;
using MapaTur.Infrastructure.Terrain;

using Serilog;

using Silk.NET.OpenGLES;

namespace MapaTur.App.Services;

internal sealed unsafe partial class Terrain3DGlRenderer
{
    // One bounded queue includes completed work awaiting GL. Only the GL thread mutates
    // slot ownership. Workers only capture immutable grid coordinates and the reader.
    // Region -1 = tail, 0..15 = mips 0/1 of one region, FullTailRegion = the tail copied into a full slot (tail mode).
    private sealed record PageJob(DetailCellGpu Cell, int Region, bool Fine, Task<byte[]?> Result, int Generation = 0);
    private readonly record struct PageRequest(DetailCellGpu Cell, int Region, bool Fine);
    private const int FullTailRegion = -2;

    private readonly List<PageJob> pageJobs = new();
    private readonly PriorityQueue<PageRequest, double> pageRequests = new();
    private readonly OrthoFrameBudget frameUploads = new(OrthoUploadBudgetMsPerFrame);
    private readonly int maxPageJobs = Math.Clamp(Environment.ProcessorCount / 2, 2, 12);
    private OrthoPageReader? fineReader;
    private OrthoPageReader? coarseReader;
    private int fineCapacity = Det05HardCapCells;
    private int coarseCapacity = Det25HardCapCells;
    private long geometryBytes;
    private float focalPixels;
    private bool capacitiesSet;
    private TwoLevelDetailResidencyPolicy? limitedPlanner;
    private (int, int) plannerLimits;
    private OrthoPackIndex? oneMetreIndex;
    private long plannedBaseBytes;
    private long uploadedRegions;
    private long uploadedTails;
    private long uploadErrors;

    // Profiling (2026-12-14): upload cost per call, split 5 cm/25 cm x region/tail, reset on each log line.
    private readonly double[] pageUploadMs = new double[4];
    private readonly double[] pageUploadMax = new double[4];
    private readonly long[] pageUploadCount = new long[4];

    private string PageUploadTimingSummary()
    {
        string[] names = { "5cm-region", "5cm-tail", "25cm-region", "25cm-tail" };
        var parts = new List<string>(4);
        for (int i = 0; i < 4; i++)
        {
            if (pageUploadCount[i] == 0) { continue; }
            parts.Add($"{names[i]} n={pageUploadCount[i]} avg={pageUploadMs[i] / pageUploadCount[i]:F1} max={pageUploadMax[i]:F0}");
            pageUploadMs[i] = pageUploadMax[i] = 0;
            pageUploadCount[i] = 0;
        }

        return string.Join("; ", parts);
    }

    private static long CacheAllowance => Math.Clamp(
        GC.GetGCMemoryInfo().TotalAvailableMemoryBytes * 3 / 100, 0, 2L << 30);

    // Page streaming is the desktop path (accepted 2026-12-14: fixed-pose comparison against full cells,
    // 0.00-0.07% pixels changed). Other platforms keep full-cell streaming.
    private readonly bool usePages = OperatingSystem.IsWindows();

    // Profiling A/B (2026-12-14): page uploads straight from the immutable worker buffer instead of a PBO slot.
    private static readonly bool PageUploadFromClient =
        Environment.GetEnvironmentVariable("MAPATUR_PAGE_UPLOAD") == "client";

    // Profiling A/B (2026-12-14): cap the 5 cm slot count to separate VRAM pressure from upload work.
    private static readonly int? Det05SlotOverride =
        int.TryParse(Environment.GetEnvironmentVariable("MAPATUR_DET05_SLOTS"), out int slots) ? slots : null;

    // The BC1 sidecar base is the desktop default (owner's verdict 2026-12-15): the RGBA base kept eight
    // 179 MB masters in memory. A region without a complete sidecar set still falls back to its PNG set.
    public bool UsePackedBase { get; set; } = OperatingSystem.IsWindows();
    public bool PackedBaseFailed { get; set; }

    private void ResetDetailSlots(GL g, bool lostContext)
    {
        // Workers do not own any GL resources. Ignore stale results, even if a key and
        // a slot are reused immediately after a context recreation or an A/B switch.
        pageJobs.Clear();
        pageRequests.Clear();
        foreach (var cell in det05Cells.Values)
        {
            DisposeDet05Cell(g, cell);
        }

        foreach (var cell in det25Cells.Values)
        {
            if (lostContext)
            {
                cell.Texture = cell.StagingTexture = 0;
            }

            DisposeDet25Cell(g, cell);
        }

        if (!lostContext)
        {
            foreach (uint texture in new[] { det05ArrayTexture, det05ArrayTextureB, det05ArrayTextureC, det25ArrayTexture })
            {
                if (texture != 0) { GlTrack.DeleteTexture(g, texture); }
            }
        }

        det05Cells.Clear();
        det25Cells.Clear();
        det05UploadQueue.Clear();
        det25UploadQueue.Clear();
        det05ArrayTexture = det05ArrayTextureB = det05ArrayTextureC = det25ArrayTexture = 0;
        det05ArrayUniformsTick = det25ArrUniformsTick = -1;
        det05FreeLayers.Clear();
        det05FullFreeLayers.Clear();
        det05TailMode = false;
        det25ArrFreeLayers.Clear();
        det05ResidentBytes = det25ResidentBytes = 0;
        det05ReadInFlight = det25ReadInFlight = 0;
        fineCapacity = Det05HardCapCells;
        coarseCapacity = Det25HardCapCells;
        capacitiesSet = false;
        limitedPlanner = null;
        lastTerrainMvpValid = false;
        fineReader = coarseReader = null;
        if (!lostContext)
        {
            g.Uniform1(useDet05ArrLocation, 0);
            g.Uniform1(useDet25ArrLoc, 0);
        }
    }

    private long DetailAllowance(long baseBytes)
    {
        int slices = det1mGrid?.Cells.Count ?? (Det1mPackDir is null ? 0 : oneMetreIndex?.Cells.Count ?? 0);
        long oneMetre = (long)slices * Bc1MipChain.ByteSize(4096);
        baseBytes = Math.Max(baseBytes, plannedBaseBytes);
        long transfer = UploadPboRingDepth * (long)OrthoUploadBytesPerChunk;
        long other = geometryBytes + tilePool.FreeBytes + linePool.FreeBytes + orthoTexPool.FreeBytes;
        var memory = new OrthoMemoryPlan(DedicatedBytes, baseBytes, oneMetre, transfer, other);
        return memory.AvailableForDetail;
    }

    private void PlanArrayStorage(long available)
    {
        if (capacitiesSet) { return; }
        // Split the high-resolution pool into equally sized slices. Smaller cards actually
        // allocate the selected capacity instead of allocating 192 and displaying fewer.
        (fineCapacity, coarseCapacity) = OrthoStreamPolicy.Slots(
            available, Det05HardCapCells, Det25HardCapCells, Det05ArraySliceLayers);
        if (Det05SlotOverride is int cap && cap >= 0)
        {
            fineCapacity = Math.Min(fineCapacity, cap);
        }

        capacitiesSet = true;
        Log.Information("[OrthoPages] slots 5cm={Fine} 25cm={Coarse}, available={Free} MiB, cache={Cache} MiB, jobs={Jobs}",
            fineCapacity, coarseCapacity, available >> 20, CacheAllowance >> 20, maxPageJobs);
    }

    private TwoLevelDetailResidencyPolicy PagePlanner(TwoLevelDetailResidencyPolicy planner)
    {
        if (limitedPlanner is null || plannerLimits != (fineCapacity, coarseCapacity))
        {
            limitedPlanner = planner.WithLimits(fineCapacity, coarseCapacity);
            plannerLimits = (fineCapacity, coarseCapacity);
        }

        return limitedPlanner;
    }

    private void StreamPages(GL g, IReadOnlyList<int> fine, IReadOnlyList<int> coarse, Vector3 camera)
    {
        pageRequests.Clear();
        if (det25Grid is not null && coarseCapacity > 0 && !killLayers.Contains("det25arr"))
        {
            coarseReader ??= new OrthoPageReader(Det25OpkDir!, det25Grid.PitchTiles, det25Grid.CoverageTiles, CacheAllowance / 4);
            TrackRequests(coarse, false);
        }

        if (det05Grid is not null && fineCapacity > 0 && !killLayers.Contains("det05arr") && Det05OpkReady())
        {
            fineReader ??= new OrthoPageReader(Det05OpkDir!, det05Grid.PitchTiles, det05Grid.CoverageTiles, CacheAllowance * 3 / 4);
            TrackRequests(fine, true);
        }

        DrainPages(g);
        // Rank every frame, even with a saturated job list: ranking refreshes which full-slot holders are in
        // reach and which cells are settled. With no vacancies nothing new is queued.
        if (coarseReader is not null && coarseCapacity > 0) { RankPages(false, camera); }
        if (fineReader is not null && fineCapacity > 0) { RankPages(true, camera); }
        while (pageRequests.TryDequeue(out var request, out _))
        {
            if (pageJobs.Count >= maxPageJobs) { break; }
            DetailCellGpu cell = request.Cell;
            int region = request.Region;
            if (region == FullTailRegion)
            {
                if (cell.FullTailRequested) { continue; }
                cell.FullTailRequested = true;
            }
            else if (!cell.Pages!.TryStart(region)) { continue; }

            int x = cell.Ci, y = cell.Cj, read = Math.Max(-1, region);
            OrthoPageReader reader = (request.Fine ? fineReader : coarseReader)!;
            pageJobs.Add(new PageJob(cell, region, request.Fine, Task.Run(() => reader.Read(x, y, read)), cell.Generation));
        }
    }

    private void TrackRequests(IReadOnlyList<int> desired, bool fine)
    {
        var grid = (fine ? det05Grid : det25Grid)!;
        var cells = fine ? det05Cells : det25Cells;
        int capacity = fine ? fineCapacity : coarseCapacity;
        int wanted = 0;
        foreach (int key in desired)
        {
            if (wanted >= capacity) { break; }
            if (!cells.TryGetValue(key, out DetailCellGpu? cell))
            {
                (int ci, int cj) = grid.CellFromKey(key);
                if (!fine && !Det25WindowCovered(ci, cj)) { continue; }
                cell = new DetailCellGpu
                {
                    Ci = ci, Cj = cj, Key = key, Bounds = grid.CellBounds(ci, cj), Px = grid.CellPx,
                    Pages = new OrthoPageState(), MinimumLod = 2,
                };
                cells.Add(key, cell);
            }

            cell.DesiredTick = det25FrameTick;
            if (cell.Empty) { continue; }
            wanted++;
        }

        if (fine) { det05LastDesired = wanted; }
        else { det25LastDesired = wanted; }

        // Keep resident cells until a replacement is ready to upload. A completed worker
        // owns no GL slot and a stale result is discarded by identity in DrainPages.
        List<int>? obsolete = null;
        foreach (var cell in cells.Values)
        {
            if (cell.DesiredTick != det25FrameTick && cell.Layer < 0)
            {
                (obsolete ??= new()).Add(cell.Key);
            }
        }

        if (obsolete is not null)
        {
            foreach (int key in obsolete) { cells.Remove(key); }
        }
    }

    private void RankPages(bool fine, Vector3 camera)
    {
        var grid = (fine ? det05Grid : det25Grid)!;
        var cells = fine ? det05Cells : det25Cells;
        var (origin, pitch, size) = DetailGridWorld(grid, detailAnchorMesh!);
        // Mips 0/1 beyond this eye distance are never sampled; the tail alone renders the same pixels.
        double fineReach = OrthoStreamPolicy.FineMipReachMeters(focalPixels, grid.ResMeters) * size.X / (grid.CellPx * grid.ResMeters);
        bool fullSlotObtainable = fine && det05TailMode && CanObtainFullSlot();
        rankVacancies = maxPageJobs - pageJobs.Count;
        var rank = new RankContext(fine, grid.ResMeters, size, camera, fineReach, fullSlotObtainable);
        foreach (var cell in cells.Values)
        {
            if (cell.DesiredTick != det25FrameTick || cell.Empty) { continue; }
            var nw = origin + new Vector2(cell.Ci * pitch.X, -cell.Cj * pitch.Y);
            // A full slot holder within reach stays wanted even when loaded, so it is never the eviction victim.
            if (fine && det05TailMode && cell.FullLayer >= 0 && RegionDistance(nw, -1, rank).Distance <= fineReach)
            {
                cell.FullWantedTick = det25FrameTick;
            }

            if (cell.FullLoadFinished) { continue; }
            if (!RankCellRegions(cell, nw, rank) && cell.Pages!.TailReady)
            {
                cell.PagesSettledTick = det25FrameTick;
            }
        }
    }

    private readonly record struct RankContext(
        bool Fine, double ResMeters, Vector2 Size, Vector3 Camera, double FineReach, bool FullSlotObtainable);

    private int rankVacancies;

    // Enqueues this cell's eligible tail/regions. Returns whether any work within reach is still pending.
    private bool RankCellRegions(DetailCellGpu cell, Vector2 nw, RankContext rank)
    {
        var state = cell.Pages!;
        bool needsFullSlot = rank.Fine && det05TailMode && state.TailReady && !cell.FullTailReady;
        bool pending = false;
        int start = state.TailReady ? 0 : -1;
        int end = state.TailReady ? 16 : 0;
        for (int region = start; region < end; region++)
        {
            if (!state.CanStart(region)) { continue; }
            var (distance, visible) = RegionDistance(nw, region, rank);
            if (region >= 0 && distance > rank.FineReach) { continue; }
            pending = true;
            if (region >= 0 && rank.Fine && det05TailMode)
            {
                cell.FullWantedTick = det25FrameTick;
                if (needsFullSlot)
                {
                    if (!cell.FullTailRequested && cell.FullLayer < 0 && !rank.FullSlotObtainable)
                    {
                        // Every full slot serves a cell in reach: this cell renders its tail and counts as settled.
                        // A cell that already holds a slot (e.g. after a failed copy) always retries its copy.
                        pending = false;
                    }
                    else if (!cell.FullTailRequested)
                    {
                        // The heap keeps the highest scores: the copy outranks this cell's own regions.
                        double first = OrthoStreamPolicy.Priority(distance, focalPixels, rank.ResMeters, visible, false);
                        EnqueueBounded(new PageRequest(cell, FullTailRegion, rank.Fine), first + 1, rankVacancies);
                    }

                    break;
                }
            }

            double score = OrthoStreamPolicy.Priority(distance, focalPixels, rank.ResMeters, visible, region < 0);
            EnqueueBounded(new PageRequest(cell, region, rank.Fine), score, rankVacancies);
        }

        return pending;
    }

    private (double Distance, bool Visible) RegionDistance(Vector2 nw, int region, RankContext rank)
    {
        Vector2 span = region < 0 ? rank.Size : rank.Size / 4f;
        Vector2 corner = region < 0 ? nw : nw + new Vector2(region % 4 * span.X, -(region / 4) * span.Y);
        var min = new Vector3(corner.X, corner.Y - span.Y, 0);
        var max = new Vector3(corner.X + span.X, corner.Y, 3500f * Math.Max(1, detailAnchorMesh!.VerticalExaggeration));
        bool visible = FrustumCuller.IsAabbVisible(lastTerrainMvp, min, max);
        return (Vector3.Distance(rank.Camera, Vector3.Clamp(rank.Camera, min, max)), visible);
    }

    private void EnqueueBounded(PageRequest request, double score, int vacancies)
    {
        if (pageRequests.Count < vacancies) { pageRequests.Enqueue(request, score); }
        else { pageRequests.EnqueueDequeue(request, score); }
    }

    private enum PageSlot { Ready, Drop, Retry }

    private void DrainPages(GL g)
    {
        for (int i = 0; i < pageJobs.Count;)
        {
            PageJob job = pageJobs[i];
            if (!job.Result.IsCompleted)
            {
                i++;
                continue;
            }

            if (DiscardIfObsolete(job))
            {
                _ = job.Result.Exception;
                pageJobs.RemoveAt(i);
                continue;
            }

            byte[]? payload = job.Result.IsCompletedSuccessfully ? job.Result.Result : null;
            if (payload is null)
            {
                FailRead(job);
                pageJobs.RemoveAt(i);
                continue;
            }

            if (frameUploads.Exhausted) { break; }
            long started = Stopwatch.GetTimestamp();
            PageSlot slot = TryAcquireSlot(g, job);
            if (slot == PageSlot.Drop)
            {
                pageJobs.RemoveAt(i);
                continue;
            }

            if (slot == PageSlot.Retry)
            {
                frameUploads.Charge(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                i++;
                continue;
            }

            bool ok = UploadPage(g, job, payload);
            double uploadMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            frameUploads.Charge(uploadMs);
            RecordUploadProfile(job, uploadMs);
            pageJobs.RemoveAt(i);
            CommitUpload(job, ok);
        }
    }

    // Discard by identity, not (ci,cj): the same coordinate may have been requested again. In tail mode a full
    // slot taken away (or not yet holding its tail) also invalidates mip 0/1 jobs.
    private bool DiscardIfObsolete(PageJob job)
    {
        DetailCellGpu cell = job.Cell;
        var cells = job.Fine ? det05Cells : det25Cells;
        if (!cells.TryGetValue(cell.Key, out var owner) || !ReferenceEquals(owner, cell)
            || (job.Fine ? fineCapacity : coarseCapacity) == 0)
        {
            return true;
        }

        bool staleGeneration = job.Generation != cell.Generation;
        bool fullSlotMissing = job.Region >= 0 && (cell.FullLayer < 0 || !cell.FullTailReady);
        if (!job.Fine || !det05TailMode || job.Region == -1 || !(staleGeneration || fullSlotMissing))
        {
            return false;
        }

        if (job.Region == FullTailRegion && !staleGeneration) { cell.FullTailRequested = false; }
        return true;
    }

    private void FailRead(PageJob job)
    {
        DetailCellGpu cell = job.Cell;
        uploadErrors++;
        Log.Warning(job.Result.Exception, "[OrthoPages] Unreadable {Px} ({X},{Y}) region {R}", cell.Px, cell.Ci, cell.Cj, job.Region);
        if (job.Region == -1) { cell.Empty = true; }
        if (job.Region == FullTailRegion) { cell.FullTailRequested = false; }
        cell.Pages!.Finish(job.Region, false);
    }

    private PageSlot TryAcquireSlot(GL g, PageJob job)
    {
        DetailCellGpu cell = job.Cell;
        if (job.Region == FullTailRegion)
        {
            if (cell.FullLayer >= 0 || AcquireFullSlot(cell)) { return PageSlot.Ready; }
            // Every full slot serves a cell that needs it; ask again later.
            cell.FullTailRequested = false;
            return PageSlot.Drop;
        }

        return cell.Layer >= 0 || AcquirePageSlot(g, job) ? PageSlot.Ready : PageSlot.Retry;
    }

    private void RecordUploadProfile(PageJob job, double uploadMs)
    {
        int bucket = (job.Fine ? 0 : 2) + (job.Region < 0 ? 1 : 0);
        pageUploadMs[bucket] += uploadMs;
        pageUploadMax[bucket] = Math.Max(pageUploadMax[bucket], uploadMs);
        pageUploadCount[bucket]++;
    }

    private void CommitUpload(PageJob job, bool ok)
    {
        DetailCellGpu cell = job.Cell;
        if (job.Region == FullTailRegion)
        {
            cell.FullTailRequested = false;
            cell.FullTailReady = ok;
        }

        cell.Pages!.Finish(job.Region, ok);
        if (!ok)
        {
            uploadErrors++;
            if (job.Region == -1) { cell.Empty = true; }
            Log.Warning("[OrthoPages] GL upload failed at {X},{Y} region {Region} ({N} errors)", cell.Ci, cell.Cj, job.Region, uploadErrors);
            return;
        }

        if (job.Region == FullTailRegion)
        {
            uploadedTails++;
        }
        else if (job.Region < 0)
        {
            cell.PromoteMs = frameClock.ElapsedMilliseconds;
            cell.LayerReady = true;
            cell.ResidentBytesLedger = job.Fine && det05TailMode ? OrthoTailSlots.TailBytes(cell.Px) : Bc1MipChain.ByteSize(cell.Px);
            if (job.Fine) { det05ResidentBytes += cell.ResidentBytesLedger; }
            else { det25ResidentBytes += cell.ResidentBytesLedger; }
            uploadedTails++;
        }
        else
        {
            uploadedRegions++;
            if (cell.Pages.Ready == ushort.MaxValue)
            {
                cell.MinimumLod = 0;
                cell.FullLoadFinished = true;
            }
        }
    }

    // Page tail mode (D1, 2026-12-14): every 5 cm cell in the ring keeps only its tail (mip 2+, 1/16 of
    // the chain) in array C; mips 0/1 need one of N full slots in array A, taken only where they are
    // within reach of the eye. Full chains for all cells remain only as the fallback when tail allocation fails.

    private static readonly int Det05FullSlots =
        int.TryParse(Environment.GetEnvironmentVariable("MAPATUR_DET05_FULL"), out int full) && full > 0 ? full : 32;

    private bool TryAllocateDet05TailMode(GL gl, int px)
    {
        int ring = Math.Max(1, fineCapacity);
        int full = Math.Clamp(Det05FullSlots, 1, Math.Min(Det05ArraySliceLayers, ring));
        uint tails = AllocateDet05Slice(gl, px / 4, ring, "T");
        if (tails == 0) { return false; }
        uint chains = AllocateDet05Slice(gl, px, full, "A");
        if (chains == 0)
        {
            GlTrack.DeleteTexture(gl, tails);
            return false;
        }

        det05ArrayTexture = chains;
        det05ArrayTextureB = 0;
        det05ArrayTextureC = tails;
        det05LayersA = full;
        det05TailMode = true;
        det05FreeLayers.Clear();
        for (int i = ring - 1; i >= 0; i--) { det05FreeLayers.Push(i); }
        det05FullFreeLayers.Clear();
        for (int i = full - 1; i >= 0; i--) { det05FullFreeLayers.Push(i); }
        Log.Information("[Det05] tail mode: {Ring} tails ({TailMB} MB) + {Full} full chains ({FullMB} MB)",
            ring, ((long)ring * OrthoTailSlots.TailBytes(px)) >> 20, full, ((long)full * Bc1MipChain.ByteSize(px)) >> 20);
        return true;
    }

    private DetailCellSlot Det05Slot(DetailCellGpu cell, byte alpha)
    {
        if (!det05TailMode)
        {
            return new(cell.Ci, cell.Cj, cell.Layer, alpha, cell.MinimumLod, cell.Pages?.Ready ?? 0);
        }

        return cell.FullLayer >= 0 && cell.FullTailReady
            ? new(cell.Ci, cell.Cj, cell.FullLayer, alpha, cell.MinimumLod, cell.Pages?.Ready ?? 0)
            : new(cell.Ci, cell.Cj, OrthoTailSlots.Encode(cell.Layer), alpha, 2, 0);
    }

    // A full slot can be had when one is free or some holder was not in reach in the last ranked frame.
    private bool CanObtainFullSlot()
    {
        if (det05FullFreeLayers.Count > 0) { return true; }
        foreach (var other in det05Cells.Values)
        {
            if (IsEvictableFullHolder(other)) { return true; }
        }

        return false;
    }

    // RankPages runs every frame after DrainPages, so last frame's tick still means "in reach".
    private bool IsEvictableFullHolder(DetailCellGpu other) =>
        other.FullLayer >= 0 && other.FullWantedTick < det25FrameTick - 1;

    private bool AcquireFullSlot(DetailCellGpu cell)
    {
        if (!det05FullFreeLayers.TryPop(out int layer))
        {
            DetailCellGpu? victim = null;
            foreach (var other in det05Cells.Values)
            {
                if (!IsEvictableFullHolder(other)) { continue; }
                if (victim is null || other.FullWantedTick < victim.FullWantedTick) { victim = other; }
            }

            if (victim is null) { return false; }
            layer = victim.FullLayer;
            victim.FullLayer = -1;
            victim.FullTailReady = victim.FullTailRequested = false;
            victim.Generation++;
            victim.Pages?.ReleaseRegions();
            victim.MinimumLod = 2;
            victim.FullLoadFinished = false;
        }

        cell.FullLayer = layer;
        cell.FullTailReady = false;
        return true;
    }

    private bool AcquirePageSlot(GL g, PageJob request)
    {
        bool fine = request.Fine;
        if (fine) { EnsureDet05Array(g); }
        else { EnsureDet25Array(g); }
        var slots = fine ? det05FreeLayers : det25ArrFreeLayers;
        if ((fine ? det05ArrayTexture : det25ArrayTexture) == 0)
        {
            // No usable compressed storage. Stop retrying this layer every paint.
            if (fine) { fineCapacity = 0; }
            else { coarseCapacity = 0; }
            return false;
        }

        if (slots.Count == 0)
        {
            var cells = fine ? det05Cells : det25Cells;
            DetailCellGpu? victim = null;
            bool victimVisible = true;
            foreach (var old in cells.Values)
            {
                if (old.Layer < 0 || old.DesiredTick == det25FrameTick) { continue; }
                bool visible = CellVisibleLastFrame(old.Bounds);
                if (victim is null || (!visible && victimVisible) ||
                    (visible == victimVisible && old.DesiredTick < victim.DesiredTick))
                {
                    victim = old;
                    victimVisible = visible;
                }
            }

            if (victim is null) { return false; }
            if (fine) { DisposeDet05Cell(g, victim); }
            else { DisposeDet25Cell(g, victim); }
            cells.Remove(victim.Key);
        }

        request.Cell.Layer = slots.Pop();
        return true;
    }

    private bool UploadPage(GL g, PageJob job, byte[] payload)
    {
        DetailCellGpu cell = job.Cell;
        // Tail mode: the tail goes to array C (its level 0 is mip 2); full chains live in array A.
        bool tailArray = job.Fine && det05TailMode && job.Region == -1;
        int layer = job.Fine && det05TailMode && !tailArray ? cell.FullLayer : cell.Layer;
        int slice = job.Fine && !tailArray ? layer / det05LayersA : 0;
        int z = tailArray || !job.Fine ? layer : layer % det05LayersA;
        uint target = tailArray ? det05ArrayTextureC : !job.Fine ? det25ArrayTexture :
            slice == 0 ? det05ArrayTexture : slice == 1 ? det05ArrayTextureB : det05ArrayTextureC;
        int levelShift = tailArray ? 2 : 0;
        int startLevel = job.Region < 0 ? 2 : 0;
        int end = job.Region < 0 ? Math.ILogB(cell.Px) + 1 : 2;
        int regionSize = cell.Px / 4;
        int x = job.Region < 0 ? 0 : job.Region % 4 * regionSize;
        int y = job.Region < 0 ? 0 : job.Region / 4 * regionSize;

        EnsureUploadPbos(g, (nuint)OrthoUploadBytesPerChunk);
        g.BindTexture(TextureTarget.Texture2DArray, target);
        bool staged = !PageUploadFromClient && StageChunkInPbo(g, payload, 0, payload.Length, job.Fine ? UpDet05 : UpDet25);
        fixed (byte* bytes = payload)
        {
            int offset = 0;
            for (int level = startLevel; level < end; level++)
            {
                int px = job.Region < 0 ? cell.Px >> level : regionSize >> level;
                int length = Bc1Encoder.EncodedSize(px, px);
                g.CompressedTexSubImage3D(TextureTarget.Texture2DArray, level - levelShift, x >> level, y >> level, z,
                    (uint)px, (uint)px, 1, (InternalFormat)GlCompressedRgbS3tcDxt1, (uint)length,
                    staged ? (void*)offset : bytes + offset);
                offset += length;
            }
        }

        if (staged) { g.BindBuffer(BufferTargetARB.PixelUnpackBuffer, 0); }
        g.BindTexture(TextureTarget.Texture2DArray, 0);
        return g.GetError() == GLEnum.NoError;
    }

    public void SetPackedBase(IReadOnlyList<OrthoBasePackInfo> packs)
    {
        pendingOrthoRelease.AddRange(orthoTiles);
        orthoTiles.Clear();
        orthoUploadQueue.Clear();
        foreach (OrthoBasePackInfo pack in packs)
        {
            orthoTiles.Add(new OrthoTile
            {
                Rgba = Array.Empty<byte>(), MasterRgba = Array.Empty<byte>(),
                PackedSource = pack.SourcePath, PackedBytes = pack.ChainBytes,
                Width = pack.StorageWidth, Height = pack.StorageHeight, MasterWidth = pack.Width, MasterHeight = pack.Height,
                UvScale = new Vector2((float)pack.Width / pack.StorageWidth, (float)pack.Height / pack.StorageHeight),
                UploadedCapPx = OrthoDistanceTier.NearCapPx,
            });
        }

        orthoDirty = true;
        Log.Information("[OrthoBase] BC1 + offline mips, cells={Count}", packs.Count);
    }

    // True when the tile's chain is in memory. Otherwise the sidecar is being read on a worker (one tile at a
    // time: the upload queue waits at its head) and the caller tries again on a later frame. A sidecar that
    // no longer loads sends the whole set back to the PNG path, like any other packed-base failure.
    private bool TryGetPackedChain(OrthoTile tile)
    {
        if (tile.Packed is not null) { return true; }
        // Path switched off (a failure was reported, or the A/B key): the PNG set is on its way, so no
        // sidecar read and no second warning while these cells wait to be replaced.
        if (!UsePackedBase)
        {
            tile.PackedLoad = null;
            return false;
        }

        string source = tile.PackedSource!;
        tile.PackedLoad ??= Task.Run(() => OrthoBasePack.TryLoad(source)?.Chain);
        if (!tile.PackedLoad.IsCompleted) { return false; }
        Task<byte[]?> done = tile.PackedLoad;
        tile.PackedLoad = null;
        tile.Packed = done.IsCompletedSuccessfully ? done.Result : null;
        if (tile.Packed is null || tile.Packed.Length != tile.PackedBytes)
        {
            Log.Warning("[OrthoBase] sidecar of {Source} no longer loads, using the PNG set", source);
            tile.Packed = null;
            PackedBaseFailed = true;
            return false;
        }

        return true;
    }

    private bool UploadBaseStrips(GL g, OrthoTile tile, double start)
    {
        if (!UsePackedBase) { return false; }
        ProbeS3tc(g);
        if (!det05Bc1On)
        {
            PackedBaseFailed = true;
            return false;
        }
        int levels = Math.ILogB(Math.Max(tile.Width, tile.Height)) + 1;
        if (tile.StagingTexture == 0)
        {
            tile.StagingTexture = GlTrack.GenTexture(g);
            g.BindTexture(TextureTarget.Texture2D, tile.StagingTexture);
            g.TexStorage2D(TextureTarget.Texture2D, (uint)levels, (SizedInternalFormat)GlCompressedRgbS3tcDxt1,
                (uint)tile.Width, (uint)tile.Height);
            if (g.GetError() != GLEnum.NoError)
            {
                PackedBaseFailed = true;
                return false;
            }
        }
        else
        {
            g.BindTexture(TextureTarget.Texture2D, tile.StagingTexture);
        }

        byte[] source = tile.Packed!;
        while (tile.PackedLevel < levels)
        {
            int level = tile.PackedLevel;
            int width = Math.Max(1, tile.Width >> level);
            int height = Math.Max(1, tile.Height >> level);
            int rows = Math.Min(height - tile.UploadedRows, OrthoBasePack.MaximumPageBytes / Bc1Encoder.EncodedSize(width, 4) * 4);
            int length = Bc1Encoder.EncodedSize(width, rows);
            bool staged = StageChunkInPbo(g, source, tile.PackedOffset, length, UpOrtho);
            fixed (byte* bytes = source)
            {
                g.CompressedTexSubImage2D(TextureTarget.Texture2D, level, 0, tile.UploadedRows,
                    (uint)width, (uint)rows, (InternalFormat)GlCompressedRgbS3tcDxt1, (uint)length,
                    staged ? null : bytes + tile.PackedOffset);
            }

            if (staged) { g.BindBuffer(BufferTargetARB.PixelUnpackBuffer, 0); }
            tile.PackedOffset += length;
            tile.UploadedRows += rows;
            if (tile.UploadedRows == height)
            {
                tile.UploadedRows = 0;
                tile.PackedLevel++;
            }

            if (frameClock.Elapsed.TotalMilliseconds - start >= BaseUploadLimit) { break; }
        }

        if (g.GetError() != GLEnum.NoError)
        {
            PackedBaseFailed = true;
            return false;
        }

        return tile.PackedLevel == levels;
    }

    private double BaseUploadLimit => usePages ? Math.Min(frameUploads.RemainingMs, OrthoUploadBudgetMsPerFrame / 2) : OrthoUploadBudgetMsPerFrame;
}
