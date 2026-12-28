using System.Text.Json.Nodes;
using NightManager.Core.Live;

namespace NightManager.HubSoak;

/// <summary>
/// What one live lane showed over time: the merged state (sections), each section's values in the order they
/// appeared, and the guide steps. Fed either Firebase-format updates (what the plugin PATCHes to
/// <c>live/{obs}/{rig}</c>: every top-level key replaces that child, null removes it) or what a phone gets from the
/// hub (<c>state</c>, <c>tel</c>). Both use the same merge rule, which is the point of the comparison.
/// </summary>
public sealed class LiveCapture(string name) {
    private readonly object gate = new();
    private readonly Dictionary<string, string> sections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> history = new(StringComparer.Ordinal);
    private readonly SortedSet<long> steps = [];
    private StreamWriter? journal;

    public string Name { get; } = name;
    public long Updates { get; private set; }
    public long? RigTime { get; private set; }

    /// <summary>Also write every update as one JSON line (<c>{"src","m"}</c>), for <c>compare</c> later.</summary>
    public void JournalTo(string path) {
        journal = new StreamWriter(path, append: false) { AutoFlush = false };
    }

    public void Close() {
        lock (gate) {
            journal?.Dispose();
            journal = null;
        }
    }

    /// <summary>A Firebase-format update (also the <c>d</c> of a hub delta): merge it.</summary>
    public void Patch(JsonObject d) => Apply(d, replace: false, journalAs: new JsonObject { ["t"] = "tel", ["d"] = d.DeepClone() });

    /// <summary>A message from the hub's phone socket: <c>state</c> replaces, <c>tel</c> merges (a full one replaces the sections).</summary>
    public void FromHub(JsonObject message) {
        if (message["d"] is not JsonObject d) {
            return;
        }
        var type = message["t"]?.GetValue<string>();
        var full = message["full"] is JsonValue f && f.TryGetValue<bool>(out var isFull) && isFull;
        if (type is "state" or "tel") {
            Apply(d, replace: type == "state" || full, journalAs: (JsonObject)message.DeepClone());
        }
    }

    private void Apply(JsonObject d, bool replace, JsonObject journalAs) {
        lock (gate) {
            Updates++;
            journal?.WriteLine(new JsonObject { ["src"] = Name, ["m"] = journalAs }.ToJsonString());
            if (replace) {
                foreach (var gone in sections.Keys.Where(k => !d.ContainsKey(k)).ToList()) {
                    sections.Remove(gone);
                    Note(gone, "null");
                }
            }
            foreach (var (key, value) in d) {
                switch (key) {
                    case "t":
                        if (value is JsonValue t && t.TryGetValue<long>(out var ms)) RigTime = ms;
                        break;
                    case "lf":
                        break;
                    case "gs":
                    case "gh":
                        if (value is JsonArray array) {
                            foreach (var step in array) {
                                if (step is JsonArray { Count: >= 3 } s && s[0] is JsonValue at) {
                                    steps.Add(at.TryGetValue<long>(out var whole) ? whole : (long)at.GetValue<double>());
                                }
                            }
                        }
                        break;
                    default:
                        if (value is null) {
                            if (sections.Remove(key) || !history.ContainsKey(key)) Note(key, "null");
                        } else {
                            var json = Canonical(value);
                            sections[key] = json;
                            Note(key, json);
                        }
                        break;
                }
            }
        }
    }

    private void Note(string key, string json) {
        if (!history.TryGetValue(key, out var values)) {
            history[key] = values = [];
        }
        if (values.Count == 0 || values[^1] != json) {
            values.Add(json);
        }
    }

    /// <summary>Numbers as numbers (the hub rewrites 1 as 1.0 in guide steps only, but be safe): compared as parsed JSON.</summary>
    private static string Canonical(JsonNode node) => JsonNode.Parse(node.ToJsonString())!.ToJsonString();

    public IReadOnlyDictionary<string, string> Sections {
        get { lock (gate) return new Dictionary<string, string>(sections); }
    }

    public IReadOnlyDictionary<string, IReadOnlyList<string>> History {
        get { lock (gate) return history.ToDictionary(p => p.Key, p => (IReadOnlyList<string>)p.Value.ToList()); }
    }

    public IReadOnlyCollection<long> Steps {
        get { lock (gate) return steps.ToList(); }
    }

    /// <summary>Reads a journal written by <see cref="JournalTo"/> (or exported in the same shape) back into captures by source.</summary>
    public static Dictionary<string, LiveCapture> Load(IEnumerable<string> files) {
        var captures = new Dictionary<string, LiveCapture>(StringComparer.Ordinal);
        foreach (var line in files.SelectMany(File.ReadLines)) {
            if (line.Length == 0 || JsonNode.Parse(line) is not JsonObject entry || entry["m"] is not JsonObject message) {
                continue;
            }
            var source = entry["src"]?.GetValue<string>() ?? "unknown";
            if (!captures.TryGetValue(source, out var capture)) {
                captures[source] = capture = new LiveCapture(source);
            }
            capture.FromHub(message);
        }
        return captures;
    }
}

