namespace Hydrant.Core;

/// <summary>
/// Canonical sorted, disjoint, non-adjacent set of half-open <see cref="ByteRange"/> intervals [Start, End).
/// </summary>
public sealed class IntervalSet
{
    private readonly List<ByteRange> _ranges = [];

    public int Count => _ranges.Count;
    public bool IsEmpty => _ranges.Count == 0;

    public long TotalLength
    {
        get
        {
            long total = 0;
            for (int i = 0; i < _ranges.Count; i++)
            {
                total += _ranges[i].Length;
            }
            return total;
        }
    }

    public IReadOnlyList<ByteRange> Snapshot() => _ranges.ToArray();

    public void Add(ByteRange range)
    {
        if (range.IsEmpty)
        {
            return;
        }

        long newStart = range.Start;
        long newEnd = range.End;

        int i = 0;
        while (i < _ranges.Count && _ranges[i].End < newStart)
        {
            i++;
        }

        int insertIndex = i;
        while (i < _ranges.Count && _ranges[i].Start <= newEnd)
        {
            if (_ranges[i].Start < newStart)
            {
                newStart = _ranges[i].Start;
            }
            if (_ranges[i].End > newEnd)
            {
                newEnd = _ranges[i].End;
            }
            i++;
        }

        int removeCount = i - insertIndex;
        var merged = new ByteRange(newStart, newEnd);
        if (removeCount == 0)
        {
            _ranges.Insert(insertIndex, merged);
        }
        else
        {
            _ranges[insertIndex] = merged;
            if (removeCount > 1)
            {
                _ranges.RemoveRange(insertIndex + 1, removeCount - 1);
            }
        }
    }

    /// <summary>
    /// Removes <paramref name="range"/> from this set. Returns true if any bytes were removed.
    /// </summary>
    public bool Subtract(ByteRange range)
    {
        if (range.IsEmpty || _ranges.Count == 0)
        {
            return false;
        }

        bool changed = false;
        for (int i = _ranges.Count - 1; i >= 0; i--)
        {
            ByteRange cur = _ranges[i];
            if (!cur.Overlaps(range))
            {
                continue;
            }

            changed = true;
            bool keepLeft = cur.Start < range.Start;
            bool keepRight = cur.End > range.End;

            if (keepLeft && keepRight)
            {
                _ranges[i] = new ByteRange(cur.Start, range.Start);
                _ranges.Insert(i + 1, new ByteRange(range.End, cur.End));
            }
            else if (keepLeft)
            {
                _ranges[i] = new ByteRange(cur.Start, range.Start);
            }
            else if (keepRight)
            {
                _ranges[i] = new ByteRange(range.End, cur.End);
            }
            else
            {
                _ranges.RemoveAt(i);
            }
        }

        return changed;
    }

    public bool Intersects(ByteRange range)
    {
        if (range.IsEmpty || _ranges.Count == 0)
        {
            return false;
        }

        for (int i = 0; i < _ranges.Count; i++)
        {
            if (_ranges[i].Overlaps(range))
            {
                return true;
            }
            if (_ranges[i].Start >= range.End)
            {
                break;
            }
        }
        return false;
    }

    public List<ByteRange> Intersect(ByteRange range)
    {
        var result = new List<ByteRange>();
        if (range.IsEmpty)
        {
            return result;
        }

        for (int i = 0; i < _ranges.Count; i++)
        {
            ByteRange overlap = _ranges[i].Intersect(range);
            if (!overlap.IsEmpty)
            {
                result.Add(overlap);
            }
        }
        return result;
    }

    public bool Overlaps(ByteRange range)
    {
        if (range.IsEmpty)
        {
            return false;
        }
        for (int i = 0; i < _ranges.Count; i++)
        {
            if (_ranges[i].Overlaps(range))
            {
                return true;
            }
        }
        return false;
    }

    public bool ContainsRange(ByteRange range)
    {
        if (range.IsEmpty)
        {
            return true;
        }
        for (int i = 0; i < _ranges.Count; i++)
        {
            ByteRange cur = _ranges[i];
            if (cur.Start <= range.Start && cur.End >= range.End)
            {
                return true;
            }
            if (cur.Start > range.Start)
            {
                return false;
            }
        }
        return false;
    }

    /// <summary>
    /// Returns the first interval present in this set that is NOT covered by <paramref name="excluded"/>.
    /// </summary>
    public ByteRange FindFirstUncovered(IntervalSet excluded)
    {
        for (int i = 0; i < _ranges.Count; i++)
        {
            ByteRange candidate = _ranges[i];
            long cursor = candidate.Start;

            for (int j = 0; j < excluded._ranges.Count && cursor < candidate.End; j++)
            {
                ByteRange ex = excluded._ranges[j];
                if (ex.End <= cursor)
                {
                    continue;
                }
                if (ex.Start >= candidate.End)
                {
                    break;
                }
                if (ex.Start > cursor)
                {
                    return new ByteRange(cursor, ex.Start);
                }
                cursor = ex.End;
            }

            if (cursor < candidate.End)
            {
                return new ByteRange(cursor, candidate.End);
            }
        }

        return ByteRange.Empty;
    }

    public void Clear() => _ranges.Clear();
}
