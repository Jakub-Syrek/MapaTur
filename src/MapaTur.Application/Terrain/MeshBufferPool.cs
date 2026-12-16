using System.Numerics;

namespace MapaTur.Application.Terrain;

/// <summary>
/// Reuses exact-length upload attributes and temporary terrain and imagery buffers across builds.
/// Positions and shaded colours remain owned by resident meshes. Builders and the GL thread share
/// the pool, with separate byte budgets for typed terrain buffers and imagery.
/// </summary>
public sealed class MeshBufferPool
{
    /// <summary>Process-wide shared pool (one terrain renderer; buffers are interchangeable across tiles).</summary>
    public static readonly MeshBufferPool Shared = new();

    /// <summary>Kill-switch. When false, <c>Rent*</c> always allocates and <c>Return</c> is a no-op (legacy behaviour).</summary>
    public static bool Enabled { get; set; } = true;

    private const int MaxPerBucket = 4096; // hard cap so a pathological size can't grow the pool without bound

    private readonly Dictionary<int, Stack<Vector3[]>> vec3 = new();
    private readonly Dictionary<int, Stack<uint[]>> u32 = new();
    private readonly Dictionary<int, Stack<float[]>> f32 = new();
    private readonly Dictionary<int, Stack<byte[]>> u8 = new();
    private readonly object gate = new();

    private readonly long maxMeshBytes;
    private long pooledMeshBytes;

    // Two batches of upload attributes and height scratch per build worker. Reserve at most
    // 1/128 of the managed memory budget for idle buffers, including uncommon edge dimensions.
    public MeshBufferPool()
        : this(Math.Min(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 128,
            Math.Max(1, Environment.ProcessorCount - 2) * 2L * ((66556 * 28) + (2 * 260 * 260 * 4))))
    {
    }

    public MeshBufferPool(long maxMeshBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxMeshBytes);
        this.maxMeshBytes = maxMeshBytes;
    }

    public Vector3[] RentVector3(int length) => RentMesh(vec3, length);

    public uint[] RentUInt32(int length) => RentMesh(u32, length);

    public float[] RentSingle(int length) => RentMesh(f32, length);

    private T[] RentMesh<T>(Dictionary<int, Stack<T[]>> buckets, int length) where T : unmanaged
    {
        if (Enabled)
        {
            lock (gate)
            {
                if (buckets.TryGetValue(length, out var stack) && stack.TryPop(out var taken))
                {
                    pooledMeshBytes -= (long)length * System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
                    if (stack.Count == 0)
                    {
                        buckets.Remove(length);
                    }

                    return taken;
                }
            }
        }

        return new T[length];
    }

    /// <summary>Rents a <see cref="byte"/> array of EXACTLY <paramref name="length"/>. Used for the huge ortho
    /// detail cell buffers (64 MiB det25 / 256 MiB det05) whose per-compose allocation was gigabytes of LOH
    /// churn per traverse; only a handful circulate (composes in flight + pending uploads), so the retained
    /// set stays tiny. The buffer arrives DIRTY — the compose path clears it (its hole semantics require it).</summary>
    public byte[] RentBytes(int length)
    {
        if (Enabled)
        {
            lock (gate)
            {
                if (u8.TryGetValue(length, out Stack<byte[]>? s) && s.Count > 0)
                {
                    byte[] taken = s.Pop();
                    pooledByteBytes -= taken.Length;
                    return taken;
                }
            }
        }

        return new byte[length];
    }

    /// <summary>Górny pułap BAJTÓW trzymanych w puli <c>byte[]</c> (2026-07-25). Pula miała limit LICZBY
    /// buforów (4096/koszyk), ale nie ich rozmiaru — a łańcuch BC1 celi det05 to ~43 MB. Po podniesieniu
    /// zasięgu do 192 cel oznaczało to ~8,2 GB kopii CPU trzymanych na stałe (zmierzone: sterta zarządzana
    /// 11-15 GB w locie i rosnący licznik gen2). Kopia po stronie CPU jest potrzebna WYŁĄCZNIE na czas
    /// uploadu — po nim dane żyją w teksturze. Pooling zostaje dla buforów, które faktycznie krążą
    /// (strony, scratch zstd, siatki); nadmiar oddajemy GC zamiast trzymać w nieskończoność.</summary>
    private const long MaxPooledByteBytes = 512L << 20;

    private long pooledByteBytes;

    /// <summary>Bajty aktualnie trzymane w puli <c>byte[]</c> — do logu pamięci.</summary>
    public long PooledByteBytes
    {
        get { lock (this.gate) { return this.pooledByteBytes; } }
    }

    /// <summary>Returns a buffer for reuse. See <see cref="Return(Vector3[])"/>.</summary>
    public void Return(byte[]? buffer)
    {
        if (!Enabled || buffer is null || buffer.Length == 0)
        {
            return;
        }

        lock (gate)
        {
            if (pooledByteBytes + buffer.Length > MaxPooledByteBytes)
            {
                return; // ponad budżet — oddajemy GC zamiast trzymać (patrz MaxPooledByteBytes)
            }

            if (Push(u8, buffer.Length, buffer))
            {
                pooledByteBytes += buffer.Length;
            }
        }
    }

    /// <summary>Returns a buffer for reuse. Null / empty is ignored. Caller must not touch the array afterwards.</summary>
    public void Return(Vector3[]? buffer) => ReturnMesh(vec3, buffer);

    public void Return(uint[]? buffer) => ReturnMesh(u32, buffer);

    public void Return(float[]? buffer) => ReturnMesh(f32, buffer);

    private void ReturnMesh<T>(Dictionary<int, Stack<T[]>> buckets, T[]? buffer) where T : unmanaged
    {
        if (!Enabled || buffer is null || buffer.Length == 0)
        {
            return;
        }

        long bytes = (long)buffer.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
        lock (gate)
        {
            if (bytes <= maxMeshBytes - pooledMeshBytes && Push(buckets, buffer.Length, buffer))
            {
                pooledMeshBytes += bytes;
            }
        }
    }

    private static bool Push<T>(Dictionary<int, Stack<T[]>> buckets, int length, T[] buffer)
    {
        if (!buckets.TryGetValue(length, out Stack<T[]>? s))
        {
            s = new Stack<T[]>();
            buckets[length] = s;
        }

        // Guard duplikatów (2026-08-07, regresja „płaskie cieniowanie"): podwójny Return tej samej
        // tablicy (np. drugi UploadTile tej samej referencji kafla po utracie kontekstu) kładł ją w
        // koszyku DWA razy — dwóch najemców pisało po jednej pamięci i nadpisywało sobie normalne/UV.
        // Contains po referencji; koszyki są krótkie (typowo dziesiątki), wołane poza gorącą pętlą klatki.
        if (s.Count >= MaxPerBucket || s.Contains(buffer))
        {
            return false;
        }

        s.Push(buffer);
        return true;
    }
}