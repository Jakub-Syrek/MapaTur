using FluentAssertions;

using MapaTur.Infrastructure.Terrain;

namespace MapaTur.Infrastructure.Tests.Terrain;

public sealed class ByteBudgetLruCacheTests
{
    [Fact]
    public void should_evict_least_recently_used_payload_when_budget_is_exceeded()
    {
        var cache = new ByteBudgetLruCache<int>(20);
        cache.Add(1, new byte[10]);
        cache.Add(2, new byte[10]);
        cache.TryGet(1);

        cache.Add(3, new byte[10]);

        (cache.TryGet(1) is not null, cache.TryGet(2) is null, cache.CachedBytes).Should().Be((true, true, 20L));
    }

    [Fact]
    public void should_not_cache_payload_larger_than_budget()
    {
        var cache = new ByteBudgetLruCache<int>(8);
        byte[] big = new byte[9];

        byte[] returned = cache.Add(1, big);

        (ReferenceEquals(returned, big), cache.TryGet(1), cache.CachedBytes).Should().Be((true, (byte[]?)null, 0L));
    }

    [Fact]
    public void should_cache_nothing_with_zero_budget()
    {
        var cache = new ByteBudgetLruCache<int>(0);

        cache.Add(1, []);

        cache.TryGet(1).Should().BeNull();
    }

    [Fact]
    public void should_return_first_stored_payload_when_same_key_is_added_twice()
    {
        var cache = new ByteBudgetLruCache<int>(100);
        byte[] first = new byte[4];
        cache.Add(1, first);

        byte[] returned = cache.Add(1, new byte[4]);

        ReferenceEquals(returned, first).Should().BeTrue();
    }

    [Fact]
    public void should_reject_negative_budget()
    {
        var create = () => new ByteBudgetLruCache<int>(-1);

        create.Should().Throw<ArgumentOutOfRangeException>();
    }
}