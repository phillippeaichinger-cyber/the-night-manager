using System.Globalization;
using NightManager.Core.Contracts;
using NightManager.Core.Json;

namespace NightManager.Core.Outbox;

public sealed record OutboxEntry(IngestItem Item, string ItemPath, string? BlobPath);

public sealed record OutboxLimits {
    public int MaxItems { get; init; } = 20_000;
    public long MaxBlobBytes { get; init; } = 256L * 1024 * 1024;
}

/// <summary>
/// Durable, ordered, bounded queue of items waiting to reach the backend.
/// Each item is one JSON file (atomic write via rename); thumbnails are side-car blobs.
/// Survives NINA restarts and multi-hour internet outages. When limits are hit, thumbnails
/// are evicted first, then low-value items, so metadata and incidents survive the longest.
/// </summary>
public sealed class DurableOutbox {
    private const string ItemExtension = ".json";

    // Eviction preference when the item limit is reached: cheapest information first.
    private static readonly string[] EvictionOrder = ["snapshot", "event-info", "frame", "event-warning", "session", "commandResult", "event-critical"];

    private readonly object gate = new();
    private readonly string itemsDirectory;
    private readonly string blobsDirectory;
    private readonly OutboxLimits limits;
    private readonly string rootDirectory;
    private volatile IReadOnlyList<(DestinationQueue Queue, Func<bool> Accepting)> destinations = [];
    private long nextOrder;
    /// <summary>After a change of account, while a folder could not be put aside: nothing is given out or taken in.</summary>
    private bool held;

    public DurableOutbox(string rootDirectory, OutboxLimits? limits = null) {
        this.limits = limits ?? new OutboxLimits();
        this.rootDirectory = rootDirectory;
        itemsDirectory = Path.Combine(rootDirectory, "items");
        blobsDirectory = Path.Combine(rootDirectory, "blobs");
        SetAsideDirectory = Path.Combine(rootDirectory, "set-aside");
        Directory.CreateDirectory(itemsDirectory);
        Directory.CreateDirectory(blobsDirectory);
        CleanupTemporaryFiles();
        nextOrder = ReadMaxOrder() + 1;
    }

    public int Count {
        get {
            lock (gate) {
                return held ? 0 : Directory.EnumerateFiles(itemsDirectory, "*" + ItemExtension).Count();
            }
        }
    }

    /// <summary>
    /// A second destination for every item (the hub, during dual-send), tracked on its own: the items queue above
    /// stays what goes to <c>/v2/ingest</c> and is emptied only by ingest; the destination's queue (a folder beside
    /// it) gets a copy of each new item while <paramref name="accepting"/> says yes and is emptied only by that
    /// destination's acknowledgements. Neither waits for, drops for or sets aside for the other. Pictures (side-car
    /// blobs) are not copied. Asking again for the same name returns the same queue.
    /// </summary>
    public DestinationQueue AddDestination(string name, Func<bool> accepting, int maxItems = DestinationQueue.DefaultMaxItems) {
        lock (gate) {
            if (destinations.FirstOrDefault(d => d.Queue.Name == name).Queue is { } existing) {
                return existing;
            }
            var queue = new DestinationQueue(name, Path.Combine(rootDirectory, "dest-" + SafeId(name)), maxItems);
            destinations = [.. destinations, (queue, accepting)];
            return queue;
        }
    }

    /// <summary>Persists an item (and optional thumbnail) before returning.</summary>
    public void Enqueue(IngestItem item, ReadOnlySpan<byte> blob = default) {
        var json = NmJson.Serialize<IngestItem>(item);

        lock (gate) {
            if (held) {
                return;
            }
            if (!blob.IsEmpty) {
                WriteAtomic(BlobPath(item.Id), blob);
            }

            var fileName = string.Create(CultureInfo.InvariantCulture, $"{nextOrder++:D16}-{EvictionClass(item)}-{SafeId(item.Id)}{ItemExtension}");
            WriteAtomic(Path.Combine(itemsDirectory, fileName), System.Text.Encoding.UTF8.GetBytes(json));
            EnforceLimits();
        }

        // After the item is safe for ingest, and outside its lock: a destination that can't take its copy (a full
        // disk, an item too large for it) changes nothing for ingest.
        foreach (var (queue, accepting) in destinations) {
            try {
                if (accepting() && Live.HubMessages.KindOf(json) is { } kind) {
                    queue.Add(item.Id, kind, json);
                }
            } catch (Exception) {
            }
        }
    }

    /// <summary>Oldest-first entries, up to the given count and approximate serialized size.</summary>
    public IReadOnlyList<OutboxEntry> Peek(int maxItems, long maxBytes) {
        lock (gate) {
            if (held) {
                // What is here is the old account's and could not be put aside yet: it is not sent.
                return [];
            }
            var entries = new List<OutboxEntry>();
            long bytes = 0;

            foreach (var path in OrderedItemFiles()) {
                if (entries.Count >= maxItems) {
                    break;
                }

                var length = new FileInfo(path).Length;

                if (entries.Count > 0 && bytes + length > maxBytes) {
                    break;
                }

                var item = TryRead(path);

                if (item is null) {
                    // Corrupt file (e.g. power loss before rename on an exotic filesystem): drop it.
                    TryDelete(path);
                    continue;
                }

                var blobPath = BlobPath(item.Id);
                entries.Add(new OutboxEntry(item, path, File.Exists(blobPath) ? blobPath : null));
                bytes += length;
            }

            return entries;
        }
    }

