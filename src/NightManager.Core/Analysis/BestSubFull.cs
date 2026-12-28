using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using NightManager.Core.Contracts;

namespace NightManager.Core.Analysis;

/// <summary>One sub as the best-of-the-night rule sees it.</summary>
public sealed record BestSubCandidate {
    public required string FrameId { get; init; }
    public required string Verdict { get; init; }
    public int? Score { get; init; }
    public double? Hfr { get; init; }
    public int? Stars { get; init; }
    public string? Target { get; init; }
    public string? Filter { get; init; }
    public double? ExposureSeconds { get; init; }
    public DateTimeOffset At { get; init; }
    /// <summary>The kept JPEG's size (filled in when it is saved).</summary>
    public int Width { get; init; }
    public int Height { get; init; }
}

/// <summary>
/// "Best of the night" on the PC: the same rule as the server (backend lib/bestSub.ts) and the apps. Kept subs
/// (verdict accept) beat borderline ones (marginal); rejects and ungraded frames never count. Then the highest grade
/// score, then the lowest HFR, then the most stars. The server also prefers, among its top ten, a sub that has a
/// thumbnail; the PC has every sub's picture, so it needs no such step (the two can differ only when the very best
/// sub had no thumbnail).
/// </summary>
public static class BestSubRule {
    private static int VerdictRank(string? verdict) => verdict switch {
        Verdicts.Accept => 2,
        Verdicts.Marginal => 1,
        _ => 0,
    };

    /// <summary>Whether a sub can be the night's best at all.</summary>
    public static bool Eligible(BestSubCandidate candidate) => VerdictRank(candidate.Verdict) > 0;

    /// <summary>
    /// Whether <paramref name="candidate"/> beats the current best (null: nothing yet). A tie keeps the current one,
    /// so a sub that is only as good never costs a re-encode.
    /// </summary>
    public static bool Beats(BestSubCandidate candidate, BestSubCandidate? current) {
        if (!Eligible(candidate)) return false;
        if (current is null) return true;
        var verdict = VerdictRank(candidate.Verdict).CompareTo(VerdictRank(current.Verdict));
        if (verdict != 0) return verdict > 0;
        var score = (candidate.Score ?? 0).CompareTo(current.Score ?? 0);
        if (score != 0) return score > 0;
        var ha = candidate.Hfr ?? double.PositiveInfinity;
        var hb = current.Hfr ?? double.PositiveInfinity;
        if (ha != hb) return ha < hb;
        return (candidate.Stars ?? 0) > (current.Stars ?? 0);
    }

    /// <summary>
    /// The night a moment belongs to, as the server names it ("2026-11-07"): local time (the night's UTC offset)
    /// less twelve hours, so everything from noon to the next noon is one night.
    /// </summary>
    public static string NightKey(DateTimeOffset utc, int utcOffsetMinutes) =>
        utc.UtcDateTime.AddMinutes(utcOffsetMinutes).AddHours(-12).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static readonly Regex NightPattern = new(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.CultureInvariant);

    /// <summary>A night key as sent by a phone: exactly "yyyy-MM-dd" (it becomes a file name).</summary>
    public static bool IsNightKey(string? night) => night is not null && NightPattern.IsMatch(night)
        && DateTime.TryParseExact(night, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
}

/// <summary>
/// The full-size best sub (docs/RIG-VOICE.md, "Wallpaper resolution"): at most ONE 2048 px JPEG per rig and night
/// on the PC's disk, the night's best so far. A new sub only costs an encode when it beats the kept one. Nothing is
/// uploaded during the night; a phone asks for it (a remote command, or straight over the home network). Files older
/// than <see cref="KeepDays"/> days are deleted.
/// </summary>
public sealed class BestSubStore {
    /// <summary>Long edge of the kept picture: sharp as a phone wallpaper, ~0.3–1 MB.</summary>
    public const int MaxEdge = 2048;
    public const int JpegQuality = 88;
    /// <summary>Above this the JPEG is encoded again at a lower quality (the server's upload link takes 2 MB).</summary>
    public const int MaxBytes = 1536 * 1024;
    public const int KeepDays = 14;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string folder;
    private readonly object gate = new();
    private string? night;
    private BestSubCandidate? best;

