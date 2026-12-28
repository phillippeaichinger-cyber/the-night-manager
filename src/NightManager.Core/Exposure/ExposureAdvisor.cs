using System.Globalization;
using NightManager.Core.Contracts;
using NightManager.Core.Json;

namespace NightManager.Core.Exposure;

/// <summary>One light sub, as the advisor remembers it (kept on the PC only).</summary>
public sealed record SubSample {
    public required DateTimeOffset At { get; init; }
    public required string Filter { get; init; }
    public required double Seconds { get; init; }
    /// <summary>Camera settings that change read noise: "gain|offset|bin|readout".</summary>
    public required string Setting { get; init; }
    public int? Gain { get; init; }
    /// <summary>Background noise of the sub, ADU (1σ).</summary>
    public required double NoiseAdu { get; init; }
    public double? GuidingRms { get; init; }
    public bool Rejected { get; init; }
    /// <summary>Stars with a clipped core in the sub's measured patches (<see cref="Analysis.Optics.StarShape"/>); null: not counted.</summary>
    public int? Sat { get; init; }
    /// <summary>Unclipped stars that would clip in a sub twice as long, and in one four times as long (the first are among the second).</summary>
    public int? Near2 { get; init; }
    public int? Near4 { get; init; }
    /// <summary>Stars the patches held, clipped ones included.</summary>
    public int? Stars { get; init; }
    /// <summary>The sub's star size (HFR in arcseconds at the zenith) when measured and the image scale is known.</summary>
    public double? Size { get; init; }
}

/// <summary>
/// Read noise per camera setting, from bias frames, dark flats and short darks (same raw units as the subs, so the
/// camera's gain in electrons is never needed: Dr Glover's criterion is a ratio of the two noises).
///
/// Two kinds of measurement are kept apart. <see cref="ReadNoisePairs"/>: from the difference of two frames, where the
/// sensor's fixed pattern cancels (<see cref="BackgroundNoise.PairNoise(FramePatches, FramePatches)"/>); used whenever
/// there is one. <see cref="ReadNoise"/>: from single frames, which count the column and pixel pattern as noise (a few
/// percent high on the cameras measured); the fallback when a setting only ever had one frame, and where every figure
/// from before pairs existed lives. Those older figures are kept and used, marked as less exact
/// (<see cref="ReadNoiseSources.Single"/>), until a pair replaces them; and when a setting's single frame is measured
/// again, the older figures for it go (<see cref="ReadNoiseOlder"/>): they came in steps of half an ADU, or half the
/// value step of a 12/14-bit camera, and would only pull the new figure back onto a step.
/// </summary>
public sealed class ExposureHistory {
    public const int SamplesKept = 600;

    public const int GuidingKept = 20000;

    private const int ReadNoiseKept = 9;

    /// <summary>2: read noise from pairs, and single frames measured between the value steps. Older files have none (0).</summary>
    public const int CurrentVersion = 2;

    public int Version { get; set; } = CurrentVersion;
    /// <summary>Settings whose single-frame figures are an older version's (set when such a file is loaded).</summary>
    public HashSet<string> ReadNoiseOlder { get; init; } = [];

    /// <summary>Single-frame measurements per setting (the only kind in files from older versions).</summary>
    public Dictionary<string, List<double>> ReadNoise { get; init; } = [];
    /// <summary>Two-frame (difference) measurements per setting. Absent in files from older versions.</summary>
    public Dictionary<string, List<double>> ReadNoisePairs { get; init; } = [];
    public List<SubSample> Subs { get; init; } = [];
    /// <summary>
    /// Every light sub's guiding, compact, for the mount's yearly record: [unix seconds, exposure, RMS″], and since the
    /// star-size fit also [star size″ (HFR at the zenith, 0 when unknown), a number for the target and filter].
    /// </summary>
    public List<double[]> Guiding { get; init; } = [];

    /// <param name="size">The sub's HFR in arcseconds at the zenith (<see cref="Analysis.LastingReference.SizeOf"/> with a known image scale), else null.</param>
    /// <param name="group">The sub's target and filter, any text: star size is only compared within one.</param>
    public void AddGuiding(DateTimeOffset at, double seconds, double rms, double? size = null, string? group = null) {
        if (!(rms > 0) || !(seconds > 0)) return;
        Guiding.Add(size is > 0 && double.IsFinite(size.Value)
            ? [at.ToUnixTimeSeconds(), Math.Round(seconds, 1), Math.Round(rms, 2), Math.Round(size.Value, 2), GroupNumber(group)]
            : [at.ToUnixTimeSeconds(), Math.Round(seconds, 1), Math.Round(rms, 2)]);
        if (Guiding.Count > GuidingKept) Guiding.RemoveRange(0, Guiding.Count - GuidingKept);
    }

