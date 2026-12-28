using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;

namespace NightManager.Core.Live;

/// <summary>
/// The night's guide steps, kept on the PC so the app can show the whole night's guiding the moment it opens.
/// Every step (time, RA″, Dec″ and the two pulses) and every dither goes into memory and, once a minute, onto disk
/// (a small text file per UTC day, so a NINA restart mid-night loses nothing). Finished ten-minute blocks are sent to
/// <c>night/{obs}/{rig}/{blockStartMs}</c> once each; the phone keeps what it has and asks only for newer blocks,
/// and the live lane's <c>gh</c> covers the last few minutes. About 30 KB a night per hour of guiding, sent once.
/// Thread-safe: steps come on NINA's guider thread, blocks and flushes on the plugin's timer.
/// </summary>
public sealed class NightLog {
    public static readonly TimeSpan BlockLength = TimeSpan.FromMinutes(10);
    /// <summary>Blocks stay in the cloud this long (tonight and last night), then the plugin removes them.</summary>
    public static readonly TimeSpan CloudKeep = TimeSpan.FromHours(36);
    /// <summary>Files on the PC are deleted after this.</summary>
    public static readonly TimeSpan DiskKeep = TimeSpan.FromDays(14);
    /// <summary>A block is sent this long after it ended (late steps still arriving).</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(5);
    public const int MaxSteps = 60_000;
    /// <summary>Most steps in one block sent to the cloud (10 minutes at 2 steps a second).</summary>
    public const int MaxBlockSteps = 1200;
    /// <summary>Most blocks in one send, oldest first (a long catch-up goes a few at a time, not 36 hours in one request).</summary>
    public const int MaxBlocksPerSend = 6;
    /// <summary>The live guider section's <c>dz</c> covers dithers that ended this recently (the live graph's longest window).</summary>
    public static readonly TimeSpan RecentDitherSpan = TimeSpan.FromMinutes(15);
    /// <summary>Most dithers in the live guider section's <c>dz</c> (the newest are kept).</summary>
    public const int MaxRecentDithers = 10;
    /// <summary>Once full, steps are trimmed in chunks this big (not one at a time on every step).</summary>
    private const int TrimSlack = 5000;

    private readonly object gate = new();
    private readonly string? folder;
    private readonly List<LiveGuideStep> steps = [];
    private readonly List<(long From, long To)> dithers = [];
    /// <summary>One reading a minute (temperatures, focus, altitude, weather, the live RMS), as the Firestore history point.</summary>
    private readonly List<(long T, JsonObject Sample)> samples = [];
    private readonly StringBuilder pending = new();
    /// <summary>The Realtime Database (<c>night/{obs}/{rig}</c>): the destination when none is named.</summary>
    public const string Firebase = "rtdb";
    /// <summary>The hub (dual-send): what it holds is tracked apart, so neither destination waits for the other.</summary>
    public const string Hub = "hub";

    /// <summary>
    /// Blocks each destination has (no entry until known: the first send asks it which ones it holds). One set per
    /// destination: a block is sent to each exactly once, and one being down never blocks or repeats the other.
    /// </summary>
    private readonly Dictionary<string, SortedSet<long>> held = new(StringComparer.Ordinal);

    /// <param name="folder">Where the day files go (null: memory only, for tests).</param>
    public NightLog(string? folder) {
        this.folder = folder;
    }

    public static long Ms(DateTimeOffset at) => at.ToUnixTimeMilliseconds();
    public static long BlockStart(long ms) => ms - (long)((ms % BlockLength.TotalMilliseconds + BlockLength.TotalMilliseconds) % BlockLength.TotalMilliseconds);

    public int Count {
        get { lock (gate) { return steps.Count; } }
    }

    /// <summary>The cloud's blocks are known (after <see cref="CloudHas"/>).</summary>
    public bool KnowsCloud => Knows(Firebase);

    /// <summary>This destination's blocks are known (after <see cref="CloudHas"/> for it).</summary>
    public bool Knows(string destination) {
        lock (gate) { return held.ContainsKey(destination); }
    }

    /// <summary>Forget what a destination holds (it will be asked again before anything is sent to it).</summary>
    public void Forget(string destination) {
        lock (gate) { held.Remove(destination); }
    }

