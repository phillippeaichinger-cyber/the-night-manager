using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace NightManager.Core.Analysis.Optics;

/// <summary>
/// A star as the plugin's detector measured it in one sub: position (pixels of the sub), its light in the fixed wide
/// aperture above the local sky (ADU), its brightest pixel above the sky, that flux's signal-to-noise, eccentricity and
/// how much glow (nebula, galaxy) it sits on.
/// </summary>
public readonly record struct MeasuredStar(double X, double Y, double ApertureFlux, double Peak, double Snr, double Eccentricity, double Glow);

/// <summary>One reference star of a target field: where it sits in the sub (pixels) and its flux (ADU) when the list was made.</summary>
public readonly record struct FieldStar(double X, double Y, double Flux);

/// <summary>
/// A target field's reference stars, kept on the PC (<see cref="FieldReferenceStore"/>): the same stars are measured in
/// every later sub of that target, filter, exposure and camera setting, so their brightness can be compared sub to sub
/// and night to night whatever else the detector finds.
/// </summary>
public sealed record FieldReference {
    /// <summary>Changes whenever the list is rebuilt: figures measured against different lists are not comparable.</summary>
    public required string Id { get; init; }
    /// <summary>Target, filter, exposure, binning, gain and offset (<see cref="FieldFlux.Key"/>).</summary>
    public required string Key { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset LastUsedAt { get; init; }
    /// <summary>The stars' median flux when the list was made (ADU): the unit the per-sub figure is reported in.</summary>
    public required double Scale { get; init; }
    /// <summary>Brightest first.</summary>
    public required IReadOnlyList<FieldStar> Stars { get; init; }
    /// <summary>How many stars qualified for the list in the sub it was made from (the list keeps the brightest of them).</summary>
    public int Qualifying { get; init; }
}

/// <summary>
/// A sub's star brightness against its field's reference stars. <paramref name="Flux"/>: the reference stars' typical
/// flux in this sub (ADU; the list's own scale times the median ratio), <paramref name="Ratio"/>: this sub against the
/// sub the list was made from, <paramref name="Stars"/> of <paramref name="Of"/> reference stars found.
/// </summary>
public sealed record FieldFluxResult(double Flux, double Ratio, int Stars, int Of, string ReferenceId);

/// <summary>
/// Star brightness that can be compared between subs (docs/STACK-VALUE.md "Transparency"). The median flux of whatever
/// stars a sub happens to show is no use for that: under thin cloud the faint stars drop out and the median of the rest
/// goes up (measured on real cloudy subs: +20 to +40 %), and blur moves it too, because stars that saturate when sharp
/// are measured when soft. So the same stars are followed instead: a list of well-exposed stars is made once per field
/// and found again in each sub by position (dithers, a re-centred frame and the half-turn of a meridian flip allowed
/// for), and the sub's figure is the median of star-by-star flux ratios, with stars that went missing counted as
/// dimmer than every star found, so losing the faint ones to cloud cannot push the figure up.
/// Pure .NET, no NINA types.
/// </summary>
public static class FieldFlux {
    /// <summary>Stars in a reference list (the brightest that qualify).</summary>
    internal const int ListSize = 80;
    /// <summary>Fewer qualifying stars than this and no list is made (a sparse or cloudy first sub).</summary>
    internal const int MinListStars = 20;
    /// <summary>A reference star's peak may be at most this share of saturation, so sharper nights don't saturate it.</summary>
    internal const double PeakHeadroom = 0.4;
    /// <summary>A reference star must be this clear of the noise, so a dimmer night still finds it.</summary>
    internal const double ListSnr = 20;
    /// <summary>The smallest group of reference stars a figure may come from, and the share of it that must be found.</summary>
    internal const int MinGroup = 20;
    internal const double MinFound = 0.7;
    /// <summary>How far a field may have moved between subs and still be recognised (pixels of the sub).</summary>
    internal const double MaxShift = 240;
    /// <summary>A star of the sub is used when its wide-aperture flux is this clear of the noise.</summary>
    internal const double MinSnr = 5;
    private const double MatchRadius = 3;
    /// <summary>
    /// A reference star's brightest pixel must hold at least this share of its light. A sharp star's holds about a tenth;
    /// far less means a defocused sub (whose stars would saturate once sharp, and then go missing from every later sub)
    /// or a faint star sitting in a bright neighbour's glow.
    /// </summary>
    internal const double MinPeakShare = 0.02;