    /// <summary>Most items kept in <see cref="SetAsideDirectory"/>; the oldest go first.</summary>
    public const int MaxSetAside = 200;

    /// <summary>Where items the server kept failing on are kept for support (never sent again).</summary>
    public string SetAsideDirectory { get; }

    /// <summary>
    /// Moves one item the server repeatedly failed on out of the queue, so the items behind it can go. Its file is
    /// kept (bounded) so a support request can show what it was; its thumbnail is dropped.
    /// </summary>
    public void SetAside(OutboxEntry entry) {
        lock (gate) {
            try {
                Directory.CreateDirectory(SetAsideDirectory);
                File.Move(entry.ItemPath, Path.Combine(SetAsideDirectory, Path.GetFileName(entry.ItemPath)), overwrite: true);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                TryDelete(entry.ItemPath);
            }

            if (entry.BlobPath is not null) {
                TryDelete(entry.BlobPath);
            }

            var kept = Directory.EnumerateFiles(SetAsideDirectory, "*" + ItemExtension).Order(StringComparer.Ordinal).ToList();
            foreach (var old in kept.Take(Math.Max(0, kept.Count - MaxSetAside))) {
                TryDelete(old);
            }
        }
    }

    /// <summary>Removes delivered entries and their blobs.</summary>
    public void Complete(IEnumerable<OutboxEntry> entries) {
        lock (gate) {
            foreach (var entry in entries) {
                TryDelete(entry.ItemPath);

                if (entry.BlobPath is not null) {
                    TryDelete(entry.BlobPath);
                }
            }
        }
    }

    /// <summary>
    /// Forgets everything at once, for a change of account (<see cref="Sync.AccountMemory"/>): the folders of what
    /// waits to be sent, its pictures, what was set aside and every destination's copies are renamed aside into a
    /// <c>forget-…</c> folder (one rename each, however many files) and new, empty folders take their place. Nothing
    /// in a <c>forget-…</c> folder is ever read or sent; <see cref="Purge"/> deletes them later, off the caller's thread.
    /// <para>If a folder cannot be renamed (another program holds a file in it), the queue is held: nothing from it
    /// is given out to be sent and nothing new is taken, until <see cref="Purge"/> has emptied it. Nothing kept for
    /// one account can go to another, also when a file cannot be deleted.</para>
    /// </summary>
    /// <returns>True when everything was put aside; false when the queue is now held.</returns>
    public bool Forget() {
        bool clean;
        lock (gate) {
            clean = MoveAside(itemsDirectory) & MoveAside(blobsDirectory) & MoveAside(SetAsideDirectory);
            held = !clean;
        }
        foreach (var (queue, _) in destinations) {
            MoveAside(DirectoryOf(queue));
            MoveAside(queue.SetAsideDirectory);
            // Its list in memory goes too, so a copy whose folder could not be renamed is still never sent.
            queue.Clear();
        }
        return clean;
    }

    /// <summary>The queue is held after a change of account: a folder could not be put aside yet (<see cref="Forget"/>).</summary>
    public bool Held {
        get {
            lock (gate) {
                return held;
            }
        }
    }

    /// <summary>
    /// Deletes what <see cref="Forget"/> put aside and, while the queue is held, what is still in its folders; the
    /// hold ends when they are empty. May take long with thousands of files: call it off NINA's own thread.
    /// </summary>
    /// <returns>Files that could not be deleted yet; 0 when all are gone (and the queue is no longer held).</returns>
    public int Purge() {
        var left = 0;
        foreach (var aside in Directory.EnumerateDirectories(rootDirectory, AsidePrefix + "*").ToList()) {
            try {
                Directory.Delete(aside, recursive: true);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                left += Directory.Exists(aside) ? Math.Max(1, Directory.EnumerateFiles(aside, "*", SearchOption.AllDirectories).Count()) : 0;
            }
        }
        lock (gate) {
            if (held) {
                var inPlace = 0;
                foreach (var directory in new[] { itemsDirectory, blobsDirectory, SetAsideDirectory }.Where(Directory.Exists)) {
                    foreach (var file in Directory.EnumerateFiles(directory).ToList()) {
                        TryDelete(file);
                        inPlace += File.Exists(file) ? 1 : 0;
                    }
                }
                held = inPlace > 0;
                left += inPlace;
            }
        }
        foreach (var (queue, _) in destinations) {
            var directory = DirectoryOf(queue);
            foreach (var stale in new[] { directory, queue.SetAsideDirectory }.Where(Directory.Exists)) {
                // Files here that the queue no longer lists are leftovers of a folder that could not be renamed.
                foreach (var file in Directory.EnumerateFiles(stale).ToList()) {
                    if (stale == directory && queue.Contains(IdOf(file))) {
                        continue;
                    }
                    TryDelete(file);
                    left += File.Exists(file) ? 1 : 0;
                }
            }
        }
        return left;
    }