    /// <param name="folder">This rig's own folder (one per NINA profile).</param>
    public BestSubStore(string folder) {
        this.folder = folder;
    }

    public string Folder => folder;

    /// <summary>The kept best of this night (read from disk the first time: NINA may have restarted mid-night).</summary>
    public BestSubCandidate? Current(string nightKey) {
        lock (gate) {
            Load(nightKey);
            return best;
        }
    }

    /// <summary>Whether this sub should be encoded and kept (it beats the night's best so far).</summary>
    public bool ShouldKeep(BestSubCandidate candidate, string nightKey) {
        lock (gate) {
            Load(nightKey);
            return BestSubRule.Beats(candidate, best);
        }
    }

    /// <summary>
    /// Keeps the picture as the night's best (replacing the one before), unless a better one was saved meanwhile.
    /// Returns whether it was kept.
    /// </summary>
    public bool Save(BestSubCandidate candidate, string nightKey, byte[] jpeg) {
        if (!BestSubRule.IsNightKey(nightKey) || jpeg is not { Length: > 0 }) return false;
        lock (gate) {
            Load(nightKey);
            if (!BestSubRule.Beats(candidate, best)) return false;
            Directory.CreateDirectory(folder);
            WriteAtomic(ImagePath(nightKey), jpeg);
            WriteAtomic(MetaPath(nightKey), JsonSerializer.SerializeToUtf8Bytes(candidate, Json));
            best = candidate;
            return true;
        }
    }

    /// <summary>The kept picture of a night (null: the newest night kept), or null when there is none.</summary>
    public (string Night, string Path, BestSubCandidate? Meta)? Find(string? nightKey = null) {
        lock (gate) {
            if (nightKey is not null) {
                if (!BestSubRule.IsNightKey(nightKey) || !File.Exists(ImagePath(nightKey))) return null;
                return (nightKey, ImagePath(nightKey), ReadMeta(nightKey));
            }
            if (!Directory.Exists(folder)) return null;
            var newest = Directory.EnumerateFiles(folder, "*.jpg")
                .Select(p => Path.GetFileNameWithoutExtension(p))
                .Where(BestSubRule.IsNightKey)
                .OrderByDescending(n => n, StringComparer.Ordinal)
                .FirstOrDefault();
            return newest is null ? null : (newest, ImagePath(newest), ReadMeta(newest));
        }
    }

    /// <summary>Deletes kept pictures of nights older than <see cref="KeepDays"/> days. Returns how many went.</summary>
    public int Prune(DateTimeOffset now, int keepDays = KeepDays) {
        if (!Directory.Exists(folder)) return 0;
        var cutoff = now.UtcDateTime.Date.AddDays(-keepDays);
        var removed = 0;
        lock (gate) {
            foreach (var file in Directory.EnumerateFiles(folder).ToList()) {
                var name = Path.GetFileNameWithoutExtension(file);
                var old = BestSubRule.IsNightKey(name)
                    ? DateTime.ParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture) < cutoff
                    : File.GetLastWriteTimeUtc(file) < cutoff; // a stray temporary file
                if (!old) continue;
                try {
                    File.Delete(file);
                    if (file.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)) removed++;
                } catch (IOException) {
                    // in use: next time
                } catch (UnauthorizedAccessException) {
                }
                if (name == night) {
                    night = null;
                    best = null;
                }
            }
        }
        return removed;
    }

    private void Load(string nightKey) {
        if (night == nightKey) return;
        night = nightKey;
        best = BestSubRule.IsNightKey(nightKey) && File.Exists(ImagePath(nightKey)) ? ReadMeta(nightKey) : null;
    }

    private BestSubCandidate? ReadMeta(string nightKey) {
        try {
            return File.Exists(MetaPath(nightKey)) ? JsonSerializer.Deserialize<BestSubCandidate>(File.ReadAllBytes(MetaPath(nightKey)), Json) : null;
        } catch (Exception) {
            return null; // unreadable: the next good sub replaces it
        }
    }

    private string ImagePath(string nightKey) => Path.Combine(folder, nightKey + ".jpg");
    private string MetaPath(string nightKey) => Path.Combine(folder, nightKey + ".json");

    private static void WriteAtomic(string path, byte[] bytes) {
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, bytes);
        File.Move(temporary, path, overwrite: true);
    }
}