    public void Add(LiveGuideStep step) {
        if (!double.IsFinite(step.Ra) || !double.IsFinite(step.Dec)) {
            return;
        }
        lock (gate) {
            if (steps.Count > 0 && step.At < steps[^1].At) {
                return; // keep it ordered (clock steps backwards are rare and not worth a sort)
            }
            steps.Add(step);
            if (steps.Count > MaxSteps + TrimSlack) {
                steps.RemoveRange(0, steps.Count - MaxSteps);
            }
            pending.Append("g,").Append(Ms(step.At).ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(F(step.Ra)).Append(',').Append(F(step.Dec)).Append(',')
                .Append(I(step.RaPulseMs)).Append(',').Append(I(step.DecPulseMs)).Append('\n');
        }
    }

    /// <summary>A dither from <paramref name="from"/> until the guider settled at <paramref name="to"/> (shaded on the chart).</summary>
    public void Dithered(DateTimeOffset from, DateTimeOffset to) {
        var a = Ms(from);
        var b = Math.Max(a, Ms(to));
        lock (gate) {
            dithers.Add((a, b));
            pending.Append("d,").Append(a.ToString(CultureInfo.InvariantCulture)).Append(',').Append(b.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }
    }

    /// <summary>The minute's readings (history-point field names; <c>t</c> is added). At most one per minute.</summary>
    public void AddSample(DateTimeOffset at, JsonObject sample) {
        var t = Ms(at);
        lock (gate) {
            if (samples.Count > 0 && t / 60_000 <= samples[^1].T / 60_000) {
                return;
            }
            sample["t"] = t;
            samples.Add((t, sample));
            pending.Append("m,").Append(t.ToString(CultureInfo.InvariantCulture)).Append(',').Append(sample.ToJsonString()).Append('\n');
        }
    }

    /// <summary>A minute's readings from the snapshot, with the Firestore history point's field names (the apps decode both alike).</summary>
    public static JsonObject SampleFrom(Contracts.ObservatorySnapshot s) {
        var o = new JsonObject();
        void Put(string key, double? value, int digits) {
            if (value is double v && double.IsFinite(v)) o[key] = Math.Round(v, digits);
        }
        if (s.Guider is { Connected: true } g) {
            Put("guidingRms", g.RmsTotal, 2);
            Put("guidingRmsRa", g.RmsRa, 2);
            Put("guidingRmsDec", g.RmsDec, 2);
        }
        if (s.Camera is { Connected: true } c) {
            Put("cameraTemp", c.Temperature, 1);
            Put("coolerPower", c.CoolerPower, 0);
        }
        if (s.Focuser is { Connected: true } f) {
            Put("focuserPosition", f.Position, 0);
            Put("focuserTemp", f.Temperature, 1);
        }
        if (s.Mount is { Connected: true } m) {
            Put("mountAltitude", m.Altitude, 1);
        }
        if (s.Weather is { Connected: true } w) {
            Put("ambientTemp", w.Temperature, 1);
            Put("humidity", w.Humidity, 0);
            Put("dewPoint", w.DewPoint, 1);
            Put("windSpeed", w.WindSpeed, 1);
            Put("windGust", w.WindGust, 1);
            Put("cloudCover", w.CloudCover, 0);
            Put("skyQuality", w.SkyQuality, 2);
            Put("rainRate", w.RainRate, 1);
            Put("skyTemp", w.SkyTemperature, 1);
        }
        if (s.Safety is { Connected: true, IsSafe: bool safe }) {
            o["isSafe"] = safe ? 1 : 0;
        }
        return o;
    }

    /// <summary>The night a moment belongs to, noon to noon UTC: "20261111" (the server and flight recorder use the same rule).</summary>
    public static string NightOf(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms - 12 * 3_600_000).UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    /// <summary>The newest step's time, or null.</summary>
    public DateTimeOffset? LastStepAt {
        get { lock (gate) { return steps.Count == 0 ? null : steps[^1].At; } }
    }

    /// <summary>
    /// The whole of one night (noon to noon UTC) as gzip'd JSON, the same blocks the database gets:
    /// <c>{v, rig, night, unit, blocks: {blockStartMs: {s, u, d, m}}}</c>. Null when the night has no steps.
    /// </summary>
    public (byte[] Bytes, DateTimeOffset From, DateTimeOffset To, int Steps)? Archive(string night, string rigId, string unit) {
        var start = DateTimeOffset.ParseExact(night, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).AddHours(12);
        var from = Ms(start);
        var to = from + 86_400_000L;
        List<LiveGuideStep> inNight;
        List<(long From, long To)> nightDithers;
        List<(long T, JsonObject Sample)> nightSamples;
        lock (gate) {
            inNight = steps.Where(x => Ms(x.At) >= from && Ms(x.At) < to).ToList();
            if (inNight.Count == 0) {
                return null;
            }
            nightDithers = dithers.Where(x => x.To >= from && x.From < to).ToList();
            nightSamples = samples.Where(x => x.T >= from && x.T < to).ToList();
        }
        // Built outside the lock: guide steps keep coming in meanwhile.
        var count = inNight.Count;
        var first = Ms(inNight[0].At);
        var last = Ms(inNight[^1].At);
        var blocks = BuildBlocks(inNight, nightDithers, nightSamples, from, to, unit, thin: false);
        var root = new JsonObject { ["v"] = 1, ["rig"] = rigId, ["night"] = night, ["unit"] = unit, ["blocks"] = blocks };
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true)) {
            var json = Encoding.UTF8.GetBytes(root.ToJsonString());
            gzip.Write(json, 0, json.Length);
        }
        return (buffer.ToArray(), DateTimeOffset.FromUnixTimeMilliseconds(first), DateTimeOffset.FromUnixTimeMilliseconds(last), count);
    }