    /// <summary>The group a field's subs must share to be compared: same target, filter, exposure and camera setting.</summary>
    public static string Key(string? target, string? filter, double? exposureSeconds, string? binning, int? gain, int? offset) => string.Join('|',
        (target ?? string.Empty).Trim().ToLowerInvariant(), (filter ?? string.Empty).Trim().ToLowerInvariant(),
        exposureSeconds?.ToString("0.###", CultureInfo.InvariantCulture) ?? string.Empty, binning ?? string.Empty,
        gain?.ToString(CultureInfo.InvariantCulture) ?? string.Empty, offset?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);

    /// <summary>The sub's good stars, one entry per star (the detector can find a bright star twice), brightest first.</summary>
    internal static List<MeasuredStar> Candidates(IEnumerable<MeasuredStar> stars) {
        var kept = new List<MeasuredStar>();
        foreach (var s in stars.Where(s => s.Glow < OpticsAnalyzer.GlowLimit && s.Eccentricity < 0.9 && s.Snr >= MinSnr && s.ApertureFlux > 0)
            .OrderByDescending(s => s.Peak)) {
            if (!kept.Any(k => Math.Abs(k.X - s.X) < 8 && Math.Abs(k.Y - s.Y) < 8)) kept.Add(s);
        }
        return kept.OrderByDescending(s => s.ApertureFlux).ToList();
    }

    /// <summary>The sub's stars fit for a reference list: round, well clear of the noise and well short of saturation; brightest first.</summary>
    internal static List<MeasuredStar> Qualifying(IEnumerable<MeasuredStar> stars, double saturation) =>
        Candidates(stars).Where(s => s.Peak <= PeakHeadroom * saturation && s.Peak >= MinPeakShare * s.ApertureFlux && s.Snr >= ListSnr && s.Eccentricity < 0.75).ToList();