    /// <summary>A small stable number for a target and filter (not the runtime's string hash, which changes at every start).</summary>
    public static int GroupNumber(string? group) {
        var hash = 17;
        foreach (var c in group ?? string.Empty) hash = unchecked(hash * 31 + c) & 0xFFFFF;
        return hash;
    }

    public IEnumerable<GuidingSample> GuidingSamples() =>
        Guiding.Where(g => g.Length >= 3).Select(g => g.Length >= 5 ? new GuidingSample((long)g[0], g[1], g[2], g[3], (int)g[4]) : new GuidingSample((long)g[0], g[1], g[2]));

    public static string SettingKey(int? gain, int? offset, int bin, string? readout) =>
        string.Join("|", gain?.ToString(CultureInfo.InvariantCulture) ?? "-", offset?.ToString(CultureInfo.InvariantCulture) ?? "-", bin.ToString(CultureInfo.InvariantCulture), readout ?? "");

    /// <summary>A single frame's noise as this setting's read noise (the fallback: see the class remarks).</summary>
    public void AddReadNoise(string setting, double noiseAdu) {
        if (!double.IsFinite(noiseAdu) || noiseAdu <= 0) return;
        // The first fresh measurement of a setting replaces an older version's figures for it.
        if (ReadNoiseOlder.Remove(setting)) ReadNoise.Remove(setting);
        Add(ReadNoise, setting, noiseAdu);
    }

    /// <summary>Read noise from the difference of two frames at this setting.</summary>
    public void AddReadNoisePair(string setting, double noiseAdu) => Add(ReadNoisePairs, setting, noiseAdu);

    private static void Add(Dictionary<string, List<double>> store, string setting, double noiseAdu) {
        if (!double.IsFinite(noiseAdu) || noiseAdu <= 0) return;
        if (!store.TryGetValue(setting, out var list)) store[setting] = list = [];
        list.Add(noiseAdu);
        if (list.Count > ReadNoiseKept) list.RemoveAt(0);
    }

    /// <summary>How many two-frame measurements this setting has.</summary>
    public int ReadNoisePairCount(string setting) => ReadNoisePairs.TryGetValue(setting, out var list) ? list.Count : 0;

    /// <summary>
    /// The setting's read noise: the middle of its two-frame measurements when it has any (three bias frames give
    /// three pairs, and one odd frame can't pull the middle one), else the middle of its single-frame ones.
    /// </summary>
    public double? ReadNoiseFor(string setting) => Middle(ReadNoisePairs, setting) ?? Middle(ReadNoise, setting);

    /// <summary>Where <see cref="ReadNoiseFor"/>'s figure comes from (<see cref="ReadNoiseSources"/>), or null without one.</summary>
    public string? ReadNoiseSourceFor(string setting) =>
        Middle(ReadNoisePairs, setting) is not null ? ReadNoiseSources.Pair : Middle(ReadNoise, setting) is not null ? ReadNoiseSources.Single : null;

    private static double? Middle(Dictionary<string, List<double>> store, string setting) {
        if (!store.TryGetValue(setting, out var list) || list.Count == 0) return null;
        var sorted = list.OrderBy(x => x).ToList();
        return sorted[sorted.Count / 2];
    }

    public void AddSub(SubSample sample) {
        Subs.Add(sample);
        if (Subs.Count > SamplesKept) Subs.RemoveRange(0, Subs.Count - SamplesKept);
    }

    public static ExposureHistory Load(string path) {
        try {
            if (!File.Exists(path)) return new();
            var json = File.ReadAllText(path);
            var history = NmJson.Deserialize<ExposureHistory>(json) ?? new();
            // A file from before versions were written has no "version": every single-frame figure in it is an older one.
            if (!json.Contains("\"version\"", StringComparison.Ordinal)) {
                history.ReadNoiseOlder.UnionWith(history.ReadNoise.Keys);
            }
            history.Version = CurrentVersion;
            return history;
        } catch (Exception) {
            return new();
        }
    }

