using FluentAssertions;

using MapaTur.Application.Terrain;

namespace MapaTur.Application.Tests.Terrain;

public class ComposedSliceStreamTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private static List<ComposedSlice> Drain(ComposedSliceStream stream, Action<ComposedSlice>? beforeReturn = null)
    {
        var taken = new List<ComposedSlice>();
        SpinWait.SpinUntil(
            () =>
            {
                while (stream.TryTake(out ComposedSlice slice))
                {
                    taken.Add(slice);
                    beforeReturn?.Invoke(slice);
                    stream.Return(slice.Chain);
                }

                return stream.Completed;
            },
            Limit);
        return taken;
    }

    [Fact]
    public void Should_deliver_every_composed_cell_in_order()
    {
        (int, int)[] cells = [(1, 1), (2, 1), (3, 1), (4, 1)];
        using var stream = new ComposedSliceStream(
            cells, (int ci, int _, byte[] chain, out ulong coverage) => { chain[0] = (byte)ci; coverage = 1; return true; }, 16);

        List<int> firstBytes = [];
        List<ComposedSlice> taken = Drain(stream, slice => firstBytes.Add(slice.Chain[0]));

        (taken.Select(s => (s.Ci, s.Cj)).SequenceEqual(cells) && firstBytes.SequenceEqual([1, 2, 3, 4])).Should().BeTrue();
    }

    [Fact]
    public void Should_skip_cells_that_fail_to_compose_or_cover_nothing()
    {
        (int, int)[] cells = [(1, 1), (2, 1), (3, 1)];
        using var stream = new ComposedSliceStream(
            cells,
            (int ci, int _, byte[] _, out ulong coverage) =>
            {
                coverage = ci == 3 ? 0UL : 1UL;
                return ci != 1;
            },
            16);

        List<ComposedSlice> taken = Drain(stream);

        taken.Select(s => s.Ci).Should().Equal(2);
    }

    [Fact]
    public void Should_never_use_more_buffers_than_it_was_given()
    {
        var buffers = new HashSet<byte[]>(ReferenceEqualityComparer.Instance);
        (int, int)[] cells = Enumerable.Range(0, 40).Select(i => (i, 0)).ToArray();
        using var stream = new ComposedSliceStream(
            cells,
            (int _, int _, byte[] chain, out ulong coverage) =>
            {
                lock (buffers) { buffers.Add(chain); }
                coverage = 1;
                return true;
            },
            16,
            buffers: 2);

        List<ComposedSlice> taken = Drain(stream);

        (taken.Count, buffers.Count).Should().Be((40, 2));
    }

    [Fact]
    public void Should_not_compose_ahead_while_every_buffer_is_with_the_consumer()
    {
        int composed = 0;
        (int, int)[] cells = Enumerable.Range(0, 10).Select(i => (i, 0)).ToArray();
        using var stream = new ComposedSliceStream(
            cells,
            (int _, int _, byte[] _, out ulong coverage) =>
            {
                Interlocked.Increment(ref composed);
                coverage = 1;
                return true;
            },
            16,
            buffers: 2);

        SpinWait.SpinUntil(() => Volatile.Read(ref composed) == 2, Limit);
        Thread.Sleep(100);

        (Volatile.Read(ref composed), stream.Completed).Should().Be((2, false));
    }

    [Fact]
    public void Should_report_completed_only_after_the_last_slice_was_taken()
    {
        using var stream = new ComposedSliceStream(
            [(1, 1)], (int _, int _, byte[] _, out ulong coverage) => { coverage = 1; return true; }, 16);
        ComposedSlice slice = default;
        SpinWait.SpinUntil(() => stream.TryTake(out slice), Limit);
        bool afterTake = SpinWait.SpinUntil(() => stream.Completed, Limit);

        (slice.Ci, afterTake).Should().Be((1, true));
    }

    [Fact]
    public void Should_surface_a_compose_failure_as_the_fault_and_complete()
    {
        using var stream = new ComposedSliceStream(
            [(1, 1), (2, 1)], (int _, int _, byte[] _, out ulong _) => throw new InvalidDataException("bad pack"), 16);

        SpinWait.SpinUntil(() => stream.Completed, Limit);

        stream.Fault.Should().BeOfType<InvalidDataException>();
    }

    [Fact]
    public void Should_stop_the_worker_when_disposed_while_it_waits_for_a_buffer()
    {
        int composed = 0;
        (int, int)[] cells = Enumerable.Range(0, 10).Select(i => (i, 0)).ToArray();
        var stream = new ComposedSliceStream(
            cells,
            (int _, int _, byte[] _, out ulong coverage) =>
            {
                Interlocked.Increment(ref composed);
                coverage = 1;
                return true;
            },
            16,
            buffers: 1);
        SpinWait.SpinUntil(() => Volatile.Read(ref composed) == 1, Limit);

        stream.Dispose();

        (SpinWait.SpinUntil(() => stream.WorkerEnded, Limit), Volatile.Read(ref composed)).Should().Be((true, 1));
    }
}