    /// <summary>
    /// A reference list from one sub's stars (<see cref="StarShape.PatchStars"/>): the brightest that are round, well clear
    /// of the noise and well short of saturation. Null when the sub shows too few. <paramref name="saturation"/>: the
    /// level the detector treats as saturated, in the units of the stars' peaks.
    /// </summary>
    public static FieldReference? Build(IEnumerable<MeasuredStar> stars, int width, int height, string key, DateTimeOffset now, double saturation = 65535 * 0.85) {
        var qualifying = Qualifying(stars, saturation);
        var picked = qualifying.Take(ListSize).Select(s => new FieldStar(Math.Round(s.X, 1), Math.Round(s.Y, 1), Math.Round(s.ApertureFlux, 0))).ToList();
        if (picked.Count < MinListStars) return null;
        var fluxes = picked.Select(s => s.Flux).Order().ToList();
        var id = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(
            key + "|" + now.UtcTicks.ToString(CultureInfo.InvariantCulture) + "|" + string.Join(';', picked.Take(8).Select(s => FormattableString.Invariant($"{s.X:0},{s.Y:0},{s.Flux:0}"))))))[..8].ToLowerInvariant();
        return new FieldReference { Id = id, Key = key, Width = width, Height = height, CreatedAt = now, LastUsedAt = now, Scale = fluxes[fluxes.Count / 2], Stars = picked, Qualifying = qualifying.Count };
    }

    /// <summary>
    /// The sub's brightness against the reference stars; null when the field isn't recognised (another framing, a
    /// different frame size, too few stars: heavy cloud looks the same from here and is left to the grader's star count).
    /// </summary>
    public static FieldFluxResult? Measure(FieldReference reference, IEnumerable<MeasuredStar> stars, int width, int height) {
        if (reference.Width != width || reference.Height != height || reference.Stars.Count < MinGroup) return null;
        var current = Candidates(stars);
        if (current.Count < MinGroup) return null;
        if (Align(reference.Stars, current, width, height) is not { } map) return null;

        // Where each of this sub's stars would sit in the reference's frame.
        var placed = current.Select(s => (P: map.ToReference(s.X, s.Y), Star: s)).ToList();
        // All the list, then its brighter half, quarter... : under cloud the faint end goes first, and a figure from the
        // stars that are still found is better than none.
        for (var size = reference.Stars.Count; size >= MinGroup; size = size == MinGroup ? 0 : Math.Max(MinGroup, size / 2)) {
            var ratios = new List<double>(size);
            for (var i = 0; i < size; i++) {
                var r = reference.Stars[i];
                MeasuredStar? best = null;
                var bestDistance = MatchRadius;
                foreach (var (p, star) in placed) {
                    var d = Math.Sqrt((p.X - r.X) * (p.X - r.X) + (p.Y - r.Y) * (p.Y - r.Y));
                    if (d < bestDistance) { bestDistance = d; best = star; }
                }
                if (best is { } found) ratios.Add(found.ApertureFlux / r.Flux);
            }
            if (ratios.Count < MinFound * size) continue;
            ratios.Sort();
            // The median of the whole group, the missing stars taken as dimmer than every star found.
            var index = Math.Max(0, size / 2 - (size - ratios.Count));
            var ratio = ratios[index];
            if (!(ratio > 0) || !double.IsFinite(ratio)) return null;
            return new FieldFluxResult(Math.Round(reference.Scale * ratio, 1), Math.Round(ratio, 4), ratios.Count, size, reference.Id);
        }
        return null;
    }

    /// <summary>Reference → sub: a shift, a small turn and scale, after an optional half-turn about the frame's centre.</summary>
    internal sealed record Alignment(bool Flipped, double A, double B, double Tx, double Ty, int Width, int Height) {
        /// <summary>A star of the sub, in the reference's coordinates.</summary>
        public (double X, double Y) ToReference(double x, double y) {
            if (Flipped) { x = Width - 1 - x; y = Height - 1 - y; }
            // Inverse of x' = A·x − B·y + Tx, y' = B·x + A·y + Ty.
            double dx = x - Tx, dy = y - Ty, n = A * A + B * B;
            return ((A * dx + B * dy) / n, (-B * dx + A * dy) / n);
        }
    }

    /// <summary>
    /// Finds the sub in the reference: the shift most pairs of bright stars agree on (tried as it is and turned half
    /// round), then a least-squares shift, turn and scale from the pairs it explains (a flip or a re-centred frame leaves
    /// a turn of a tenth of a degree or so, which is pixels at the corners).
    /// </summary>
    internal static Alignment? Align(IReadOnlyList<FieldStar> reference, IReadOnlyList<MeasuredStar> current, int width, int height) {
        // Every list star against the sub's brightest few hundred: soft subs show stars that saturate when sharp, all
        // brighter than the list's, and the list must still be found among them.
        const int take = 400, bin = 4;
        Alignment? best = null;
        var bestVotes = 0;
        foreach (var flipped in new[] { false, true }) {
            var points = current.Take(take).Select(s => flipped ? (X: width - 1 - s.X, Y: height - 1 - s.Y) : (s.X, s.Y)).ToList();
            var votes = new Dictionary<(int, int), int>();
            foreach (var r in reference.Take(take)) {
                foreach (var p in points) {
                    double dx = p.X - r.X, dy = p.Y - r.Y;
                    if (Math.Abs(dx) >= MaxShift || Math.Abs(dy) >= MaxShift) continue;
                    var cell = ((int)Math.Floor(dx / bin), (int)Math.Floor(dy / bin));
                    votes[cell] = votes.GetValueOrDefault(cell) + 1;
                }
            }
            // The best 2×2 block of cells, so a shift on a cell's edge isn't split in two.
            var top = 0;
            (int I, int J) at = default;
            foreach (var (i, j) in votes.Keys) {
                for (var oi = -1; oi <= 0; oi++) {
                    for (var oj = -1; oj <= 0; oj++) {
                        var total = 0;
                        for (var u = 0; u <= 1; u++) for (var v = 0; v <= 1; v++) total += votes.GetValueOrDefault((i + oi + u, j + oj + v));
                        if (total > top) { top = total; at = (i + oi, j + oj); }
                    }
                }
            }
            if (top <= bestVotes || top < 6) continue;
            double sx = (at.I + 1) * bin, sy = (at.J + 1) * bin;
            // Two passes of the fit: pairs within a loose radius of the voted shift, then within a tight one of the fit.
            double a = 1, b = 0, tx = sx, ty = sy;
            var ok = false;
            foreach (var radius in new[] { 12.0, 4.0 }) {
                var pairs = new List<(double Rx, double Ry, double Px, double Py)>();
                foreach (var r in reference) {
                    double ex = a * r.X - b * r.Y + tx, ey = b * r.X + a * r.Y + ty;
                    var near = radius;
                    (double X, double Y)? hit = null;
                    foreach (var p in points) {
                        var d = Math.Max(Math.Abs(p.X - ex), Math.Abs(p.Y - ey));
                        if (d < near) { near = d; hit = p; }
                    }
                    if (hit is { } h) pairs.Add((r.X, r.Y, h.X, h.Y));
                }
                if (pairs.Count < 5 || Similarity(pairs) is not { } fit) { ok = false; break; }
                (a, b, tx, ty) = fit;
                ok = true;
            }
            // A turn or scale beyond a couple of percent is another framing, not this field found again.
            if (!ok || Math.Abs(Math.Sqrt(a * a + b * b) - 1) > 0.02 || Math.Abs(b) > 0.02) continue;
            bestVotes = top;
            best = new Alignment(flipped, a, b, tx, ty, width, height);
        }
        return best;
    }

    /// <summary>Least squares x' = a·x − b·y + tx, y' = b·x + a·y + ty.</summary>
    private static (double A, double B, double Tx, double Ty)? Similarity(List<(double Rx, double Ry, double Px, double Py)> pairs) {
        double n = pairs.Count, mx = pairs.Average(p => p.Rx), my = pairs.Average(p => p.Ry), mu = pairs.Average(p => p.Px), mv = pairs.Average(p => p.Py);
        double sxx = 0, sa = 0, sb = 0;
        foreach (var (rx, ry, px, py) in pairs) {
            double x = rx - mx, y = ry - my, u = px - mu, v = py - mv;
            sxx += x * x + y * y;
            sa += x * u + y * v;
            sb += x * v - y * u;
        }
        if (sxx < 1e-6 || n < 2) return null;
        double a = sa / sxx, b = sb / sxx;
        return (a, b, mu - (a * mx - b * my), mv - (b * mx + a * my));
    }
}