    /// <summary>When the guide steps from <paramref name="from"/> to <paramref name="to"/> were taken (for a sub's guiding coverage).</summary>
    public IReadOnlyList<DateTimeOffset> StepTimes(DateTimeOffset from, DateTimeOffset to) {
        lock (gate) {
            var times = new List<DateTimeOffset>();
            for (var i = steps.Count - 1; i >= 0 && steps[i].At >= from; i--) {
                if (steps[i].At <= to) times.Add(steps[i].At);
            }
            times.Reverse();
            return times;
        }
    }

    /// <summary>The last <paramref name="span"/> of steps (at most <paramref name="max"/>, newest kept) for the live lane's <c>gh</c>.</summary>
    public JsonArray Recent(DateTimeOffset now, TimeSpan span, int max = 900) {
        var from = Ms(now - span);
        lock (gate) {
            var start = steps.Count;
            while (start > 0 && Ms(steps[start - 1].At) >= from && steps.Count - start < max) {
                start--;
            }
            var array = new JsonArray();
            for (var i = start; i < steps.Count; i++) {
                array.Add(Step(steps[i]));
            }
            return array;
        }
    }

    /// <summary>
    /// The finished dithers for the live guider section's <c>dz</c>: those that ended within the last
    /// <paramref name="span"/> (and did not start after <paramref name="now"/>), the newest <paramref name="max"/> of
    /// them, oldest first. The same [from, to] values the night blocks carry in <c>d</c>. A dither still under way is
    /// not here: it is recorded when the guider settles (both the PHD2 path and other guiders), so it appears then.
    /// </summary>
    public IReadOnlyList<(long From, long To)> RecentDithers(DateTimeOffset now, TimeSpan? span = null, int max = MaxRecentDithers) {
        var nowMs = Ms(now);
        var from = nowMs - (long)(span ?? RecentDitherSpan).TotalMilliseconds;
        List<(long From, long To)> recent;
        lock (gate) {
            recent = dithers.Where(x => x.To >= from && x.From <= nowMs).ToList();
        }
        // Loaded-from-disk dithers sit in front of tonight's, and two guiders' reports can interleave: order by time here.
        recent.Sort((a, b) => a.To != b.To ? a.To.CompareTo(b.To) : a.From.CompareTo(b.From));
        if (max <= 0) {
            return [];
        }
        return recent.Count > max ? recent.GetRange(recent.Count - max, max) : recent;
    }

