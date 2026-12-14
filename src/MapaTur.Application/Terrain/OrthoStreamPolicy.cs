namespace MapaTur.Application.Terrain;

/// <summary>Memory reserved by the terrain renderer before assigning detail slots.</summary>
public readonly record struct OrthoMemoryPlan(
    long Dedicated, long Base, long OneMetre, long Transfer, long Other)
{
    public long AvailableForDetail
    {
        get
        {
            long budget = OrthoStreamPolicy.BudgetBytes(Dedicated);
            long available = Dedicated > 0 ? Math.Min(budget, Dedicated - Other) : budget;
            return Math.Max(0, available - Base - OneMetre - Transfer);
        }
    }
}

/// <summary>Screen priority influences read order only. Retention uses the stable eye-centred ring.</summary>
public static class OrthoStreamPolicy
{
    public static long BudgetBytes(long dedicated) =>
        Math.Clamp((long)(dedicated * 0.78), 4L << 30, 14L << 30);

    public static (int Fine, int Coarse) Slots(long available, int fineLimit, int coarseLimit, int sliceLimit)
    {
        int coarseBytes = Bc1MipChain.ByteSize(4096);
        int coarse = (int)Math.Min(coarseLimit, Math.Max(0, available) / coarseBytes);
        long remainder = Math.Max(0, available - ((long)coarse * coarseBytes));
        int fit = (int)Math.Min(fineLimit, remainder / Bc1MipChain.ByteSize(8192));
        int slices = Math.Max(1, (fit + sliceLimit - 1) / sliceLimit);
        return (fit / slices * slices, coarse);
    }

    /// <summary>
    /// Eye distance beyond which mips 0 and 1 of a layer can never be sampled: the across-view pixel
    /// footprint (metres / focal) exceeds four texels, so the GPU selects mip 2 or coarser. A region
    /// left at its tail there renders identically. <paramref name="margin"/> covers camera approach
    /// and filtering differences. An unknown focal length disables the limit.
    /// </summary>
    public static double FineMipReachMeters(double focalPixels, double texelMeters, double margin = 2)
        => focalPixels > 0 ? margin * 4 * focalPixels * texelMeters : double.PositiveInfinity;

    public static double Priority(double metres, double focalPixels, double texelMetres, bool visible, bool tail)
    {
        double footprint = focalPixels * texelMetres / Math.Max(1, metres);
        return (visible ? 8 : 0) + Math.Min(6, footprint * (tail ? 4 : 1)) + (tail ? 0.1 : 0);
    }
}

/// <summary>Charge only upload time. Intervening rendering work does not consume this budget.</summary>
public sealed class OrthoFrameBudget
{
    private readonly double limit;

    public OrthoFrameBudget(double milliseconds)
    {
        limit = milliseconds;
        Reset();
    }

    public double RemainingMs { get; private set; }

    public bool Exhausted => RemainingMs <= 0;

    public double MeshAllowance(bool photosPending) => photosPending ? RemainingMs / 2 : RemainingMs;

    public void Reset() => RemainingMs = limit;

    public void Charge(double elapsedMs) => RemainingMs = Math.Max(0, RemainingMs - Math.Max(0, elapsedMs));
}

/// <summary>Owned by the GL thread. Read reservations do not grant the shader access to any texel.</summary>
public sealed class OrthoPageState
{
    private int requested;

    public bool TailReady { get; private set; }

    public ushort Ready { get; private set; }

    public bool CanStart(int region)
        => region is >= -1 and < 16 && (region == -1 || TailReady) && (requested & (1 << (region + 1))) == 0;

    public bool TryStart(int region)
    {
        if (!CanStart(region))
        {
            return false;
        }

        requested |= 1 << (region + 1);
        return true;
    }

    /// <summary>The full-resolution slot was taken away: keep the tail, forget mips 0/1 so they can be read again.</summary>
    public void ReleaseRegions()
    {
        requested &= 1;
        Ready = 0;
    }

    public void Finish(int region, bool success)
    {
        if (!success || region is < -1 or >= 16 || (requested & (1 << (region + 1))) == 0)
        {
            return;
        }

        if (region == -1)
        {
            TailReady = true;
        }
        else
        {
            Ready |= (ushort)(1 << region);
        }
    }
}

/// <summary>
/// Hash slot encoding for 5 cm cells that hold only their tail (mip 2 and coarser) in a separate,
/// smaller texture array. Full-resolution slots keep their layer number; tail-only slots start at
/// <see cref="Base"/>, above any full-slot layer.
/// </summary>
public static class OrthoTailSlots
{
    public const int Base = 1024;

    public static int Encode(int tailLayer) => Base + tailLayer;

    public static bool IsTail(int slot) => slot >= Base;

    public static int Layer(int slot) => slot - Base;

    public static int TailBytes(int cellPixels) => Bc1MipChain.ByteSize(cellPixels / 4);
}