/// <summary>A live destination that only captures: stands in for the Realtime Database with a phone watching all the time.</summary>
public sealed class CaptureSink(LiveCapture capture) : ILiveSink {
    public Task<bool> SendAsync(JsonObject update, bool full, CancellationToken token) {
        capture.Patch(update);
        return Task.FromResult(true);
    }
}

public sealed record SectionDifference(string Section, int ReferenceValues, int HubValues, int MissingOnHub, string? FirstMissing);

public sealed record LiveComparison {
    public required bool FinalStateEqual { get; init; }
    public required IReadOnlyList<string> FinalDifferences { get; init; }
    public required IReadOnlyList<SectionDifference> Sections { get; init; }
    public required int ReferenceSteps { get; init; }
    public required int HubSteps { get; init; }
    /// <summary>Guide steps the reference lane carried that the hub lane never did.</summary>
    public required int StepsMissingOnHub { get; init; }
    public required int StepsOnlyOnHub { get; init; }

    public int ValuesMissingOnHub => Sections.Sum(s => s.MissingOnHub);
    public bool Equal => FinalStateEqual && ValuesMissingOnHub == 0 && StepsMissingOnHub == 0;

    public string Describe() {
        var lines = new List<string> {
            $"final state equal: {FinalStateEqual}" + (FinalDifferences.Count > 0 ? " (" + string.Join("; ", FinalDifferences.Take(5)) + ")" : ""),
            $"guide steps: reference {ReferenceSteps}, hub {HubSteps}, missing on hub {StepsMissingOnHub}, only on hub {StepsOnlyOnHub}",
        };
        lines.AddRange(Sections.Select(s => $"section {s.Section,-5} reference values {s.ReferenceValues,5}, hub values {s.HubValues,5}, missing on hub {s.MissingOnHub}"
            + (s.FirstMissing is null ? "" : $" (first: {s.FirstMissing})")));
        return string.Join(Environment.NewLine, lines);
    }
}

/// <summary>
/// Compares what the hub lane showed with a reference lane (Firebase format) for the same rig over the same time:
/// the final merged state, section by section; whether every value the reference showed for a section also appeared on
/// the hub, in the same order (the hub sends at least as often, so it may show more); and the guide steps.
/// In the soak each snapshot is handed to both lanes, so nothing may be missing. Between a real Realtime Database
/// capture and a real hub capture the two lanes sample the rig at their own instants: a few in-between values on one
/// side only are then normal, and <see cref="LiveComparison.FinalStateEqual"/> and the guide steps are the hard checks.
/// </summary>
public static class LiveComparer {
    public static LiveComparison Compare(LiveCapture reference, LiveCapture hub, long? stepsFromMs = null) {
        var a = reference.Sections;
        var b = hub.Sections;
        var differences = new List<string>();
        foreach (var key in a.Keys.Union(b.Keys).Order(StringComparer.Ordinal)) {
            a.TryGetValue(key, out var left);
            b.TryGetValue(key, out var right);
            if (left != right) {
                differences.Add($"{key}: reference {left ?? "absent"} / hub {right ?? "absent"}");
            }
        }

        var sections = new List<SectionDifference>();
        var hubHistory = hub.History;
        foreach (var (key, values) in reference.History.OrderBy(p => p.Key, StringComparer.Ordinal)) {
            hubHistory.TryGetValue(key, out var seen);
            seen ??= [];
            // Is the reference's sequence a subsequence of the hub's?
            var missing = 0;
            string? firstMissing = null;
            var at = 0;
            foreach (var value in values) {
                var found = -1;
                for (var i = at; i < seen.Count; i++) {
                    if (seen[i] == value) {
                        found = i;
                        break;
                    }
                }
                if (found < 0) {
                    // "null" for a device that was never there is not a value the hub must show.
                    if (value == "null" && !seen.Any(v => v != "null")) continue;
                    missing++;
                    firstMissing ??= value.Length > 120 ? value[..120] + "…" : value;
                } else {
                    at = found + 1;
                }
            }
            sections.Add(new SectionDifference(key, values.Count, seen.Count, missing, firstMissing));
        }

        var referenceSteps = reference.Steps.Where(s => stepsFromMs is null || s >= stepsFromMs).ToHashSet();
        var hubSteps = hub.Steps.Where(s => stepsFromMs is null || s >= stepsFromMs).ToHashSet();
        return new LiveComparison {
            FinalStateEqual = differences.Count == 0,
            FinalDifferences = differences,
            Sections = sections,
            ReferenceSteps = referenceSteps.Count,
            HubSteps = hubSteps.Count,
            StepsMissingOnHub = referenceSteps.Count(s => !hubSteps.Contains(s)),
            StepsOnlyOnHub = hubSteps.Count(s => !referenceSteps.Contains(s)),
        };
    }
}
