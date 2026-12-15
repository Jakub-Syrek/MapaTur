using System.Collections.Concurrent;

namespace MapaTur.Application.Terrain;

/// <summary>One composed cell handed to the consumer. <see cref="Chain"/> is on loan: give it back with
/// <see cref="ComposedSliceStream.Return"/> once its bytes have been copied out.</summary>
/// <param name="Ci">Cell column.</param>
/// <param name="Cj">Cell row.</param>
/// <param name="Chain">The composed bytes, in a buffer the stream reuses.</param>
/// <param name="Coverage">Per-page coverage bits reported by the composer; never zero.</param>
public readonly record struct ComposedSlice(int Ci, int Cj, byte[] Chain, ulong Coverage);

/// <summary>
/// Composes large per-cell buffers on a worker and hands them to a frame-thread consumer one at a time through a
/// fixed set of reusable buffers. The worker waits when every buffer is out, so the memory in flight is
/// <c>buffers × chainBytes</c> however many cells there are. Loading all cells first held the whole layer in
/// managed memory (measured 2026-12-15: 87 chains of 10.7 MB = 928 MB of large-object heap, for the session).
/// </summary>
public sealed class ComposedSliceStream : IDisposable
{
    private readonly BlockingCollection<byte[]> free = new(new ConcurrentQueue<byte[]>());
    private readonly ConcurrentQueue<ComposedSlice> ready = new();
    private readonly CancellationTokenSource cancel = new();
    private readonly Task worker;
    private volatile bool disposed;

    /// <summary>Creates the buffers and starts composing on a worker.</summary>
    /// <param name="cells">Cells to compose, in delivery order.</param>
    /// <param name="compose">Fills the buffer for one cell; see <see cref="Compose"/>.</param>
    /// <param name="chainBytes">Size of each reusable buffer.</param>
    /// <param name="buffers">How many buffers exist; the worker never runs further ahead than this.</param>
    public ComposedSliceStream(IReadOnlyList<(int Ci, int Cj)> cells, Compose compose, int chainBytes, int buffers = 2)
    {
        ArgumentNullException.ThrowIfNull(cells);
        ArgumentNullException.ThrowIfNull(compose);
        ArgumentOutOfRangeException.ThrowIfLessThan(buffers, 1);
        for (int i = 0; i < buffers; i++)
        {
            this.free.Add(new byte[chainBytes]);
        }

        this.worker = Task.Run(() => this.Run(cells, compose));
    }

    /// <summary>Fills <paramref name="chain"/> for the cell. False, or zero <paramref name="coverage"/>, skips
    /// the cell. The buffer still holds the previous cell's bytes on entry.</summary>
    public delegate bool Compose(int ci, int cj, byte[] chain, out ulong coverage);

    /// <summary>True once the worker has ended and every slice it produced was taken.</summary>
    public bool Completed => this.worker.IsCompleted && this.ready.IsEmpty;

    /// <summary>True once the worker has ended, taken slices or not.</summary>
    public bool WorkerEnded => this.worker.IsCompleted;

    /// <summary>The exception that ended the worker early, if any.</summary>
    public Exception? Fault => this.worker.Exception?.GetBaseException();

    /// <summary>The next composed slice, when one is waiting. Never blocks.</summary>
    public bool TryTake(out ComposedSlice slice) => this.ready.TryDequeue(out slice);

    /// <summary>Gives a taken slice's buffer back so the worker can compose the next cell into it.</summary>
    public void Return(byte[] chain)
    {
        if (!this.disposed)
        {
            this.free.Add(chain);
        }
    }

    /// <summary>Stops the worker, also when it is waiting for a buffer. Does not wait for it.</summary>
    public void Dispose()
    {
        if (this.disposed)
        {
            return;
        }

        this.disposed = true;
        this.cancel.Cancel();
        _ = this.worker.ContinueWith(
            _ =>
            {
                this.cancel.Dispose();
                this.free.Dispose();
            },
            TaskScheduler.Default);
    }

    private void Run(IReadOnlyList<(int Ci, int Cj)> cells, Compose compose)
    {
        foreach ((int ci, int cj) in cells)
        {
            byte[] buffer;
            try
            {
                buffer = this.free.Take(this.cancel.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (compose(ci, cj, buffer, out ulong coverage) && coverage != 0)
            {
                this.ready.Enqueue(new ComposedSlice(ci, cj, buffer, coverage));
            }
            else
            {
                this.free.Add(buffer);
            }
        }
    }
}