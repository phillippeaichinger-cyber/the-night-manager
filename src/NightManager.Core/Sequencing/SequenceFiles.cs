using NightManager.Core.Contracts;

namespace NightManager.Core.Sequencing;

/// <summary>
/// The saved Advanced Sequences the phone can start: the .json files in NINA's default sequence folder (and one level
/// of sub-folders), newest first. The phone names a file by its path relative to that folder, never a full path, so
/// a command can't reach anything outside it.
/// </summary>
public static class SequenceFiles {
    public const int MaxFiles = 30;

    /// <summary>Sequence files, newest first. Templates (*.template.json) and NINA's own backups aren't sequences.</summary>
    /// <param name="skip">Folders that hold other things (NINA's Targets and Templates folders often sit inside it).</param>
    public static IReadOnlyList<SequenceFile> Scan(string? folder, IEnumerable<string?>? skip = null, int max = MaxFiles) {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) {
            return [];
        }
        var root = Path.GetFullPath(folder);
        var found = new List<SequenceFile>();
        try {
            var files = Directory.EnumerateFiles(root, "*.json", SearchOption.TopDirectoryOnly)
                .Concat(SafeSubfolders(root, skip).SelectMany(d => SafeFiles(d)));
            foreach (var file in files) {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".template.json", StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }
                DateTimeOffset modified;
                try {
                    modified = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
                } catch (IOException) {
                    continue;
                } catch (UnauthorizedAccessException) {
                    continue;
                }
                found.Add(new SequenceFile {
                    Name = Path.GetFileNameWithoutExtension(name),
                    Path = Path.GetRelativePath(root, file).Replace('\\', '/'),
                    ModifiedAt = new DateTimeOffset(modified.Ticks - modified.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero),
                });
            }
        } catch (IOException) {
        } catch (UnauthorizedAccessException) {
        }
        return found.OrderByDescending(f => f.ModifiedAt).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).Take(max).ToList();
    }

    /// <summary>
    /// The full path of a file the phone picked, or an exception in plain words: it must be a .json file inside the
    /// folder (no "..", no other drive) that exists.
    /// </summary>
    public static string Resolve(string? folder, string? relative) {
        if (string.IsNullOrWhiteSpace(folder)) {
            throw new InvalidOperationException("NINA has no default sequence folder set (Options → Imaging → Sequence).");
        }
        if (string.IsNullOrWhiteSpace(relative)) {
            throw new InvalidOperationException("Which sequence?");
        }
        var root = Path.GetFullPath(folder);
        var clean = relative.Trim().Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(clean)) {
            throw new InvalidOperationException("That sequence isn't in NINA's sequence folder.");
        }
        var full = Path.GetFullPath(Path.Combine(root, clean));
        var inside = full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        if (!inside || !full.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || full.EndsWith(".template.json", StringComparison.OrdinalIgnoreCase)) {
            throw new InvalidOperationException("That sequence isn't in NINA's sequence folder.");
        }
        if (!File.Exists(full)) {
            throw new InvalidOperationException($"\"{Path.GetFileNameWithoutExtension(full)}\" isn't in NINA's sequence folder any more.");
        }
        return full;
    }

    private static IEnumerable<string> SafeSubfolders(string root, IEnumerable<string?>? skip) {
        var skipped = (skip ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => Path.GetFullPath(s!).TrimEnd(Path.DirectorySeparatorChar))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        try {
            // Our own backups, and NINA's Targets / Templates folders, aren't sequences.
            return Directory.EnumerateDirectories(root)
                .Where(d => !Path.GetFileName(d).Equals("NightManager backups", StringComparison.OrdinalIgnoreCase))
                .Where(d => !skipped.Contains(Path.GetFullPath(d).TrimEnd(Path.DirectorySeparatorChar)))
                .ToList();
        } catch (IOException) {
            return [];
        } catch (UnauthorizedAccessException) {
            return [];
        }
    }

    private static IEnumerable<string> SafeFiles(string folder) {
        try {
            return Directory.EnumerateFiles(folder, "*.json", SearchOption.TopDirectoryOnly).ToList();
        } catch (IOException) {
            return [];
        } catch (UnauthorizedAccessException) {
            return [];
        }
    }
}