    public void Save(string path) {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, NmJson.Serialize(this));
        File.Move(temporary, path, overwrite: true);
    }
}

/// <summary>
/// Dr Robin Glover's method for sub length. A sub's noise is the sky's own (shot) noise plus the camera's read noise,
/// added in quadrature. Read noise is paid once per sub, so short subs pay it often; once the sky's noise is large
/// next to it, longer subs gain almost nothing. Allowing read noise to add at most a share p of extra noise:
///   sky variance ≥ C × read variance, with C = 1 / ((1 + p)² − 1)   (p = 5% → C ≈ 9.8)
/// and as sky variance grows in proportion to time, the shortest good sub is
///   t_min = C × t × σ_read² / (σ_sub² − σ_read²)
/// with both noises measured in the same raw units at the same camera setting.
/// </summary>
public static class ExposureAdvisor {
    private static readonly double[] NiceSeconds = [5, 10, 15, 20, 30, 45, 60, 90, 120, 150, 180, 240, 300, 360, 420, 480, 600, 720, 900, 1200, 1800];

    public static double CFactor(double allowedPercent) => 1 / (Math.Pow(1 + allowedPercent / 100, 2) - 1);

    /// <summary>The extra noise read noise adds, percent: √(1 + σ_read² / σ_sky²) − 1.</summary>
    public static double ReadNoisePercent(double skyVariance, double readVariance) =>
        (Math.Sqrt(1 + readVariance / Math.Max(skyVariance, 1e-9)) - 1) * 100;

    /// <summary>
    /// What a sub length keeps of the night (0–1): the share of subs guiding does not spoil, times the share of the
    /// stack's signal-to-noise² that survives read noise, 1 / (1 + read variance / sky variance). The first falls with
    /// length where the mount's record says so, the second rises with it: the best length is where the product peaks,
    /// so no fixed "acceptable loss" is needed. <paramref name="readOverSky"/>: read variance over sky variance at the
    /// <paramref name="current"/> length.
    /// </summary>
    public static double Efficiency(double seconds, double current, double readOverSky, GuidingCapability? guiding) =>
        (1 - (guiding?.LossAt(seconds) ?? 0)) / (1 + readOverSky * current / seconds);

    /// <summary>
    /// The length between <paramref name="current"/> and <paramref name="target"/> that keeps the most of the night
    /// (<see cref="Efficiency"/>): the shortest of the sensible lengths within half a percent of the best.
    /// </summary>
    public static double BestSeconds(double current, double target, double readOverSky, GuidingCapability? guiding) {
        var candidates = new List<double> { current };
        candidates.AddRange(NiceSeconds.Where(n => n > current * 1.05 && n <= target * 1.001));
        var best = candidates.Max(n => Efficiency(n, current, readOverSky, guiding));
        return candidates.First(n => Efficiency(n, current, readOverSky, guiding) >= best - 0.005);
    }

    /// <summary>From this share of the brightest stars clipping, the advice says so.</summary>
    public const double SaturationCaveat = 0.10;
    /// <summary>From this share of the brightest stars clipping, the advice does not suggest that length.</summary>
    public const double SaturationCap = 0.50;
    /// <summary>The brightest stars: this share of all the stars the sub's patches hold.</summary>
    public const double BrightShare = 0.10;

    /// <summary>
    /// The share (0–1) of a sub's brightest stars (its brightest tenth) whose cores clip, at <paramref name="factor"/>
    /// times the length the subs were taken at: the median over the subs that counted them. Longer subs are read off
    /// the stars' own peaks (a star at half the clip level clips at twice the length). Shorter ones cannot be: a
    /// clipped core does not say by how much, so below 1 the figure for the current length is returned. Null without
    /// at least three subs that counted.
    /// </summary>
    public static double? SaturatedShare(IEnumerable<SubSample> subs, double factor) {
        var shares = new List<double>();
        foreach (var s in subs) {
            if (s.Sat is not int sat || s.Stars is not int stars || stars < 20) continue;
            double near2 = s.Near2 ?? 0, near4 = Math.Max(s.Near4 ?? 0, near2);
            var clipped = factor <= 1 ? sat
                : factor <= 2 ? sat + near2 * Math.Log2(factor)
                : factor <= 4 ? sat + near2 + (near4 - near2) * Math.Log2(factor / 2)
                : sat + near4;
            shares.Add(Math.Min(1, clipped / Math.Max(1, Math.Ceiling(BrightShare * stars))));
        }
        return shares.Count < 3 ? null : Median(shares);
    }

