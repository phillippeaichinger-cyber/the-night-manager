using NightManager.Core.Contracts;
using NightManager.Core.Exposure;

namespace NightManager.Core.Tests;

public class ExposureAdvisorTests {
    private static readonly DateTimeOffset Now = new(2026, 10, 15, 23, 0, 0, TimeSpan.Zero);
    private const string Setting = "100|50|1|";

    /// <summary>A frame with Gaussian noise of σ on a gradient (and a nebula-like blob and a few stars).</summary>
    private static ushort[] Frame(int w, int h, double sigma, int seed = 1) {
        var random = new Random(seed);
        var pixels = new ushort[w * h];
        for (var y = 0; y < h; y++) {
            for (var x = 0; x < w; x++) {
                var u1 = 1 - random.NextDouble();
                var u2 = random.NextDouble();
                var gauss = Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
                var gradient = 800 + 400.0 * x / w + 200.0 * y / h;
                var dx = x - w / 2.0; var dy = y - h / 2.0;
                var nebula = 600 * Math.Exp(-(dx * dx + dy * dy) / (2 * 300.0 * 300.0));
                pixels[y * w + x] = (ushort)Math.Clamp(gradient + nebula + gauss * sigma, 0, 65535);
            }
        }
        for (var s = 0; s < 60; s++) {
            int sx = random.Next(5, w - 5), sy = random.Next(5, h - 5);
            for (var y = -2; y <= 2; y++) for (var x = -2; x <= 2; x++) pixels[(sy + y) * w + sx + x] = 60000;
        }
        return pixels;
    }

    [Test]
    public void Measures_Pixel_Noise_Ignoring_Gradients_Nebulosity_And_Stars() {
        var measured = BackgroundNoise.Measure(Frame(1600, 1200, 12), 1600, 1200, bayered: false);
        Assert.That(measured, Is.Not.Null);
        Assert.That(measured!.Value.Noise, Is.EqualTo(12).Within(0.8));
    }

    private static ExposureHistory History(double readAdu, string filter, double seconds, double noiseAdu, int count = 10, double? rms = 0.6, int rejected = 0) {
        var history = new ExposureHistory();
        history.AddReadNoise(Setting, readAdu);
        for (var i = 0; i < count; i++) {
            history.AddSub(new SubSample { At = Now.AddMinutes(-i * 5), Filter = filter, Seconds = seconds, Setting = Setting, Gain = 100,
                NoiseAdu = noiseAdu, GuidingRms = rms, Rejected = i < rejected });
        }
        return history;
    }

    private static FilterAdvice Advise(ExposureHistory history, double? scale = 1.2, Dictionary<string, double>? bandwidths = null) =>
        ExposureAdvisor.Advise(history, bandwidths ?? [], scale, Now, () => "id").Filters[0];

    [Test]
    public void The_C_Factor_Matches_Dr_Glovers_Five_Percent() {
        Assert.That(ExposureAdvisor.CFactor(5), Is.EqualTo(9.76).Within(0.01));
        Assert.That(ExposureAdvisor.CFactor(10), Is.EqualTo(4.76).Within(0.01));
    }

    [Test]
    public void Short_Subs_Where_Read_Noise_Still_Shows_Are_Told_To_Go_Longer() {
        // σ_read 10, σ_sub 20: sky variance 300 = 3 × read variance → read noise adds 15.5%.
        var advice = Advise(History(10, "Ha", 60, 20));
        Assert.Multiple(() => {
            Assert.That(advice.Status, Is.EqualTo(SubLengthStatus.TooShort));
            Assert.That(advice.ReadNoisePercent, Is.EqualTo(15.5).Within(0.1));
            Assert.That(advice.MinimumSeconds, Is.EqualTo(195).Within(1));
            Assert.That(advice.SuggestedSeconds, Is.EqualTo(240));
        });
    }

