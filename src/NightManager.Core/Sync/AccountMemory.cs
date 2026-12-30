using System.Text.Json;

namespace NightManager.Core.Sync;

/// <summary>
/// Which account (observatory) the data kept on this PC was collected for. One small file in the plugin's folder
/// holds the observatory last paired with and a generation that changes each time the old account's data is
/// forgotten; each profile folder notes the generation its own stores belong to. Every NINA instance on the PC
/// shares the file: the one where Unpair or pairing happened forgets for all profile folders, and each of the others
/// sees that its folder's note is behind and forgets what it still holds itself, before its next send.
/// Nothing collected for one account is ever sent under the key of another.
/// </summary>
public sealed class AccountMemory {
    public const string FileName = "account.json";
    public const string RigNoteName = "account-generation.txt";

    private static readonly object FileGate = new();
    private readonly string rootDirectory;

    public AccountMemory(string rootDirectory) {
        this.rootDirectory = rootDirectory;
    }

    private sealed record Record(string? ObservatoryId, string? Generation);

    private string RecordPath => Path.Combine(rootDirectory, FileName);

    /// <summary>The observatory this PC was last paired with or last confirmed by a check-in; null when unknown.</summary>
    public string? ObservatoryId => Read().ObservatoryId is { Length: > 0 } id ? id : null;

    /// <summary>Changes each time the old account's data is forgotten. Empty until the first time.</summary>
    public string Generation => Read().Generation ?? string.Empty;

    /// <summary>A check-in named the observatory of the current key: remembered for the next pairing. Forgets nothing.</summary>
    public void Confirm(string observatoryId) {
        if (string.IsNullOrEmpty(observatoryId)) {
            return;
        }
        lock (FileGate) {
            var record = Read();
            if (!string.Equals(record.ObservatoryId, observatoryId, StringComparison.Ordinal)) {
                Write(record with { ObservatoryId = observatoryId });
            }
        }
    }

    /// <summary>
    /// A key for this observatory is about to be used. True when what is kept must go first: the observatory is
    /// another one, or either is unknown (a pasted key, no record). The same observatory keeps its queue, so
    /// pairing again after a reinstall loses nothing.
    /// </summary>
    public bool IsAnotherAccount(string? observatoryId) =>
        observatoryId is not { Length: > 0 } || ObservatoryId is not { } known || !string.Equals(known, observatoryId, StringComparison.Ordinal);

    /// <summary>
    /// Deletes what every profile folder on this PC holds for the old account, and starts a new generation so a
    /// running NINA instance drops what it still has in hand. <paramref name="nextObservatoryId"/>: the observatory
    /// being paired with, or null (unpaired, or a pasted key).
    /// </summary>
    /// <returns>Files that could not be deleted (locked by another program); 0 when all went.</returns>
    public int Forget(string? nextObservatoryId) {
        Begin(nextObservatoryId);
        return ForgetRigs();
    }

    /// <summary>
    /// The first step of forgetting, before the key is touched: the new generation is written, so every NINA
    /// instance finds its folder behind from now on, whenever it next looks.
    /// </summary>
    public void Begin(string? nextObservatoryId) {
        lock (FileGate) {
            Write(new Record(nextObservatoryId, Guid.NewGuid().ToString("N")));
        }
    }

    /// <summary>The second step: every profile folder's queue and stores. Returns the files that could not be deleted.</summary>
    public int ForgetRigs() {
        var left = 0;
        var rigs = Path.Combine(rootDirectory, "rigs");
        if (Directory.Exists(rigs)) {
            foreach (var rig in Directory.EnumerateDirectories(rigs)) {
                left += ForgetRig(rig);
            }
        }
        return left + ForgetPlan();
    }

    /// <summary>
    /// The old account's plan flags: the next account counts as having everything until its own server answer says
    /// otherwise, or the flags of a free account would keep locking a Pro one. One file for the whole PC.
    /// </summary>
    public int ForgetPlan() => DeleteFile(Path.Combine(rootDirectory, Plans.PlanFeatures.FileName));

    /// <summary>This profile folder's stores are from before the last forgetting (another instance did it, or NINA was closed then).</summary>
    public bool RigIsBehind(string rigDirectory) => !string.Equals(ReadNote(rigDirectory), Generation, StringComparison.Ordinal);