    /// <summary>The blocks the database holds now (a shallow read when the plugin starts).</summary>
    public void CloudHas(IEnumerable<string> keys, string destination = Firebase) {
        lock (gate) {
            held[destination] = new SortedSet<long>(keys.Select(k => long.TryParse(k, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : -1).Where(v => v > 0));
        }
    }

    /// <summary>
    /// What to send to <c>night/{obs}/{rig}</c> now: finished blocks the cloud doesn't have yet (at most
    /// <paramref name="max"/>, oldest first), and nulls for blocks older than <see cref="CloudKeep"/>. Null when there's
    /// nothing to do or the cloud's blocks aren't known yet. Call <see cref="Sent"/> with the same object once the
    /// database took it.
    /// </summary>
    /// <param name="destination">Whose blocks: <see cref="Firebase"/> or <see cref="Hub"/>.</param>
    /// <param name="removeOld">Add the nulls that delete blocks older than <see cref="CloudKeep"/> (the hub prunes itself: false).</param>
    public JsonObject? DueBlocks(DateTimeOffset now, string unit, int max = MaxBlocksPerSend, string destination = Firebase, bool removeOld = true) {
        var nowMs = Ms(now);
        var oldest = nowMs - (long)CloudKeep.TotalMilliseconds;
        var length = (long)BlockLength.TotalMilliseconds;
        var startsBefore = nowMs - (long)Grace.TotalMilliseconds - length + 1;
        var update = new JsonObject();
        var missing = new List<List<LiveGuideStep>>();
        List<(long From, long To)> someDithers;
        List<(long T, JsonObject Sample)> someSamples;
        lock (gate) {
            if (!held.TryGetValue(destination, out var inCloud)) {
                return null;
            }
            if (removeOld) {
                foreach (var old in inCloud.Where(k => k < oldest)) {
                    update[old.ToString(CultureInfo.InvariantCulture)] = null;
                }
            } else {
                inCloud.RemoveWhere(k => k < oldest); // nothing to tell the destination; just stop remembering them
            }
            // Only find which blocks are missing here (no JSON yet), and copy just their steps.
            var i = 0;
            while (i < steps.Count && Ms(steps[i].At) < oldest) i++;
            while (i < steps.Count && missing.Count < max) {
                var block = BlockStart(Ms(steps[i].At));
                if (block >= startsBefore) {
                    break;
                }
                var j = i;
                while (j < steps.Count && Ms(steps[j].At) < block + length) j++;
                if (block >= BlockStart(oldest) && !inCloud.Contains(block)) {
                    missing.Add(steps.GetRange(i, j - i));
                }
                i = j;
            }
            if (missing.Count == 0) {
                return update.Count == 0 ? null : update;
            }
            var from = BlockStart(Ms(missing[0][0].At));
            var to = BlockStart(Ms(missing[^1][0].At)) + length;
            someDithers = dithers.Where(x => x.To >= from && x.From < to).ToList();
            someSamples = samples.Where(x => x.T >= from && x.T < to).ToList();
        }
        // The JSON is built outside the lock: the guider thread never waits on it.
        foreach (var run in missing) {
            foreach (var (key, value) in BuildBlocks(run, someDithers, someSamples, oldest, startsBefore, unit, thin: true).ToList()) {
                update[key] = value?.DeepClone();
            }
        }
        return update.Count == 0 ? null : update;
    }

    /// <summary>
    /// Blocks for these ordered steps whose start is at or after <paramref name="from"/> and before
    /// <paramref name="startsBefore"/>, with their dithers and minute readings (copies: no lock needed).
    /// </summary>
    private static JsonObject BuildBlocks(List<LiveGuideStep> run, List<(long From, long To)> dithers, List<(long T, JsonObject Sample)> samples,
        long from, long startsBefore, string unit, bool thin) {
        var length = (long)BlockLength.TotalMilliseconds;
        var result = new JsonObject();
        var i = 0;
        while (i < run.Count) {
            var block = BlockStart(Ms(run[i].At));
            var j = i;
            while (j < run.Count && Ms(run[j].At) < block + length) {
                j++;
            }
            if (block >= BlockStart(from) && block < startsBefore) {
                var s = new JsonArray();
                var count = j - i;
                var stride = thin && count > MaxBlockSteps ? (double)count / MaxBlockSteps : 1;
                for (double k = i; k < j; k += stride) {
                    s.Add(Step(run[(int)k]));
                }
                var value = new JsonObject { ["s"] = s, ["u"] = unit };
                var d = new JsonArray();
                foreach (var (a, b) in dithers.Where(x => x.To >= block && x.From < block + length)) {
                    d.Add(new JsonArray(a, b));
                }
                if (d.Count > 0) {
                    value["d"] = d;
                }
                var m = new JsonArray();
                foreach (var (t, sample) in samples.Where(x => x.T >= block && x.T < block + length)) {
                    m.Add(sample.DeepClone());
                }
                if (m.Count > 0) {
                    value["m"] = m;
                }
                result[block.ToString(CultureInfo.InvariantCulture)] = value;
            }
            i = j;
        }
        return result;
    }

    /// <summary>The database took this update (from <see cref="DueBlocks"/>).</summary>
    public void Sent(JsonObject update, string destination = Firebase) {
        lock (gate) {
            if (!held.TryGetValue(destination, out var inCloud)) {
                return;
            }
            foreach (var (key, value) in update) {
                if (!long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var block)) {
                    continue;
                }
                if (value is null) inCloud.Remove(block); else inCloud.Add(block);
            }
        }
    }