    /// <summary>
    /// A filter not imaged yet is predicted from a measured one by bandwidth (sky ∝ bandwidth). That leaves out the
    /// sky's colour (street-light lines, the Moon, airglow), the filter's own transmission and the camera's response,
    /// so the prediction is given as a range. Measured on four real rigs (docs/REPLAY-BENCH.md §10): between filters
    /// the bandwidths call equal (R, G, B; a narrowband set) the real sky rate was within this factor either way on
    /// 68 % of 646 night-pairs.
    /// </summary>
    public const double BandwidthFactorNear = 1.75;
    /// <summary>
    /// A narrowband filter predicted from a broadband one, or the reverse. Not measured against the bandwidths (the
    /// rigs' filter widths are not on record); the ratio between such a pair moved by ×2.5 from night to night on its
    /// own (68 %), which with the ×1.75 above comes to about this.
    /// </summary>
    public const double BandwidthFactorFar = 3.0;

    /// <summary>Narrowband: a line filter (under 20 nm).</summary>
    private static bool Narrow(double bandwidth) => bandwidth < 20;

    /// <param name="measuredSkyRatio">
    /// A hook for measured sky ratios ("typical for your sky": the sky rate through the second filter over the first,
    /// or null when unknown). When it answers, the bandwidth guess and its wide range are not used for that pair.
    /// Nothing supplies one yet.
    /// </param>
    public static ExposureAdviceItem Advise(ExposureHistory history, IReadOnlyDictionary<string, double> bandwidths, double? imageScale,
        DateTimeOffset now, Func<string> newId, double allowedPercent = 5, GuidingCapability? guiding = null, FleetReadNoise? typical = null,
        Func<string, string, (double Ratio, double Factor)?>? measuredSkyRatio = null) {
        var c = CFactor(allowedPercent);
        var recent = history.Subs.Where(s => now - s.At < TimeSpan.FromDays(30)).ToList();
        var filters = new List<FilterAdvice>();

        foreach (var group in recent.GroupBy(s => s.Filter)) {
            // The setting and length used most recently with this filter.
            var last = group.MaxBy(s => s.At)!;
            var same = group.Where(s => s.Setting == last.Setting && Math.Abs(s.Seconds - last.Seconds) < 0.5).ToList();
            // The mount's record this year speaks for its guiding better than one night; recent subs when there's no record.
            var rms = guiding?.MedianRms ?? Median(same.Where(s => s.GuidingRms is > 0).Select(s => s.GuidingRms!.Value));
            double? guidingRatio = rms is double r && imageScale is double scale && scale > 0 ? r / scale : null;
            double? rejectRate = same.Count >= 5 ? same.Count(s => s.Rejected) / (double)same.Count : null;
            double? bandwidth = bandwidths.TryGetValue(group.Key, out var bw) ? bw : null;
            var clipping = Round(SaturatedShare(same, 1), 2);

            // The rig's own read noise whenever it has any. Without one, the figure typical for this camera model at
            // this setting (other rigs' median, from the server): the advice then says so, and one bias frame replaces it.
            var own = history.ReadNoiseFor(last.Setting);
            var fleet = own is null ? typical?.For(last.Setting) : null;
            if ((own ?? fleet) is not double read) {
                filters.Add(new FilterAdvice {
                    Filter = group.Key, BandwidthNm = bandwidth, Status = SubLengthStatus.NeedsCalibration, CurrentSeconds = last.Seconds,
                    Gain = last.Gain, Subs = same.Count, GuidingRatio = Round(guidingRatio, 2), RejectRate = Round(rejectRate, 3),
                    ReadNoiseNeeded = true, Setting = DescribeSetting(last.Setting), SaturatedShare = clipping,
                    Summary = $"Take 3 single bias frames (or dark flats) at {DescribeSetting(last.Setting)} in NINA, so the camera's read noise can be measured. Not a master: it's an average of many, so its noise is far too low.",
                });
                continue;
            }
            var source = own is null ? ReadNoiseSources.Typical : history.ReadNoiseSourceFor(last.Setting);
            var note = own is null ? TypicalNote(typical?.Camera, last.Setting) : null;
            var noise = Median(same.Select(s => s.NoiseAdu))!.Value;
            var readVariance = read * read;
            var skyVariance = noise * noise - readVariance;
            if (same.Count < 3 || skyVariance <= readVariance * 0.05) {
                // Too few subs, or the background noise is barely above read noise: no reliable sky measurement.
                filters.Add(new FilterAdvice {
                    Filter = group.Key, BandwidthNm = bandwidth, Status = same.Count < 3 ? SubLengthStatus.NeedsCalibration : SubLengthStatus.TooShort,
                    CurrentSeconds = last.Seconds, Gain = last.Gain, Subs = same.Count, GuidingRatio = Round(guidingRatio, 2), RejectRate = Round(rejectRate, 3),
                    ReadNoisePercent = same.Count < 3 ? null : 100, SaturatedShare = clipping,
                    SubsNeeded = same.Count < 3 ? 3 - same.Count : null, Setting = DescribeSetting(last.Setting), ReadNoiseSource = source,
                    Summary = same.Count < 3 ? $"{3 - same.Count} more {(3 - same.Count == 1 ? "sub" : "subs")} with this filter at this length and the advice is ready."
                        : WithSourceNote("Read noise is most of the noise in these subs: they're far too short for this filter (or the gain is too low).", source, note),
                });
                continue;
            }
            var percent = ReadNoisePercent(skyVariance, readVariance);
            var minimum = c * last.Seconds * readVariance / skyVariance;
            var decided = Decide(group.Key, bandwidth, last, same.Count, percent, minimum, guidingRatio, rejectRate, allowedPercent, guiding, readVariance / skyVariance);
            decided = WithSaturation(decided, same, percent);
            filters.Add(decided with { ReadNoiseSource = source, Summary = Fit(WithSourceNote(decided.Summary, source, note)) });
        }

        // Filters chosen in the app but not imaged yet: predicted from a measured one by bandwidth (sky ∝ bandwidth), as a range.
        var measured = filters.Where(f => f.MinimumSeconds is not null && f.BandwidthNm is > 0).ToList();
        foreach (var (name, bandwidth) in bandwidths) {
            if (filters.Any(f => f.Filter == name) || measured.Count == 0 || bandwidth <= 0) continue;
            var reference = measured.OrderBy(f => Math.Abs(Math.Log(f.BandwidthNm!.Value / bandwidth))).First();
            var known = measuredSkyRatio?.Invoke(reference.Filter, name);
            // Sky rate through this filter over the reference's; the minimum length goes with its inverse.
            var ratio = known?.Ratio is > 0 ? known.Value.Ratio : bandwidth / reference.BandwidthNm!.Value;
            var factor = known?.Ratio is > 0 ? Math.Max(1, known.Value.Factor)
                : Narrow(bandwidth) == Narrow(reference.BandwidthNm!.Value) ? BandwidthFactorNear : BandwidthFactorFar;
            var minimum = reference.MinimumSeconds!.Value / ratio;
            double low = minimum / factor, high = minimum * factor;
            var suggested = Nice(minimum);
            // Guiding: no further than the mount's record can speak for, and not where it loses more than read noise saves.
            var held = guiding is null ? suggested : BestSeconds(NiceSeconds[0], suggested, minimum / (c * NiceSeconds[0]), guiding);
            var capped = held < suggested;
            if (capped) suggested = held;
            var range = Nice(low) < Nice(high) ? $"anywhere from {Duration(Nice(low))} to {Duration(Nice(high))}" : $"about {Duration(Nice(low))}";
            filters.Add(new FilterAdvice {
                Filter = name, BandwidthNm = bandwidth, Status = SubLengthStatus.Good, CurrentSeconds = 0, Gain = reference.Gain, Subs = 0,
                MinimumSeconds = Round(minimum, 0), MinimumLowSeconds = Round(low, 0), MinimumHighSeconds = Round(high, 0),
                SuggestedSeconds = suggested, Predicted = true,
                GuidingLoss = guiding is null ? null : Round(guiding.LossAt(suggested), 3),
                Summary = Fit(capped
                    ? $"Not imaged yet. Your sky with {reference.Filter} and the bandwidths say about {Duration(Nice(minimum))} ({range}), but from your mount's guiding this {guiding!.Period}, subs past {Duration(suggested)} would lose more to poor guiding than they gain. A few subs with this filter will settle it."
                    : known is not null
                        ? $"Not imaged yet. From your sky with {reference.Filter} and measured skies like yours, about {Duration(suggested)} at the same gain ({range})."
                        : $"Not imaged yet. From your sky with {reference.Filter} and the bandwidths, about {Duration(suggested)} at the same gain. Bandwidth is a rough guide: {range}. A few subs with this filter will settle it."),
            });
        }

        return new ExposureAdviceItem {
            Id = newId(), Timestamp = now, AllowedNoisePercent = allowedPercent, ImageScale = Round(imageScale, 3),
            Filters = filters.OrderBy(f => f.Predicted).ThenBy(f => f.Filter, StringComparer.OrdinalIgnoreCase).ToList(),
            Guiding = guiding is null ? null : new GuidingRecordSummary {
                MedianRms = guiding.MedianRms, Subs = guiding.Subs, Nights = guiding.Nights, Period = guiding.Period, SpikesPerHour = guiding.SpikesPerHour,
                MaxSeconds = OneInTen(guiding),
                Threshold = guiding.SpikeThreshold, Spoiled = guiding.Spoiled, BadNights = guiding.BadNights,
                ByLength = guiding.ByLength.Select(l => new GuidingLengthRecord { Seconds = l.Seconds, Subs = l.Subs, Spoiled = l.Spoiled, Nights = l.Nights }).ToList(),
                ThresholdFrom = guiding.ThresholdFrom, StarGrowth = guiding.StarGrowth, Seeing = guiding.Swell?.Seeing, SwellK = guiding.Swell?.K,
                SwellFitted = guiding.Swell?.Fitted, TypicalSeconds = guiding.TypicalSeconds, Persistence = guiding.Persistence,
                Joined = guiding.LossByLength.Select(l => new GuidingJoinedRecord { Seconds = l.Seconds, Loss = Math.Round(l.Loss, 3), Blocks = l.Blocks }).ToList(),
            },
        };
    }

