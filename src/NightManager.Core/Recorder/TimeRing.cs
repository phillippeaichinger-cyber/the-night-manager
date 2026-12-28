namespace NightManager.Core.Recorder;

/// <summary>
/// A fixed-size ring of time-stamped items: allocated once, never grows, oldest overwritten first. Not thread-safe
/// (the recorder holds one lock around all its rings).
/// </summary>
public sealed class TimeRing<T> {
    private readonly T[] items;
    private readonly Func<T, long> time;
    private int start;

    public TimeRing(int capacity, Func<T, long> time) {
        if (capacity <= 0) {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }
        items = new T[capacity];
        this.time = time;
    }

    public int Count { get; private set; }

    public int Capacity => items.Length;

    public void Add(T item) {
        if (Count < items.Length) {
            items[(start + Count) % items.Length] = item;
            Count++;
            return;
        }
        items[start] = item;
        start = (start + 1) % items.Length;
    }

    /// <summary>The newest item, if any.</summary>
    public bool TryLast(out T item) {
        if (Count == 0) {
            item = default!;
            return false;
        }
        item = items[(start + Count - 1) % items.Length];
        return true;
    }

    /// <summary>Replaces the newest item (used to fold repeated log lines).</summary>
    public void ReplaceLast(T item) {
        if (Count > 0) {
            items[(start + Count - 1) % items.Length] = item;
        }
    }

    /// <summary>The item <paramref name="back"/> places before the newest (0 = newest).</summary>
    public bool TryFromEnd(int back, out T item) {
        if (back < 0 || back >= Count) {
            item = default!;
            return false;
        }
        item = items[(start + Count - 1 - back) % items.Length];
        return true;
    }

    public void ReplaceFromEnd(int back, T item) {
        if (back >= 0 && back < Count) {
            items[(start + Count - 1 - back) % items.Length] = item;
        }
    }

    /// <summary>Drops items older than <paramref name="cutoff"/> (Unix ms), keeping memory for reuse.</summary>
    public void DropBefore(long cutoff) {
        while (Count > 0 && time(items[start]) < cutoff) {
            items[start] = default!;
            start = (start + 1) % items.Length;
            Count--;
        }
    }

    /// <summary>A copy of the items with from ≤ time ≤ to, oldest first.</summary>
    public List<T> Between(long from, long to) {
        var list = new List<T>();
        for (var i = 0; i < Count; i++) {
            var item = items[(start + i) % items.Length];
            var t = time(item);
            if (t >= from && t <= to) {
                list.Add(item);
            }
        }
        return list;
    }

    public void Clear() {
        Array.Clear(items);
        start = 0;
        Count = 0;
    }
}
