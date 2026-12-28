using System.Security.Cryptography;
using NightManager.Core.Json;

namespace NightManager.Core.Sequencing;

/// <summary>
/// The rig's saved sequence progress (rigs/&lt;profile id&gt;/sequence-progress.json, next to its session and outbox),
/// and the Launcher's "start it after restoring" note. Every write goes to a temporary file, is flushed to the disk,
/// then replaces the old one, so a power cut leaves either the old progress or the new, never half a file.
/// </summary>
public static class SequenceProgressStore {
    public const string FileName = "sequence-progress.json";
    public const string StartAfterRestoreName = "start-after-restore.json";
    /// <summary>A note older than this is from another boot and is ignored.</summary>
    public static readonly TimeSpan StartAfterRestoreLifetime = TimeSpan.FromMinutes(30);

    public static string PathIn(string rigDirectory) => Path.Combine(rigDirectory, FileName);

    public static SavedSequenceProgress? Load(string path) {
        try {
            return File.Exists(path) ? NmJson.Deserialize<SavedSequenceProgress>(ReadShared(path)) : null;
        } catch (Exception) {
            return null;
        }
    }

    public static void Save(string path, SavedSequenceProgress progress) => WriteAtomically(path, NmJson.Serialize(progress));

    public static void Delete(string path) {
        try {
            if (File.Exists(path)) File.Delete(path);
        } catch (IOException) {
        } catch (UnauthorizedAccessException) {
        }
    }

    /// <summary>SHA-256 of the file's bytes, lower-case hex; null when it can't be read.</summary>
    public static string? HashFile(string? path) {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        } catch (Exception) {
            return null;
        }
    }

    public static DateTimeOffset? WrittenAt(string? path) {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try {
            return File.Exists(path) ? new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero) : null;
        } catch (Exception) {
            return null;
        }
    }

    /// <summary>
    /// For the Launcher: is there saved progress for this sequence that the plugin would restore? Then NINA is
    /// started without "--runsequence" and the plugin starts the sequence once its progress is back.
    /// </summary>
    public static bool UsableAtLaunch(string rigDirectory, string? sequencePath, DateTimeOffset now) {
        if (string.IsNullOrWhiteSpace(sequencePath)) return false;
        var saved = Load(PathIn(rigDirectory));
        if (saved is null || !SequenceProgressPlanner.SamePath(saved.SequencePath, sequencePath)) return false;
        if (SequenceProgressPlanner.Unusable(saved, now, saved.CarryOver) is not null) return false;
        if (saved.Done.Count + saved.Loops.Count + saved.Counts.Count == 0) return false;
        return string.Equals(HashFile(sequencePath), saved.FileHash, StringComparison.OrdinalIgnoreCase);
    }

    public static void WriteStartAfterRestore(string rigDirectory, StartAfterRestore note) =>
        WriteAtomically(Path.Combine(rigDirectory, StartAfterRestoreName), NmJson.Serialize(note));

    /// <summary>The Launcher's note for this NINA, once (it's deleted when read); null when none or stale.</summary>
    public static StartAfterRestore? TakeStartAfterRestore(string rigDirectory, DateTimeOffset now) {
        var path = Path.Combine(rigDirectory, StartAfterRestoreName);
        StartAfterRestore? note = null;
        try {
            if (File.Exists(path)) note = NmJson.Deserialize<StartAfterRestore>(ReadShared(path));
        } catch (Exception) {
        }
        Delete(path);
        return note is not null && now - note.At < StartAfterRestoreLifetime && now >= note.At - TimeSpan.FromMinutes(5) ? note : null;
    }

    private static void WriteAtomically(string path, string text) {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Environment.ProcessId + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough)) {
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }

    private static string ReadShared(string path) {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

/// <summary>Left by the Launcher: NINA was started with this sequence but not run, so its progress goes back first.</summary>
public sealed record StartAfterRestore {
    public required string SequencePath { get; init; }
    public DateTimeOffset At { get; init; }
    /// <summary>Restarting after the PC went down mid-night (otherwise a new night, progress carried over).</summary>
    public bool Resuming { get; init; }
    /// <summary>
    /// Set when NINA was restarted from the phone (docs/RESTART-NINA.md): the sequence is started only when the safety
    /// monitor doesn't say unsafe, and the outcome is written to <see cref="Startup.RestartResult"/> for the Launcher.
    /// </summary>
    public string? RestartId { get; init; }
}