    /// <summary>
    /// For apps from before the joined record: the longest length at which no more than 1 sub in 10 is spoiled, as far
    /// as the record can say; null when that is never reached. Not used by the advice itself.
    /// </summary>
    private static double? OneInTen(GuidingCapability guiding) {
        if (guiding.LossByLength.Count == 0 || guiding.LossByLength.All(l => l.Loss <= 0.10)) return null;
        var within = NiceSeconds.Where(n => n <= guiding.KnownTo && guiding.LossAt(n) <= 0.10).ToList();
        return within.Count > 0 ? within[^1] : NiceSeconds[0];
    }

    private static FilterAdvice Decide(string filter, double? bandwidth, SubSample last, int subs, double percent, double minimum,
        double? guidingRatio, double? rejectRate, double allowed, GuidingCapability? guiding, double readOverSky) {
        var current = last.Seconds;
        // Guiding that already swells the stars does so in every sub whatever its length; many rejects say the night can't
        // hold more. With the rig's own fit of star size against guiding, "swells" is measured; without it, coarser than a pixel.
        var growth = guiding?.StarGrowth;
        var swollen = growth is double g ? g >= GuidingCapability.SpoiledGrowth - 1 : guidingRatio is > 1.0;
        var guidingTight = swollen || rejectRate is > 0.15;
        var record = guiding is null ? "" : $"your mount's guiding this {guiding.Period} ({guiding.MedianRms:0.00}″ median over {guiding.Nights} nights)";
        string status;
        double suggested;
        string summary;
        if (percent > allowed * 1.6) {
            var target = Nice(minimum);
            suggested = target;
            if (guidingTight) {
                status = SubLengthStatus.LimitedByGuiding;
                suggested = current;
                summary = $"Read noise adds {percent:0}% at {Duration(current)}; {Duration(target)} would bring it to {allowed:0}%, "
                    + (swollen
                        ? (growth is double g2 ? $"but guiding already makes your stars about {g2 * 100:0}% bigger than they could be, so longer subs would only add more soft stars. A higher gain lowers read noise instead."
                            : "but guiding is coarser than a pixel, so longer subs would only add more elongated stars. A higher gain lowers read noise instead.")
                        : "but too many subs are already rejected at this length. A higher gain lowers read noise instead.");
            } else if (guiding is not null && BestSeconds(current, target, readOverSky, guiding) is var best && best < target) {
                if (best > current) {
                    status = SubLengthStatus.TooShort;
                    summary = $"Read noise adds {percent:0}% to every sub. {Duration(target)} would bring it to {allowed:0}%, but from {record}, poor guiding would spoil about {guiding.LossAt(target) * 100:0}% of subs that long against {guiding.LossAt(best) * 100:0}% at {Duration(best)}. {Duration(best)} keeps the most of the night; a higher gain would do the rest.";
                    suggested = best;
                } else {
                    var next = NiceSeconds.FirstOrDefault(n => n > current * 1.05, target);
                    status = SubLengthStatus.LimitedByGuiding;
                    summary = $"Read noise adds {percent:0}% at {Duration(current)}, but from {record}, longer subs would lose more to poor guiding than they gain (about {guiding.LossAt(next) * 100:0}% of {Duration(next)} subs against {guiding.LossAt(current) * 100:0}% now). A higher gain lowers read noise instead.";
                    suggested = current;
                }
            } else {
                status = SubLengthStatus.TooShort;
                summary = $"Read noise adds {percent:0}% to every sub. About {Duration(suggested)} brings it to {allowed:0}%, for a cleaner stack in the same time."
                    + (guiding is null ? "" : suggested > guiding.KnownTo
                        ? $" Your guiding record has nothing as long as that to judge by: it speaks for subs up to {Duration(guiding.KnownTo)}."
                        : $" From {record}, poor guiding would spoil about {guiding.LossAt(suggested) * 100:0}% of {Duration(suggested)} subs.");
            }
        } else if (minimum < current / 2.5 && current >= 60) {
            status = SubLengthStatus.LongerThanNeeded;
            suggested = Nice(Math.Max(minimum, current / 4));
            summary = $"The sky already drowns the read noise ({percent:0.0}% extra). {Duration(suggested)} subs would be as clean, and a satellite, gust or cloud would cost less of the night.";
        } else {
            status = SubLengthStatus.Good;
            suggested = current;
            summary = $"Read noise adds {percent:0.0}%: the sky's own noise is in charge. {Duration(current)} is a good length here.";
        }
        return new FilterAdvice {
            Filter = filter, BandwidthNm = bandwidth, Status = status, CurrentSeconds = current, Gain = last.Gain, Subs = subs,
            ReadNoisePercent = Round(percent, 1), MinimumSeconds = Round(minimum, 0), SuggestedSeconds = suggested,
            GuidingRatio = Round(guidingRatio, 2), RejectRate = Round(rejectRate, 3), Predicted = false,
            GuidingLoss = guiding is null ? null : Round(guiding.LossAt(suggested), 3), Summary = summary,
        };
    }