    /// <summary>This profile folder now holds nothing from before the current generation.</summary>
    public void MarkRig(string rigDirectory) => MarkRig(rigDirectory, Generation);

    /// <summary>
    /// As above, for the generation read before the forgetting began: if the account changed once more in the
    /// meantime, the folder stays behind and is forgotten again.
    /// </summary>
    public void MarkRig(string rigDirectory, string generation) {
        Directory.CreateDirectory(rigDirectory);
        File.WriteAllText(Path.Combine(rigDirectory, RigNoteName), generation);
    }

    /// <summary>Everything one profile folder holds for an account: what waits to be sent and what is stored.</summary>
    /// <returns>Files that could not be deleted.</returns>
    public static int ForgetRig(string rigDirectory) => ForgetQueue(rigDirectory) + ForgetStores(rigDirectory);

    /// <summary>
    /// What waits to be sent (frames, previews, events, command results, recordings; items set aside; the copies for
    /// other destinations) and the answered and running command lists. Folders stay: a running instance writes into them.
    /// </summary>
    public static int ForgetQueue(string rigDirectory) =>
        DeleteFilesUnder(Path.Combine(rigDirectory, "outbox")) + DeleteAsideFolders(Path.Combine(rigDirectory, "outbox"))
        + DeleteFile(Path.Combine(rigDirectory, "processed-commands.txt"))
        + DeleteFile(Path.Combine(rigDirectory, "processed-commands.txt.running"));

    /// <summary>
    /// The session in progress, the night log, the recorder's checkpoint and night, the stored best subs, and the note
    /// that NINA's instruction list was sent (the next account hasn't had it). What the PC measured of the equipment
    /// (focus, sky, guiding) and the lists behind "Move rejected subs" and its Undo stay.
    /// </summary>
    public static int ForgetStores(string rigDirectory) =>
        DeleteFile(Path.Combine(rigDirectory, "session.json"))
        + DeleteFile(Path.Combine(rigDirectory, "session.json.tmp"))
        + DeleteFilesUnder(Path.Combine(rigDirectory, "night-log"))
        + DeleteFile(Path.Combine(rigDirectory, "recorder.json.gz"))
        + DeleteFile(Path.Combine(rigDirectory, "recorder-night.txt"))
        + DeleteFilesUnder(Path.Combine(rigDirectory, "best-full"))
        + DeleteFile(Path.Combine(rigDirectory, "catalog-hash.txt"));

    private static string ReadNote(string rigDirectory) {
        try {
            var path = Path.Combine(rigDirectory, RigNoteName);
            return File.Exists(path) ? File.ReadAllText(path).Trim() : string.Empty;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return string.Empty;
        }
    }

    private Record Read() {
        try {
            if (File.Exists(RecordPath)) {
                using var document = JsonDocument.Parse(File.ReadAllText(RecordPath));
                var root = document.RootElement;
                return new Record(Text(root, "observatoryId"), Text(root, "generation"));
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) {
        }
        return new Record(null, null);
    }

    private static string? Text(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private void Write(Record record) {
        Directory.CreateDirectory(rootDirectory);
        var temporary = RecordPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(new Dictionary<string, string?> {
            ["observatoryId"] = record.ObservatoryId, ["generation"] = record.Generation,
        }));
        File.Move(temporary, RecordPath, overwrite: true);
    }

    private static int DeleteFilesUnder(string directory) {
        try {
            if (!Directory.Exists(directory)) {
                return 0;
            }
            return Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).ToList().Sum(DeleteFile);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return 1;
        }
    }

    /// <summary>The emptied folders a running instance renamed aside (<see cref="Outbox.DurableOutbox.Forget"/>).</summary>
    private static int DeleteAsideFolders(string outbox) {
        var left = 0;
        try {
            if (Directory.Exists(outbox)) {
                foreach (var aside in Directory.EnumerateDirectories(outbox, "forget-*").ToList()) {
                    try {
                        Directory.Delete(aside, recursive: true);
                    } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                        left += Directory.Exists(aside) && Directory.EnumerateFiles(aside, "*", SearchOption.AllDirectories).Any() ? 1 : 0;
                    }
                }
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
        }
        return left;
    }

    /// <summary>0 when the file is gone, 1 when it could not be deleted.</summary>
    private static int DeleteFile(string path) {
        try {
            File.Delete(path);
            return 0;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return File.Exists(path) ? 1 : 0;
        }
    }
}