    private const string AsidePrefix = "forget-";

    private static string DirectoryOf(DestinationQueue queue) => queue.SetAsideDirectory[..^"-set-aside".Length];

    /// <summary>{order}-{kind}-{id}.json of a destination's copy.</summary>
    private static string IdOf(string path) => Path.GetFileNameWithoutExtension(path).Split('-', 3) is { Length: 3 } parts ? parts[2] : string.Empty;

    /// <summary>One folder renamed aside and made anew, empty. False when it could not be renamed.</summary>
    private bool MoveAside(string directory) {
        try {
            if (!Directory.Exists(directory)) {
                return true;
            }
            if (Directory.EnumerateFileSystemEntries(directory).Any()) {
                Directory.Move(directory, Path.Combine(rootDirectory, AsidePrefix + Guid.NewGuid().ToString("N")));
            }
            Directory.CreateDirectory(directory);
            return true;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return false;
        }
    }

    /// <summary>
    /// Takes back one item just added, with its picture and its copies for other destinations: the account changed
    /// between the check and the add (<see cref="Sync.SyncEngine.Enqueue"/>).
    /// </summary>
    public void Discard(string itemId) {
        var suffix = "-" + SafeId(itemId) + ItemExtension;
        lock (gate) {
            foreach (var path in Directory.EnumerateFiles(itemsDirectory, "*" + suffix).ToList()) {
                TryDelete(path);
            }
            TryDelete(BlobPath(itemId));
        }
        foreach (var (queue, _) in destinations) {
            queue.Complete(itemId);
        }
    }

    /// <summary>Removes a thumbnail that was delivered (or will never be) while keeping its item.</summary>
    public void DropBlob(string itemId) {
        lock (gate) {
            TryDelete(BlobPath(itemId));
        }
    }

    private void EnforceLimits() {
        var blobs = new DirectoryInfo(blobsDirectory).GetFiles().OrderBy(f => f.LastWriteTimeUtc).ToList();
        var blobBytes = blobs.Sum(f => f.Length);

        foreach (var blob in blobs) {
            if (blobBytes <= limits.MaxBlobBytes) {
                break;
            }

            blobBytes -= blob.Length;
            TryDelete(blob.FullName);
        }

        var items = OrderedItemFiles().ToList();
        var excess = items.Count - limits.MaxItems;

        if (excess <= 0) {
            return;
        }

        foreach (var evictionClass in EvictionOrder) {
            foreach (var path in items.Where(p => ClassOf(p) == evictionClass).ToList()) {
                if (excess <= 0) {
                    return;
                }

                TryDelete(path);
                items.Remove(path);
                excess--;
            }
        }
    }

    private static string EvictionClass(IngestItem item) => item switch {
        SnapshotItem => "snapshot",
        EventItem e => "event-" + (e.Severity is Severity.Warning or Severity.Critical ? e.Severity : Severity.Info),
        FrameItem => "frame",
        SessionItem => "session",
        CommandResultItem => "commandResult",
        _ => "event-info"
    };

    private static string ClassOf(string path) {
        var name = Path.GetFileNameWithoutExtension(path);
        var parts = name.Split('-');
        // order-class[-severity]-id
        return parts.Length >= 4 && parts[1] == "event" ? $"{parts[1]}-{parts[2]}" : parts.Length >= 2 ? parts[1] : string.Empty;
    }

    private IEnumerable<string> OrderedItemFiles() =>
        Directory.EnumerateFiles(itemsDirectory, "*" + ItemExtension).Order(StringComparer.Ordinal);

    private long ReadMaxOrder() {
        var last = OrderedItemFiles().LastOrDefault();

        if (last is null) {
            return 0;
        }

        var orderText = Path.GetFileName(last).Split('-')[0];
        return long.TryParse(orderText, NumberStyles.None, CultureInfo.InvariantCulture, out var order) ? order : 0;
    }

    private string BlobPath(string itemId) => Path.Combine(blobsDirectory, SafeId(itemId) + ".bin");

    private static string SafeId(string id) => new(id.Where(c => char.IsAsciiLetterOrDigit(c) || c == '_').ToArray());

    private static IngestItem? TryRead(string path) {
        try {
            return NmJson.Deserialize<IngestItem>(File.ReadAllText(path));
        } catch (Exception) {
            return null;
        }
    }

    private static void WriteAtomic(string path, ReadOnlySpan<byte> content) {
        var temporary = path + ".tmp";

        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None)) {
            stream.Write(content);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
    }

    private void CleanupTemporaryFiles() {
        foreach (var temporary in Directory.EnumerateFiles(itemsDirectory, "*.tmp").Concat(Directory.EnumerateFiles(blobsDirectory, "*.tmp"))) {
            TryDelete(temporary);
        }
    }

    private static void TryDelete(string path) {
        try {
            File.Delete(path);
        } catch (IOException) {
        } catch (UnauthorizedAccessException) {
        }
    }
}