    /// <summary>Appends what came in since the last flush to today's file, drops what's too old to send, deletes old files.</summary>
    public void Flush(DateTimeOffset now) {
        string text;
        lock (gate) {
            var oldest = Ms(now - CloudKeep);
            var drop = steps.FindIndex(s => Ms(s.At) >= oldest);
            if (drop > 0) steps.RemoveRange(0, drop); else if (drop < 0) steps.Clear();
            dithers.RemoveAll(d => d.To < oldest);
            samples.RemoveAll(x => x.T < oldest);
            text = pending.ToString();
            pending.Clear();
        }
        if (folder is null) {
            return;
        }
        try {
            Directory.CreateDirectory(folder);
            if (text.Length > 0) {
                File.AppendAllText(DayFile(now), text);
            }
            foreach (var file in Directory.EnumerateFiles(folder, "guiding-*.txt")) {
                if (File.GetLastWriteTimeUtc(file) < now.UtcDateTime - DiskKeep) {
                    File.Delete(file);
                }
            }
        } catch (IOException) {
            // A full or locked disk: the steps stay in memory and the cloud blocks still go.
        } catch (UnauthorizedAccessException) {
        }
    }

    /// <summary>After a NINA restart: the last day and a half from disk, so tonight's blocks are complete.</summary>
    public void Load(DateTimeOffset now) {
        if (folder is null || !Directory.Exists(folder)) {
            return;
        }
        var oldest = Ms(now - CloudKeep);
        var loaded = new List<LiveGuideStep>();
        var loadedDithers = new List<(long, long)>();
        var loadedSamples = new List<(long, JsonObject)>();
        foreach (var day in new[] { now - TimeSpan.FromDays(1), now }) {
            var path = DayFile(day);
            if (!File.Exists(path)) {
                continue;
            }
            try {
                foreach (var line in File.ReadLines(path)) {
                    if (line.StartsWith("m,", StringComparison.Ordinal)) {
                        var comma = line.IndexOf(',', 2);
                        if (comma > 2 && L(line[2..comma]) is long mt && mt >= oldest) {
                            try {
                                if (JsonNode.Parse(line[(comma + 1)..]) is JsonObject sample) loadedSamples.Add((mt, sample));
                            } catch (System.Text.Json.JsonException) {
                            }
                        }
                        continue;
                    }
                    var parts = line.Split(',');
                    if (parts.Length == 6 && parts[0] == "g" && L(parts[1]) is long t && t >= oldest
                        && D(parts[2]) is double ra && D(parts[3]) is double dec) {
                        loaded.Add(new LiveGuideStep(DateTimeOffset.FromUnixTimeMilliseconds(t), ra, dec, D(parts[4]) ?? 0, D(parts[5]) ?? 0));
                    } else if (parts.Length == 3 && parts[0] == "d" && L(parts[1]) is long from && L(parts[2]) is long to && to >= oldest) {
                        loadedDithers.Add((from, to));
                    }
                }
            } catch (IOException) {
            }
        }
        lock (gate) {
            loaded.Sort((a, b) => a.At.CompareTo(b.At));
            var first = steps.Count == 0 ? DateTimeOffset.MaxValue : steps[0].At;
            steps.InsertRange(0, loaded.Where(s => s.At < first).ToList());
            if (steps.Count > MaxSteps) steps.RemoveRange(0, steps.Count - MaxSteps);
            dithers.InsertRange(0, loadedDithers);
            var firstSample = samples.Count == 0 ? long.MaxValue : samples[0].T;
            samples.InsertRange(0, loadedSamples.Where(x => x.Item1 < firstSample).OrderBy(x => x.Item1).ToList());
        }
    }

    private string DayFile(DateTimeOffset day) => Path.Combine(folder!, $"guiding-{day.UtcDateTime:yyyyMMdd}.txt");

    /// <summary>[time, RA″, Dec″, RA pulse ms, Dec pulse ms], as the live lane's <c>gs</c>.</summary>
    public static JsonArray Step(LiveGuideStep s) =>
        new(Ms(s.At), Math.Round(s.Ra, 2), Math.Round(s.Dec, 2), (int)Math.Round(s.RaPulseMs), (int)Math.Round(s.DecPulseMs));

    private static string F(double v) => Math.Round(v, 2).ToString(CultureInfo.InvariantCulture);
    private static string I(double v) => (double.IsFinite(v) ? (int)Math.Round(v) : 0).ToString(CultureInfo.InvariantCulture);
    private static long? L(string s) => long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) ? v : null;
    private static double? D(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;
}