    [Test]
    public void Long_Subs_Well_Past_The_Point_Are_Offered_Something_Shorter() {
        var advice = Advise(History(10, "L", 300, 60));
        Assert.Multiple(() => {
            Assert.That(advice.Status, Is.EqualTo(SubLengthStatus.LongerThanNeeded));
            Assert.That(advice.SuggestedSeconds, Is.EqualTo(90));
        });
    }

    [Test]
    public void A_Good_Length_Stays() {
        var advice = Advise(History(10, "R", 60, 40));
        Assert.That(advice.Status, Is.EqualTo(SubLengthStatus.Good));
        Assert.That(advice.SuggestedSeconds, Is.EqualTo(60));
    }

    [Test]
    public void Poor_Guiding_Or_Many_Rejects_Hold_Back_Longer_Subs() {
        Assert.That(Advise(History(10, "Ha", 60, 20, rms: 1.5), scale: 1.2).Status, Is.EqualTo(SubLengthStatus.LimitedByGuiding));
        Assert.That(Advise(History(10, "Ha", 60, 20, rejected: 3)).Status, Is.EqualTo(SubLengthStatus.LimitedByGuiding));
    }

    [Test]
    public void Without_A_Bias_Or_Dark_Flat_It_Asks_For_One() {
        var history = History(10, "Ha", 60, 20);
        history.ReadNoise.Clear();
        Assert.That(Advise(history).Status, Is.EqualTo(SubLengthStatus.NeedsCalibration));
    }

    [Test]
    public void A_Filter_Not_Imaged_Yet_Is_Predicted_From_The_Sky_Through_Another_By_Bandwidth() {
        var result = ExposureAdvisor.Advise(History(10, "L", 60, 40), new Dictionary<string, double> { ["L"] = 300, ["Ha"] = 7 }, 1.2, Now, () => "id");
        var ha = result.Filters.Single(f => f.Filter == "Ha");
        var l = result.Filters.Single(f => f.Filter == "L");
        Assert.Multiple(() => {
            Assert.That(ha.Predicted, Is.True);
            Assert.That(ha.MinimumSeconds, Is.EqualTo(l.MinimumSeconds!.Value * 300 / 7).Within(2));
        });
    }

    private static byte[] Fits(params (string Key, string Value)[] cards) {
        var text = new System.Text.StringBuilder();
        text.Append("SIMPLE  =                    T".PadRight(80));
        foreach (var (k, v) in cards) text.Append($"{k,-8}= {v}".PadRight(80));
        text.Append("END".PadRight(80));
        return System.Text.Encoding.ASCII.GetBytes(text.ToString().PadRight(2880));
    }

    [Test]
    public void Reads_Which_Calibration_Frame_A_Fits_File_Is() {
        var header = CalibrationHeader.Parse(Fits(("IMAGETYP", "'DARKFLAT'"), ("EXPTIME", "2.5"), ("GAIN", "100"), ("OFFSET", "50"), ("XBINNING", "1"), ("READOUTM", "'High Gain'")));
        Assert.Multiple(() => {
            Assert.That(header!.IsReadNoiseFrame(), Is.True);
            Assert.That(header.SettingKey, Is.EqualTo(ExposureHistory.SettingKey(100, 50, 1, "High Gain")));
        });
        Assert.That(CalibrationHeader.Parse(Fits(("IMAGETYP", "'DARK'"), ("EXPTIME", "300")))!.IsReadNoiseFrame(), Is.False);
        Assert.That(CalibrationHeader.Parse(Fits(("IMAGETYP", "'Master Bias'")))!.IsReadNoiseFrame(), Is.False);
        // A stacker that keeps "BIAS" on its master: the frame count gives it away.
        Assert.That(CalibrationHeader.Parse(Fits(("IMAGETYP", "'BIAS'"), ("NCOMBINE", "50")))!.IsReadNoiseFrame(), Is.False);
        Assert.That(CalibrationHeader.Parse(Fits(("IMAGETYP", "'Bias'"), ("STACKCNT", "30")))!.IsReadNoiseFrame(), Is.False);
        Assert.That(CalibrationHeader.Parse(Fits(("IMAGETYP", "'BIAS'"), ("NCOMBINE", "1")))!.IsReadNoiseFrame(), Is.True);
        Assert.That(CalibrationHeader.Parse(Fits(("IMAGETYP", "'LIGHT'")))!.IsReadNoiseFrame(), Is.False);
    }

