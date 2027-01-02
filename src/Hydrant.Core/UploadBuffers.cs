using System.Buffers;

namespace Hydrant.Core;

/// <summary>
/// Caps the bytes that all uploads together hold in memory, and recycles the part buffers.
/// </summary>
/// <remarks>
/// Every part buffer is taken from here before its bytes are read from disk and given back when its request is done,
/// so memory stays near <see cref="Capacity"/> however many files upload at once. Waiters are served first come,
/// first served, so a large part is never starved by a stream of small ones. A request larger than the whole budget
/// is still served, alone, once nothing else is held. Buffers of 1 MiB and more are kept for reuse only up to the
/// budget; smaller ones come from the shared array pool.
/// </remarks>
internal sealed class UploadBufferPool
{
    private const int OwnPoolMinimum = 1024 * 1024;

    private readonly object _gate = new();
    private readonly LinkedList<Waiter> _waiters = new();
    private readonly Dictionary<int, Stack<byte[]>> _free = [];
    private long _held;
    private long _peak;
    private long _cached;

    public UploadBufferPool(long capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        Capacity = capacity;
    }

    public long Capacity { get; }

    /// <summary>Most bytes held at once since this pool was created.</summary>
    public long PeakHeld
    {
        get { lock (_gate) { return _peak; } }
    }

    /// <summary>Bytes held by buffers that are in use right now.</summary>
    public long Held
    {
        get { lock (_gate) { return _held; } }
    }

    private sealed class Waiter(int length)
    {
        public int Length { get; } = length;
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Waits until <paramref name="length"/> bytes fit in the budget, then returns a buffer at least that long.</summary>
    public async ValueTask<byte[]> RentAsync(int length, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        int need = Math.Max(length, 1);
        Waiter? waiter = null;
        LinkedListNode<Waiter>? node = null;
        lock (_gate)
        {
            if (_waiters.Count == 0 && Fits(need))
            {
                _held += need;
                _peak = Math.Max(_peak, _held);
            }
            else
            {
                waiter = new Waiter(need);
                node = _waiters.AddLast(waiter);
            }
        }

        if (waiter is not null)
        {
            using (cancellationToken.Register(() =>
            {
                bool removed;
                lock (_gate)
                {
                    removed = node!.List is not null;
                    if (removed)
                    {
                        _waiters.Remove(node);
                    }
                }
                if (removed)
                {
                    waiter.Ready.TrySetCanceled(cancellationToken);
                }
            }))
            {
                await waiter.Ready.Task.ConfigureAwait(false);
            }
        }

        if (need < OwnPoolMinimum)
        {
            return ArrayPool<byte>.Shared.Rent(need);
        }
        lock (_gate)
        {
            if (_free.TryGetValue(need, out Stack<byte[]>? stack) && stack.Count > 0)
            {
                _cached -= need;
                return stack.Pop();
            }
            if (_cached + _held > Capacity)
            {
                // Cached buffers of other sizes would push memory past the budget: let them go.
                _free.Clear();
                _cached = 0;
            }
        }
        return GC.AllocateUninitializedArray<byte>(need);
    }

    /// <summary>Gives a buffer back. <paramref name="length"/> must be the length passed to <see cref="RentAsync"/>.</summary>
    public void Return(byte[] buffer, int length)
    {
        int need = Math.Max(length, 1);
        List<Waiter>? wake = null;
        lock (_gate)
        {
            _held -= need;
            if (need >= OwnPoolMinimum && buffer.Length == need && _cached + _held + need <= Capacity)
            {
                if (!_free.TryGetValue(need, out Stack<byte[]>? stack))
                {
                    _free[need] = stack = new Stack<byte[]>();
                }
                stack.Push(buffer);
                _cached += need;
            }
            while (_waiters.First is { } first && Fits(first.Value.Length))
            {
                _waiters.RemoveFirst();
                _held += first.Value.Length;
                _peak = Math.Max(_peak, _held);
                (wake ??= []).Add(first.Value);
            }
        }
        if (need < OwnPoolMinimum)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        if (wake is not null)
        {
            foreach (Waiter w in wake)
            {
                w.Ready.TrySetResult();
            }
        }
    }

    private bool Fits(int length) => _held == 0 || _held + length <= Capacity;
}