    /// <summary>
    /// Clipped star cores, the usual reason not to go longer: says so from <see cref="SaturationCaveat"/> of the
    /// brightest stars, and from <see cref="SaturationCap"/> holds a longer suggestion back to the longest length that
    /// stays under it (or to the current one).
    /// </summary>
    private static FilterAdvice WithSaturation(FilterAdvice advice, List<SubSample> same, double percent) {
        if (SaturatedShare(same, 1) is not double now) return advice;
        double current = advice.CurrentSeconds, suggested = advice.SuggestedSeconds ?? current;
        static string InTen(double share) => share >= 0.95 ? "nearly all" : $"about {Math.Max(1, Math.Round(share * 10)):0} in 10";
        if (suggested > current * 1.05) {
            var at = SaturatedShare(same, suggested / current) ?? now;
            if (at >= SaturationCap) {
                var held = NiceSeconds.Where(n => n > current * 1.05 && n < suggested && (SaturatedShare(same, n / current) ?? now) < SaturationCap).ToList();
                if (held.Count > 0) {
                    var to = held[^1];
                    return advice with {
                        SuggestedSeconds = to, SaturatedShare = Round(now, 2), SaturatedShareSuggested = Round(SaturatedShare(same, to / current), 2), SaturationLimited = true,
                        Summary = $"Read noise adds {percent:0}% to every sub. {Duration(suggested)} would bring it down, but {InTen(at)} of the brightest stars would clip at that length. {Duration(to)} is the better step; a few short subs can fill in the star cores.",
                    };
                }
                return advice with {
                    Status = SubLengthStatus.LimitedBySaturation, SuggestedSeconds = current, SaturatedShare = Round(now, 2), SaturatedShareSuggested = Round(now, 2), SaturationLimited = true,
                    Summary = $"Read noise adds {percent:0}% at {Duration(current)}, but {InTen(at)} of the brightest stars would clip at {Duration(suggested)} ({InTen(now)} already do). Stay at {Duration(current)}, or go longer and add a few short subs for the star cores.",
                };
            }
            return advice with {
                SaturatedShare = Round(now, 2), SaturatedShareSuggested = Round(at, 2),
                Summary = at >= SaturationCaveat ? $"{advice.Summary} At that length {InTen(at)} of the brightest stars would clip." : advice.Summary,
            };
        }
        var there = suggested < current * 0.95 ? null : (double?)now;
        return advice with {
            SaturatedShare = Round(now, 2), SaturatedShareSuggested = Round(there, 2),
            Summary = now >= SaturationCaveat ? $"{advice.Summary} {char.ToUpperInvariant(InTen(now)[0])}{InTen(now)[1..]} of the brightest stars clip at {Duration(current)}{(now >= SaturationCap ? ": shorter subs, or a few short ones beside these, would keep their cores." : ".")}" : advice.Summary,
        };
    }