    [Test]
    public void Reads_Which_Calibration_Frame_An_Xisf_File_Is() {
        var xml = """<?xml version="1.0" encoding="UTF-8"?><xisf version="1.0"><Image geometry="4656:3520:1"><FITSKeyword name="IMAGETYP" value="'BIAS'" comment=""/><FITSKeyword name="GAIN" value="200" comment=""/><FITSKeyword name="OFFSET" value="56" comment=""/><FITSKeyword name="BAYERPAT" value="'RGGB'" comment=""/></Image></xisf>""";
        var bytes = System.Text.Encoding.ASCII.GetBytes("XISF0100").Concat(new byte[8]).Concat(System.Text.Encoding.UTF8.GetBytes(xml)).ToArray();
        var header = CalibrationHeader.Parse(bytes);
        Assert.Multiple(() => {
            Assert.That(header!.ImageType, Is.EqualTo("BIAS"));
            Assert.That(header.Gain, Is.EqualTo(200));
            Assert.That(header.Bayered, Is.True);
            Assert.That(header.IsReadNoiseFrame(), Is.True);
        });
    }

    /// <summary>A season of 300 s subs over 20 nights: median 0.6″, and a share of them hit by guiding spikes.</summary>
    private static List<GuidingSample> Season(double spoiledShare, int subs = 600) {
        var list = new List<GuidingSample>();
        var start = Now.AddDays(-60).ToUnixTimeSeconds();
        for (var i = 0; i < subs; i++) {
            // Spread through the nights (a spike now and then), not bunched into whole poor nights.
            var spoiled = i * 37 % 100 < spoiledShare * 100;
            list.Add(new GuidingSample(start + i / 30 * 86400 + i % 30 * 330, 300, spoiled ? 2.5 : 0.55 + i % 7 * 0.02));
        }
        return list;
    }

    [Test]
    public void The_Record_Says_What_Longer_Subs_Would_Lose_By_Joining_Neighbours() {
        // 5 % of 5-minute subs spoiled, here and there (never two in a row): joined in pairs, a spoiled sub next to a
        // good one has RMS √((2.5² + 0.6²)/2) = 1.8″, still over the line (0.9″), so twice as many pairs are spoiled.
        var record = GuidingCapability.Assess(Season(0.05), imageScale: 1.7, Now)!;
        Assert.Multiple(() => {
            Assert.That(record.Period, Is.EqualTo("year"));
            Assert.That(record.MedianRms, Is.EqualTo(0.61).Within(0.03));
            Assert.That(record.ThresholdFrom, Is.EqualTo("rule"));
            Assert.That(record.TypicalSeconds, Is.EqualTo(300));
            Assert.That(record.LossAt(300), Is.EqualTo(0.05).Within(0.005));
            Assert.That(record.LossAt(600), Is.EqualTo(0.10).Within(0.01));
            Assert.That(record.Persistence, Is.EqualTo(1).Within(0.1));
            // Shorter than the record holds: scaled by the same power of length.
            Assert.That(record.LossAt(150), Is.EqualTo(0.025).Within(0.004));
        });
        Assert.That(GuidingCapability.Assess(Season(0.05, subs: 20), 1.7, Now), Is.Null);
    }

    [Test]
    public void A_Brief_Excursion_Is_Diluted_In_A_Longer_Sub() {
        // The same share of subs just over the line (1.0″ against 0.92″): joined with a good neighbour the pair is at
        // √((1.0² + 0.6²)/2) = 0.82″, under it. Longer subs lose less, which a spike rate could never say.
        var list = Season(0.05).Select(s => s.Rms > 2 ? s with { Rms = 1.0 } : s).ToList();
        var record = GuidingCapability.Assess(list, imageScale: 0.5, Now)!;
        Assert.Multiple(() => {
            Assert.That(record.LossAt(300), Is.EqualTo(0.05).Within(0.005));
            Assert.That(record.LossAt(600), Is.EqualTo(0));
            Assert.That(record.LossAt(1200), Is.EqualTo(0));
        });
    }

