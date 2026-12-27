namespace Hydrant.Core;

/// <summary>
/// Half-open byte interval [Start, End). Empty when End &lt;= Start.
/// </summary>
public readonly record struct ByteRange(long Start, long End) : IComparable<ByteRange>
{
    public static readonly ByteRange Empty = new(0, 0);

    public long Length => End > Start ? End - Start : 0;
    public bool IsEmpty => End <= Start;

    public static ByteRange FromOffsetLength(long offset, long length)
    {
        if (length <= 0)
        {
            return Empty;
        }
        long end = checked(offset + length);
        return new ByteRange(offset, end);
    }

    public bool Overlaps(ByteRange other)
        => !IsEmpty && !other.IsEmpty && Start < other.End && other.Start < End;

    public bool TouchesOrOverlaps(ByteRange other)
        => !IsEmpty && !other.IsEmpty && Start <= other.End && other.Start <= End;

    public ByteRange Intersect(ByteRange other)
    {
        if (IsEmpty || other.IsEmpty)
        {
            return Empty;
        }
        long s = Math.Max(Start, other.Start);
        long e = Math.Min(End, other.End);
        return e > s ? new ByteRange(s, e) : Empty;
    }

    public bool Contains(ByteRange other)
        => other.IsEmpty || (!IsEmpty && Start <= other.Start && End >= other.End);

    public int CompareTo(ByteRange other)
    {
        int c = Start.CompareTo(other.Start);
        return c != 0 ? c : End.CompareTo(other.End);
    }

    public override string ToString() => $"[{Start}..+{Length}]";
}