    /// <summary>The server keeps at most <see cref="SummaryMax"/> characters of a summary: whole sentences are dropped from the end until it fits.</summary>
    private static string Fit(string summary) {
        while (summary.Length > SummaryMax) {
            var cut = summary.TrimEnd('.', ' ').LastIndexOf(". ", StringComparison.Ordinal);
            if (cut < 0) return summary[..SummaryMax];
            summary = summary[..(cut + 1)];
        }
        return summary;
    }

    /// <summary>What the advice adds when the read noise behind it comes from single frames.</summary>
    public const string SingleFrameNote = "Read noise here is from single frames, so it is less exact. Two bias frames at this setting fix that.";

    /// <summary>The server keeps at most this much of a summary; a longer item would be refused whole.</summary>
    private const int SummaryMax = 400;

    /// <summary>What the advice adds when the read noise behind it is other rigs' median for the camera, not this rig's.</summary>
    public static string TypicalNote(string? camera, string setting) =>
        $"Read noise here is typical for your camera ({(string.IsNullOrWhiteSpace(camera) ? "this model" : camera)}, from other rigs), not measured on yours, so treat this as a first guide. Take 3 bias frames at {DescribeSetting(setting)} and your own figure replaces it.";

    /// <summary>The summary with where its read noise came from. The source is never left out: a summary too long for both is cut to make room.</summary>
    private static string WithSourceNote(string summary, string? source, string? typicalNote = null) {
        if (source == ReadNoiseSources.Typical && typicalNote is { Length: > 0 }) {
            var room = SummaryMax - typicalNote.Length - 1;
            return room <= 0 ? typicalNote[..SummaryMax] : $"{(summary.Length <= room ? summary : summary[..(room - 1)].TrimEnd() + "…")} {typicalNote}";
        }
        return source == ReadNoiseSources.Single && summary.Length + 1 + SingleFrameNote.Length <= SummaryMax ? $"{summary} {SingleFrameNote}" : summary;
    }