    [Test]
    public void A_Stretch_Of_Poor_Guiding_Costs_The_Same_Share_At_Any_Length() {
        // Poor guiding in runs of six subs (half an hour of wind): joined blocks are spoiled as often as single subs.
        var list = new List<GuidingSample>();
        var start = Now.AddDays(-60).ToUnixTimeSeconds();
        for (var i = 0; i < 1200; i++) {
            list.Add(new GuidingSample(start + i / 48 * 86400 + i % 48 * 330, 300, i % 48 is >= 12 and < 18 ? 2.5 : 0.6));
        }
        var record = GuidingCapability.Assess(list, imageScale: 1.0, Now)!;
        Assert.Multiple(() => {
            Assert.That(record.LossAt(300), Is.EqualTo(0.125).Within(0.01));
            Assert.That(record.LossAt(600), Is.EqualTo(0.125).Within(0.02));
            Assert.That(record.Persistence, Is.EqualTo(0).Within(0.15));
        });
    }

    /// <summary>Subs whose star size follows size² = seeing² + k·RMS², in groups (a night of one target and filter) with their own seeing.</summary>
    private static List<GuidingSample> Swelling(double k, int nights = 12, double noise = 0.02) {
        var random = new Random(4);
        var list = new List<GuidingSample>();
        var start = Now.AddDays(-40).ToUnixTimeSeconds();
        for (var night = 0; night < nights; night++) {
            var seeing = 1.8 + 0.1 * (night % 5);
            for (var i = 0; i < 40; i++) {
                var rms = 0.5 + 0.05 * (i % 9) + (i % 13 == 0 ? 1.5 : 0);
                var size = Math.Sqrt(seeing * seeing + k * rms * rms) * (1 + noise * (random.NextDouble() - 0.5));
                list.Add(new GuidingSample(start + night * 86400 + i * 330, 300, rms, size, 7));
            }
        }
        return list;
    }

    [Test]
    public void The_Rigs_Own_Subs_Say_Where_Guiding_Starts_To_Swell_The_Stars() {
        var swell = GuidingSwell.Fit(Swelling(0.4))!;
        Assert.Multiple(() => {
            Assert.That(swell.Fitted, Is.True);
            Assert.That(swell.K, Is.EqualTo(0.4).Within(0.05));
            Assert.That(swell.Seeing, Is.EqualTo(2.0).Within(0.15));
            // Stars 15 % bigger than perfect guiding gives: RMS = seeing × √((1.15² − 1) / k).
            Assert.That(swell.RmsFor(1.15), Is.EqualTo(swell.Seeing * Math.Sqrt(0.3225 / swell.K)).Within(0.01));
            Assert.That(swell.Growth(swell.RmsFor(1.15)), Is.EqualTo(1.15).Within(0.001));
        });
        // The record's threshold then comes from the stars, not from 1.5 × the median.
        var record = GuidingCapability.Assess(Swelling(0.4), imageScale: 1.0, Now)!;
        Assert.Multiple(() => {
            Assert.That(record.ThresholdFrom, Is.EqualTo("stars"));
            Assert.That(record.SpikeThreshold, Is.EqualTo(swell.RmsFor(1.15)).Within(0.02));
            Assert.That(record.StarGrowth, Is.GreaterThan(0).And.LessThan(0.05));
        });
    }

