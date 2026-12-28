using System.Globalization;

namespace NightManager.Core.Outbox;

/// <summary>One record waiting for a second destination: its id, its kind and the item's JSON as ingest takes it.</summary>
public sealed record QueuedRecord(string Id, string Kind, string Json);

/// <summary>
/// A second destination's own queue beside the <see cref="DurableOutbox"/> (the hub, during dual-send). The outbox
/// stays the owner of what goes to <c>/v2/ingest</c>; every item it takes is copied here too, and each queue is
/// emptied only by its own destination's acknowledgements. So what the server has and what the hub has are tracked
/// apart: the hub being down, slow or refusing an item never delays, drops or sets aside anything for ingest, and
/// the other way round. Bounded: when full, the oldest copies go (ingest still has them).
/// One small file per record, written with a rename, so a NINA restart loses nothing.
/// </summary>
public sealed class DestinationQueue {
    public const int DefaultMaxItems = 10_000;
    /// <summary>The hub's record limit (its <c>hello.limits.rec</c>): larger items are not copied.</summary>
    public const int DefaultMaxRecordBytes = 200 * 1024;
    /// <summary>Most refused records kept for support; the oldest go first.</summary>
    public const int MaxSetAside = 200;

    private readonly object gate = new();
    private readonly string directory;
    private readonly int maxItems;
    private readonly SortedDictionary<long, Entry> entries = new();
    private readonly Dictionary<string, long> byId = new(StringComparer.Ordinal);
    private long nextOrder;

    private sealed record Entry(string Id, string Kind, string Path);

    public DestinationQueue(string name, string directory, int maxItems = DefaultMaxItems, int maxRecordBytes = DefaultMaxRecordBytes) {
        Name = name;
        this.directory = directory;
        this.maxItems = Math.Max(1, maxItems);
        MaxRecordBytes = maxRecordBytes;
        SetAsideDirectory = directory + "-set-aside";
        Directory.CreateDirectory(directory);
        foreach (var temporary in Directory.EnumerateFiles(directory, "*.tmp")) {
            TryDelete(temporary);
        }
        foreach (var path in Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal)) {
            // {order:D16}-{kind}-{id}.json
            var parts = Path.GetFileNameWithoutExtension(path).Split('-', 3);
            if (parts.Length == 3 && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var order) && !byId.ContainsKey(parts[2])) {
                entries[order] = new Entry(parts[2], parts[1], path);
                byId[parts[2]] = order;
                nextOrder = Math.Max(nextOrder, order);
            } else {
                TryDelete(path);
            }
        }
        nextOrder++;
    }

    public string Name { get; }

    public int MaxRecordBytes { get; set; }

    public string SetAsideDirectory { get; }

    /// <summary>Something was added (the sender wakes).</summary>
    public event Action? Added;

    /// <summary>Copies dropped because the queue was full, records too large to copy, records set aside.</summary>
    public long Evicted { get; private set; }
    public long TooLarge { get; private set; }
    public long SetAsideCount { get; private set; }

    public int Count {
        get { lock (gate) { return entries.Count; } }
    }

    /// <summary>
    /// Keeps a record for this destination. False when it can't go there (an id or kind the hub would refuse, too
    /// large, or the disk said no): the caller carries on, this queue is never anyone's only copy.
    /// </summary>
    public bool Add(string id, string kind, string json) {
        if (!IsFileSafe(id) || !IsFileSafe(kind) || kind.Contains('-')) {
            return false;
        }
        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
        if (bytes.Length > MaxRecordBytes) {
            lock (gate) { TooLarge++; }
            return false;
        }
        try {
            lock (gate) {
                if (byId.ContainsKey(id)) {
                    return true;
                }
                var order = nextOrder++;
                var path = Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $"{order:D16}-{kind}-{id}.json"));
                var temporary = path + ".tmp";
                File.WriteAllBytes(temporary, bytes);
                File.Move(temporary, path, overwrite: true);
                entries[order] = new Entry(id, kind, path);
                byId[id] = order;
                while (entries.Count > maxItems) {
                    var oldest = entries.First();
                    Remove(oldest.Key, oldest.Value, delete: true);
                    Evicted++;
                }
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return false;
        }
        Added?.Invoke();
        return true;
    }

    /// <summary>The oldest records first, skipping <paramref name="except"/> (those already on their way).</summary>
    public IReadOnlyList<QueuedRecord> Peek(int max, Func<string, bool>? except = null) {
        var result = new List<QueuedRecord>();
        List<(long Order, Entry Entry)> candidates;
        lock (gate) {
            candidates = entries.Where(e => except?.Invoke(e.Value.Id) != true).Take(max).Select(e => (e.Key, e.Value)).ToList();
        }
        foreach (var (order, entry) in candidates) {
            try {
                result.Add(new QueuedRecord(entry.Id, entry.Kind, File.ReadAllText(entry.Path)));
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                lock (gate) { Remove(order, entry, delete: true); }
            }
        }
        return result;
    }

    public bool Contains(string id) {
        lock (gate) { return byId.ContainsKey(id); }
    }

    /// <summary>The destination has it (acknowledged): forget it. True when it was waiting here.</summary>
    public bool Complete(string id) {
        lock (gate) {
            if (!byId.TryGetValue(id, out var order)) {
                return false;
            }
            Remove(order, entries[order], delete: true);
            return true;
        }
    }

    /// <summary>The destination will never take it: out of the queue, its file kept (bounded) for support.</summary>
    public bool SetAside(string id) {
        lock (gate) {
            if (!byId.TryGetValue(id, out var order)) {
                return false;
            }
            var entry = entries[order];
            try {
                Directory.CreateDirectory(SetAsideDirectory);
                File.Move(entry.Path, Path.Combine(SetAsideDirectory, Path.GetFileName(entry.Path)), overwrite: true);
                var kept = Directory.EnumerateFiles(SetAsideDirectory, "*.json").Order(StringComparer.Ordinal).ToList();
                foreach (var old in kept.Take(Math.Max(0, kept.Count - MaxSetAside))) {
                    TryDelete(old);
                }
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            }
            Remove(order, entry, delete: true);
            SetAsideCount++;
            return true;
        }
    }

    /// <summary>Forget everything waiting (the destination was switched off: nothing stale goes later).</summary>
    public void Clear() {
        lock (gate) {
            foreach (var (order, entry) in entries.ToList()) {
                Remove(order, entry, delete: true);
            }
        }
    }

    private void Remove(long order, Entry entry, bool delete) {
        entries.Remove(order);
        byId.Remove(entry.Id);
        if (delete) {
            TryDelete(entry.Path);
        }
    }

    private static bool IsFileSafe(string text) => text is { Length: >= 1 and <= 128 } && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') && text[0] != '.';

    private static void TryDelete(string path) {
        try {
            File.Delete(path);
        } catch (IOException) {
        } catch (UnauthorizedAccessException) {
        }
    }
}
