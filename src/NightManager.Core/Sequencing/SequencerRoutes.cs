using System.Text.Json;
using NightManager.Core.Contracts;
using NightManager.Core.Json;

namespace NightManager.Core.Sequencing;

/// <summary>
/// How the plugin reaches NINA's Advanced Sequencer through public API only. NINA hands a plugin neither the
/// sequence's root nor its factory (the catalogue of every instruction, other plugins' included), so each comes
/// from whichever public route has something to give; when none has, the phone gets one of the plain answers here.
/// </summary>
public static class SequencerRoutes {
    /// <summary>The factory arrives with NINA's "sequence starting/finished" events: not before a sequence has run.</summary>
    public const string FactoryNotYet = "Available once a sequence has run since NINA opened.";

    /// <summary>
    /// Whether a setting read from a loaded instruction goes into what the app is sent: always when the type's
    /// default is not known (NINA's factory has not been seen yet), otherwise only when it differs from that default.
    /// So the loaded sequence can be read before the first run; it is only longer then.
    /// </summary>
    public static bool KeepSetting(string valueJson, string? defaultJson) => defaultJson is null || !string.Equals(valueJson, defaultJson, StringComparison.Ordinal);

    /// <summary>Said when the loaded sequence could not be saved first: then it is not replaced.</summary>
    public const string NotBackedUp = "The current sequence could not be backed up; nothing was changed.";

    /// <summary>
    /// A backup counts only when it is on disk with something in it: NINA's save can fail without an exception.
    /// Throws <see cref="NotBackedUp"/> otherwise, before anything is replaced.
    /// </summary>
    public static void EnsureBackedUp(string path) {
        bool there;
        try {
            var file = new FileInfo(path);
            there = file.Exists && file.Length > 0;
        } catch (Exception) {
            there = false;
        }
        if (!there) {
            throw new InvalidOperationException(NotBackedUp);
        }
    }

    /// <summary>An idle sequence with no target and none of our items in it, before its first start.</summary>
    public const string RootNotYet = "Add the Night Manager trigger to this sequence, or start it once, so the phone can read it.";

    /// <summary>
    /// The first route that gives something, in the order given. A route that throws counts as having nothing
    /// (NINA's sequencer not open yet, an item whose parent is gone).
    /// </summary>
    public static T? First<T>(params Func<T?>[] routes) where T : class {
        foreach (var route in routes) {
            try {
                if (route() is { } found) {
                    return found;
                }
            } catch (Exception) {
                // next route
            }
        }
        return null;
    }
}

/// <summary>
/// The sequencer catalogue for the phone's editor, kept in the plugin's data folder each time it can be built, so
/// that before the first sequence of a session has run the last one is still there to serve.
/// </summary>
public static class SeqCatalogCache {
    private sealed record Stored(DateTimeOffset SavedAt, SeqCatalog Catalog);

    public static void Save(string path, SeqCatalog catalog, DateTimeOffset now) {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new Stored(now, catalog), NmJson.Options));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>The saved catalogue and when it was saved; null when there is none or it can't be read.</summary>
    public static (SeqCatalog Catalog, DateTimeOffset SavedAt)? Load(string path) {
        try {
            if (!File.Exists(path)) return null;
            var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(path), NmJson.Options);
            return stored?.Catalog is { Hash.Length: > 0 } catalog ? (catalog, stored.SavedAt) : null;
        } catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or NotSupportedException) {
            return null;
        }
    }

    /// <summary>What the phone is told when the saved copy is served.</summary>
    public static string FromLastSession(int items, DateTimeOffset savedAt) =>
        $"Sent the sequencer catalog from the last session ({items} items, saved {savedAt.UtcDateTime:d MMM} UTC). It is read afresh once a sequence has run since NINA opened.";
}