    [Test]
    public void A_Fit_Above_What_Guiding_Alone_Can_Do_Or_Not_Well_Determined_Falls_Back_To_The_Theory() {
        // Seeing and wind move the guide star and swell the stars together: k cannot be more than 0.693 from guiding.
        Assert.That(GuidingSwell.Fit(Swelling(1.4))!.K, Is.EqualTo(GuidingSwell.TheoryK));
        // Too few subs: the theory's k, and it says so.
        var thin = GuidingSwell.Fit(Swelling(0.4, nights: 2))!;
        Assert.Multiple(() => {
            Assert.That(thin.Fitted, Is.False);
            Assert.That(thin.K, Is.EqualTo(GuidingSwell.TheoryK));
        });
        // Enough subs but only four nights of them: still not this rig's own answer.
        Assert.That(GuidingSwell.Fit(Swelling(0.4, nights: 4))!.Fitted, Is.False);
        // No star sizes at all: no fit.
        Assert.That(GuidingSwell.Fit(Season(0.05)), Is.Null);
    }

    [Test]
    public void The_Guiding_Record_Keeps_Star_Size_And_Still_Reads_Older_Rows() {
        var history = new ExposureHistory();
        history.Guiding.Add([Now.ToUnixTimeSeconds() - 600, 300, 0.7]);
        history.AddGuiding(Now, 300, 0.8, size: 2.31, group: "Sh2 119|H");
        history.AddGuiding(Now.AddMinutes(5), 300, 0.9);
        var samples = history.GuidingSamples().ToList();
        Assert.Multiple(() => {
            Assert.That(samples, Has.Count.EqualTo(3));
            Assert.That(samples[0].Size, Is.EqualTo(0));
            Assert.That(samples[1].Size, Is.EqualTo(2.31));
            Assert.That(samples[1].Group, Is.EqualTo(ExposureHistory.GroupNumber("Sh2 119|H")));
            Assert.That(history.Guiding[2], Has.Length.EqualTo(3));
        });
        var again = NightManager.Core.Json.NmJson.Deserialize<ExposureHistory>(NightManager.Core.Json.NmJson.Serialize(history))!;
        Assert.That(again.GuidingSamples().Select(g => g.Size), Is.EqualTo(new[] { 0, 2.31, 0 }));
    }

    [Test]
    public void The_Record_Says_What_Happened_At_Each_Length_And_Leaves_Poor_Nights_Out_Of_The_Estimate() {
        // 20 nights of 180 s and 900 s subs, 2% spoiled here and there; two nights windy throughout.
        var list = new List<GuidingSample>();
        var start = Now.AddDays(-60).ToUnixTimeSeconds();
        for (var night = 0; night < 20; night++) {
            for (var i = 0; i < 30; i++) {
                var windy = night is 3 or 11;
                var spike = (night * 30 + i) % 50 == 0;
                list.Add(new GuidingSample(start + night * 86400 + i * 600, i % 2 == 0 ? 180 : 900, windy || spike ? 2.5 : 0.5));
            }
        }
        var record = GuidingCapability.Assess(list, imageScale: 0.78, Now)!;
        Assert.Multiple(() => {
            Assert.That(record.BadNights, Is.EqualTo(2));
            Assert.That(record.ByLength.Select(l => l.Seconds), Is.EqualTo(new[] { 180.0, 900.0 }));
            Assert.That(record.ByLength.Sum(l => l.Subs), Is.EqualTo(600));
            Assert.That(record.Spoiled, Is.EqualTo(record.ByLength.Sum(l => l.Spoiled)));
            // The two windy nights (60 subs) are in the record but not in the loss: about 2% of the rest.
            Assert.That(record.Spoiled, Is.GreaterThanOrEqualTo(60));
            Assert.That(record.LossAt(180), Is.LessThan(0.05));
        });
    }

