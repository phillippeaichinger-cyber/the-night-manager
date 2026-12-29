using System.Security.Cryptography;
using System.Text;

namespace NightManager.Core.Startup;

/// <summary>
/// Sequence files leave this PC as a code plus the file's name, never as a path: no drive, folder or Windows user
/// name is sent. The code is a short hash of the full path, so it stays the same from one scan to the next and
/// between the plugin and the Launcher. The PC turns a code back into the file with its own list of sequences;
/// nothing outside that list can be named.
/// </summary>
public static class SequenceCodes {
    public const string Prefix = "seq:";
    private const int HashLength = 12;

    /// <summary>What the phone is told when a plan names a file this PC doesn't list.</summary>
    public const string NotListed = "That sequence isn't in this PC's list";

    /// <summary>
    /// "seq:" + hash + "\" + file name. Apps that show the last part of a path for a file they can't find
    /// still show the file's name.
    /// </summary>
    public static string Code(string fullPath) => $"{Prefix}{Hash(fullPath)}\\{FileName(fullPath)}";

    public static bool IsCode(string? value) => value is not null && value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The full path on this PC for what a plan names: a code, or (plans saved before codes) a full path, and then
    /// only one that is in this PC's own list. Anything else gives null.
    /// </summary>
    public static string? Resolve(IEnumerable<SequenceFile> sequences, string? value) {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var wanted = value.Trim();
        if (IsCode(wanted)) {
            var hash = wanted[Prefix.Length..].Split('\\', '/')[0];
            return hash.Length != HashLength ? null : sequences.FirstOrDefault(s => string.Equals(Hash(s.Path), hash, StringComparison.OrdinalIgnoreCase))?.Path;
        }
        return sequences.FirstOrDefault(s => string.Equals(s.Path, wanted, StringComparison.OrdinalIgnoreCase))?.Path;
    }

    /// <summary>
    /// The inventory as it is sent: codes for the sequence files, no folders. With the Startup helper switched off
    /// on this PC nothing of the PC is in it: no profile, no sequence file, no NINA location, only that it is off
    /// (the app then says to switch it on at the PC, and what an earlier version sent is replaced).
    /// </summary>
    public static StartupInventory ForUpload(this StartupInventory inventory) => !inventory.LauncherEnabled ? SwitchedOff : inventory with {
        Profiles = inventory.Profiles.Select(p => p with { SequenceFolder = null, TemplatesFolder = null }).ToList(),
        Sequences = inventory.Sequences.Select(s => s with { Path = Code(s.Path) }).ToList(),
        // Shown by the app only when NINA wasn't found (so the owner sees where it was looked for).
        NinaPath = inventory.NinaFound ? FileName(inventory.NinaPath) : inventory.NinaPath,
    };

    /// <summary>A plan as it is sent: every sequence named by its code.</summary>
    public static StartupPlan ForUpload(this StartupPlan plan, IEnumerable<SequenceFile> sequences) => plan with {
        Profiles = plan.Profiles.Select(p => p with { SequencePath = Coded(sequences, p.SequencePath) }).ToList(),
    };

    /// <summary>A plan for this PC's own screens: codes turned back into the files they stand for, where listed.</summary>
    public static StartupPlan ForThisPc(this StartupPlan plan, IEnumerable<SequenceFile> sequences) => plan with {
        Profiles = plan.Profiles.Select(p => p with { SequencePath = Resolve(sequences, p.SequencePath) ?? p.SequencePath }).ToList(),
    };

    /// <summary>
    /// Whether a saved plan still names any file by something other than a code: a full path, listed on this PC or
    /// not. Such a plan is saved again with codes; a file that is no longer listed gets the code of its old path and
    /// its file name (it can't be opened, but its place in the plan and its name are kept, without the folders).
    /// </summary>
    public static bool HasPaths(this StartupPlan plan) =>
        plan.Profiles.Any(p => !string.IsNullOrWhiteSpace(p.SequencePath) && !IsCode(p.SequencePath));

    /// <summary>What is sent while the Startup helper is off: nothing about this PC. "Found" so the app shows no missing-NINA warning.</summary>
    public static StartupInventory SwitchedOff { get; } = new() { NinaFound = true, LauncherEnabled = false };

    private static string? Coded(IEnumerable<SequenceFile> sequences, string? value) {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (IsCode(value)) return value;
        // A file that isn't listed any more keeps its place in the plan, still without its folders.
        return Code(Resolve(sequences, value) ?? value);
    }

    private static string Hash(string fullPath) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath.Trim().ToLowerInvariant())))[..HashLength].ToLowerInvariant();

    /// <summary>The file's name whichever way the slashes go (this also runs in tests away from Windows).</summary>
    private static string FileName(string path) => path[(path.LastIndexOfAny(['\\', '/']) + 1)..];
}