/// <summary>
/// The PC's reference star lists, one per field key, in one small JSON file (a list is about 2 KB; the least recently
/// used are dropped beyond <see cref="Capacity"/>). Thread-safe.
/// </summary>
public sealed class FieldReferenceStore {
    public const int Capacity = 300;
    private readonly object gate = new();
    private readonly Dictionary<string, FieldReference> references = new(StringComparer.Ordinal);

    public int Count { get { lock (gate) return references.Count; } }

    /// <summary>Set when a list was added or replaced since the last <see cref="Save"/>.</summary>
    public bool Dirty { get; private set; }

    /// <summary>
    /// This sub's brightness against its field's list. The first sub of a field with enough stars makes the list (and
    /// reads 1.0 against itself). A sub the list can't be found in leaves it alone; only when <paramref name="replaceAfterMisses"/>
    /// subs in a row miss it and this one shows about as many good stars as the sub the list came from is a new list made
    /// (the framing changed; a new id). Cloud and lost focus also hide the list, but they show few good stars, and a list
    /// made from such a sub would lose the field's clear level.
    /// </summary>
    public FieldFluxResult? Measure(string key, IReadOnlyList<MeasuredStar> stars, int width, int height, DateTimeOffset now, double saturation = 65535 * 0.85, int replaceAfterMisses = 4) {
        lock (gate) {
            if (references.TryGetValue(key, out var reference)) {
                if (FieldFlux.Measure(reference, stars, width, height) is { } found) {
                    misses.Remove(key);
                    references[key] = reference with { LastUsedAt = now };
                    return found;
                }
                var missed = misses.GetValueOrDefault(key) + 1;
                misses[key] = missed;
                if (missed < replaceAfterMisses || FieldFlux.Qualifying(stars, saturation).Count < 0.7 * Math.Max(reference.Qualifying, reference.Stars.Count)) return null;
            }
            if (FieldFlux.Build(stars, width, height, key, now, saturation) is not { } made) return null;
            misses.Remove(key);
            references[key] = made;
            Dirty = true;
            while (references.Count > Capacity) references.Remove(references.MinBy(p => p.Value.LastUsedAt).Key);
            return FieldFlux.Measure(made, stars, width, height);
        }
    }

    private readonly Dictionary<string, int> misses = new(StringComparer.Ordinal);

    /// <summary>Forgets every list (after the optics changed: stars no longer land where they did).</summary>
    public void Clear() {
        lock (gate) {
            references.Clear();
            misses.Clear();
            Dirty = true;
        }
    }

    public static FieldReferenceStore Load(string path) {
        var store = new FieldReferenceStore();
        try {
            if (File.Exists(path) && Json.NmJson.Deserialize<List<FieldReference>>(File.ReadAllText(path)) is { } list) {
                foreach (var r in list.Where(r => r?.Stars is { Count: >= FieldFlux.MinGroup } && !string.IsNullOrEmpty(r.Key))) store.references[r.Key] = r;
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
            // A lost or damaged file only means new lists (and new ids) from the next subs.
        }
        return store;
    }

    public void Save(string path) {
        string json;
        lock (gate) {
            json = Json.NmJson.Serialize(references.Values.OrderBy(r => r.Key, StringComparer.Ordinal).ToList());
            Dirty = false;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, path, overwrite: true);
    }
}