    [Test]
    public void A_Longer_Suggestion_Goes_Where_The_Night_Keeps_The_Most() {
        // Read noise wants far longer subs (σ_read 10, σ_sub 12 at 300 s: 30 min is the longest offered). A mount whose spoiled subs come singly loses twice
        // the share at twice the length: the read noise saved is worth more, and the advice says what it costs.
        var history = History(10, "Ha", 300, 12);
        var guiding = GuidingCapability.Assess(Season(0.05), 1.7, Now);
        var advice = ExposureAdvisor.Advise(history, new Dictionary<string, double>(), 1.7, Now, () => "id", guiding: guiding).Filters[0];
        Assert.Multiple(() => {
            Assert.That(advice.Status, Is.EqualTo(SubLengthStatus.TooShort));
            Assert.That(advice.SuggestedSeconds, Is.GreaterThan(300));
            Assert.That(advice.GuidingLoss, Is.EqualTo(guiding!.LossAt(advice.SuggestedSeconds!.Value)).Within(0.001));
            Assert.That(advice.Summary, Does.Contain("poor guiding"));
            Assert.That(advice.Summary.Length, Is.LessThanOrEqualTo(400));
            // The suggestion is the length of best efficiency among the sensible ones up to Glover's.
            var read = 100.0 / (144 - 100);
            Assert.That(advice.SuggestedSeconds, Is.EqualTo(ExposureAdvisor.BestSeconds(300, 1800, read, guiding)));
        });
        // A mount that loses a third of its 5-minute subs to excursions big enough (8″) to spoil any longer sub that
        // holds one, where read noise is a smaller matter (σ_sub 14): longer subs would lose more than they gain.
        var held = ExposureAdvisor.Advise(History(10, "Ha", 300, 14), new Dictionary<string, double>(), 1.7, Now, () => "id", guiding: GuidingCapability.Assess(Season(0.34).Select(g => g.Rms > 2 ? g with { Rms = 8 } : g).ToList(), 1.7, Now)).Filters[0];
        Assert.That(held.Status, Is.EqualTo(SubLengthStatus.LimitedByGuiding));
        Assert.That(held.SuggestedSeconds, Is.EqualTo(300));
    }

    [Test]
    public void Efficiency_Weighs_Read_Noise_Against_Subs_Lost() {
        // No guiding record: longer is always better for read noise, and Glover's length is the answer.
        Assert.That(ExposureAdvisor.BestSeconds(60, 300, 1.0, null), Is.EqualTo(300));
        Assert.That(ExposureAdvisor.Efficiency(60, 60, 1.0, null), Is.EqualTo(0.5).Within(1e-9));
        Assert.That(ExposureAdvisor.Efficiency(120, 60, 1.0, null), Is.EqualTo(1 / 1.5).Within(1e-9));
    }

    private static ExposureHistory WithStars(ExposureHistory history, int sat, int near2, int near4, int stars = 1000) {
        var subs = history.Subs.Select(s => s with { Sat = sat, Near2 = near2, Near4 = near4, Stars = stars }).ToList();
        history.Subs.Clear();
        history.Subs.AddRange(subs);
        return history;
    }

