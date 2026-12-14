namespace MapaTur.Infrastructure.Terrain;

/// <summary>
/// Thread-safe least-recently-used cache of byte payloads bounded by their total size, not their count.
/// A capacity of 0 disables caching; a payload larger than the capacity is never kept. When two threads add the
/// same key, the first stored payload wins and is returned to both. Callers treat payloads as read-only.
/// </summary>
/// <typeparam name="TKey">Cache key.</typeparam>
public sealed class ByteBudgetLruCache<TKey>
    where TKey : notnull
{
    private readonly long capacityBytes;
    private readonly object gate = new();
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, byte[] Payload)>> map = [];
    private readonly LinkedList<(TKey Key, byte[] Payload)> order = new();
    private long cachedBytes;

    /// <summary>Initializes the cache.</summary>
    /// <param name="capacityBytes">Maximum total payload bytes kept (0 disables caching).</param>
    public ByteBudgetLruCache(long capacityBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacityBytes);
        this.capacityBytes = capacityBytes;
    }

    /// <summary>Total bytes currently cached.</summary>
    public long CachedBytes
    {
        get
        {
            lock (gate)
            {
                return cachedBytes;
            }
        }
    }

    /// <summary>Returns the cached payload and refreshes its recency, or null on a miss.</summary>
    public byte[]? TryGet(TKey key)
    {
        if (capacityBytes == 0)
        {
            return null;
        }

        lock (gate)
        {
            return Touch(key);
        }
    }

    /// <summary>
    /// Stores <paramref name="payload"/> under <paramref name="key"/>, evicting least recently used entries until
    /// it fits, and returns the payload callers should use: the already cached one if another thread won the race.
    /// A payload larger than the capacity is returned unchanged and not cached.
    /// </summary>
    public byte[] Add(TKey key, byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Length > capacityBytes)
        {
            return payload;
        }

        lock (gate)
        {
            if (Touch(key) is { } existing)
            {
                return existing;
            }

            while (cachedBytes > capacityBytes - payload.Length)
            {
                (TKey Key, byte[] Payload) evicted = order.Last!.Value;
                order.RemoveLast();
                map.Remove(evicted.Key);
                cachedBytes -= evicted.Payload.Length;
            }

            map.Add(key, order.AddFirst((key, payload)));
            cachedBytes += payload.Length;
            return payload;
        }
    }

    private byte[]? Touch(TKey key)
    {
        if (!map.TryGetValue(key, out LinkedListNode<(TKey Key, byte[] Payload)>? node))
        {
            return null;
        }

        order.Remove(node);
        order.AddFirst(node);
        return node.Value.Payload;
    }
}