    /// <summary>The nearest sensible length at or below the given one.</summary>
    public static double NiceDown(double seconds) => NiceSeconds.LastOrDefault(n => n <= seconds * 1.05, NiceSeconds[0]);

    /// <summary>The nearest sensible length at or above the given one.</summary>
    public static double Nice(double seconds) => NiceSeconds.FirstOrDefault(n => n >= seconds * 0.95, NiceSeconds[^1]);

    private static string Duration(double seconds) => seconds >= 120 && seconds % 60 == 0 ? $"{seconds / 60:0} min" : $"{seconds:0} s";

    private static double? Median(IEnumerable<double> values) {
        var list = values.OrderBy(v => v).ToList();
        return list.Count == 0 ? null : list.Count % 2 == 1 ? list[list.Count / 2] : (list[list.Count / 2 - 1] + list[list.Count / 2]) / 2;
    }

    private static double? Round(double? value, int digits) => value is double v && double.IsFinite(v) ? Math.Round(v, digits) : null;

    /// <summary>A setting key ("135|56|1|High Gain") in words: "gain 135, offset 56, bin 1, High Gain".</summary>
    public static string DescribeSetting(string setting) {
        var p = setting.Split('|');
        var parts = new List<string>();
        if (p.Length > 0 && p[0] != "-") parts.Add($"gain {p[0]}");
        if (p.Length > 1 && p[1] != "-") parts.Add($"offset {p[1]}");
        if (p.Length > 2) parts.Add($"bin {p[2]}");
        if (p.Length > 3 && p[3].Length > 0) parts.Add(p[3]);
        return parts.Count > 0 ? string.Join(", ", parts) : "this gain";
    }
}