    [Test]
    public void Saturated_Stars_Hold_A_Longer_Suggestion_Back() {
        // The brightest tenth of 1000 stars is 100. 5 clip now, 20 more would at twice the length, 70 at four times.
        var samples = WithStars(History(10, "L", 60, 20), 5, 20, 70).Subs;
        Assert.Multiple(() => {
            Assert.That(ExposureAdvisor.SaturatedShare(samples, 1), Is.EqualTo(0.05).Within(1e-9));
            Assert.That(ExposureAdvisor.SaturatedShare(samples, 2), Is.EqualTo(0.25).Within(1e-9));
            Assert.That(ExposureAdvisor.SaturatedShare(samples, 4), Is.EqualTo(0.75).Within(1e-9));
            Assert.That(ExposureAdvisor.SaturatedShare(samples, 0.5), Is.EqualTo(0.05).Within(1e-9));
            Assert.That(ExposureAdvisor.SaturatedShare(History(10, "L", 60, 20).Subs, 1), Is.Null);
        });
        // σ_read 10, σ_sub 20 at 60 s: Glover wants about 195 s → 4 min, where 75 of 100 would clip; 3 min: 54; 150 s: 41.
        var held = Advise(WithStars(History(10, "L", 60, 20), 5, 20, 70));
        Assert.Multiple(() => {
            Assert.That(held.SaturationLimited, Is.True);
            Assert.That(held.Status, Is.EqualTo(SubLengthStatus.TooShort));
            Assert.That(held.SuggestedSeconds, Is.EqualTo(150));
            Assert.That(held.SaturatedShare, Is.EqualTo(0.05));
            Assert.That(held.SaturatedShareSuggested, Is.LessThan(0.5));
            Assert.That(held.Summary, Does.Contain("clip"));
        });
        // Most of the brightest already clip: nothing longer is suggested, and it has its own status.
        var stuck = Advise(WithStars(History(10, "L", 60, 20), 60, 30, 40));
        Assert.Multiple(() => {
            Assert.That(stuck.Status, Is.EqualTo(SubLengthStatus.LimitedBySaturation));
            Assert.That(stuck.SuggestedSeconds, Is.EqualTo(60));
        });
        // A few would clip: the longer length stands, with a word about it. None counted: nothing said.
        var noted = Advise(WithStars(History(10, "L", 60, 20), 2, 10, 20));
        Assert.Multiple(() => {
            Assert.That(noted.SuggestedSeconds, Is.EqualTo(240));
            Assert.That(noted.Summary, Does.Contain("would clip"));
            Assert.That(Advise(History(10, "L", 60, 20)).Summary, Does.Not.Contain("clip"));
            Assert.That(Advise(History(10, "L", 60, 20)).SaturatedShare, Is.Null);
        });
        // A good length where a fifth of the brightest clip: said, not changed.
        var good = Advise(WithStars(History(10, "L", 300, 31), 20, 30, 40));
        Assert.That(good.Status, Is.EqualTo(SubLengthStatus.Good));
        Assert.That(good.Summary, Does.Contain("of the brightest stars clip at 5 min"));
    }

    [Test]
    public void A_Filter_Not_Imaged_Yet_Is_Predicted_As_A_Range() {
        var bandwidths = new Dictionary<string, double> { ["R"] = 100, ["G"] = 100, ["Ha"] = 7 };
        var advice = ExposureAdvisor.Advise(History(10, "R", 60, 33), bandwidths, 1.2, Now, () => "id");
        var r = advice.Filters.Single(f => f.Filter == "R");
        var g = advice.Filters.Single(f => f.Filter == "G");
        var ha = advice.Filters.Single(f => f.Filter == "Ha");
        Assert.Multiple(() => {
            Assert.That(g.Predicted, Is.True);
            Assert.That(g.MinimumSeconds, Is.EqualTo(r.MinimumSeconds).Within(1));
            Assert.That(g.MinimumLowSeconds, Is.EqualTo(r.MinimumSeconds!.Value / ExposureAdvisor.BandwidthFactorNear).Within(1));
            Assert.That(g.MinimumHighSeconds, Is.EqualTo(r.MinimumSeconds!.Value * ExposureAdvisor.BandwidthFactorNear).Within(1));
            Assert.That(g.Summary, Does.Contain("rough guide"));
            // A narrowband filter from a broadband one: a wider range still.
            Assert.That(ha.MinimumHighSeconds / ha.MinimumLowSeconds, Is.EqualTo(ExposureAdvisor.BandwidthFactorFar * ExposureAdvisor.BandwidthFactorFar).Within(0.05));
            Assert.That(ha.Summary.Length, Is.LessThanOrEqualTo(400));
        });
        // The hook for measured sky ratios: when it answers, its ratio and its own (narrower) range are used.
        var measured = ExposureAdvisor.Advise(History(10, "R", 60, 33), bandwidths, 1.2, Now, () => "id",
            measuredSkyRatio: (from, to) => to == "Ha" ? (0.02, 1.3) : null).Filters.Single(f => f.Filter == "Ha");
        Assert.Multiple(() => {
            Assert.That(measured.MinimumSeconds, Is.EqualTo(r.MinimumSeconds!.Value / 0.02).Within(2));
            Assert.That(measured.MinimumHighSeconds / measured.MinimumLowSeconds, Is.EqualTo(1.69).Within(0.02));
            Assert.That(measured.Summary, Does.Not.Contain("rough guide"));
        });
    }
}
