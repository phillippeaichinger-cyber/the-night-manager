namespace NightManager.Core.Exposure;

/// <summary>
/// Pairs read-noise frames (bias, dark flat, short dark) as they arrive, whether NINA is taking them now or the
/// calibration scan is reading them from disk: each new frame is differenced with the last few that match it
/// (<see cref="ImageHeader.PairsWith"/>), so two frames give one read-noise figure and three give three. Only the
/// frames' sampled patches are kept (under 1 MB each), never the frames. Not thread-safe: the caller locks.
/// </summary>
public sealed class ReadNoisePairer {
    /// <summary>Earlier frames kept to pair the next one with.</summary>
    public const int Kept = 2;

    private readonly List<(ImageHeader Header, FramePatches Patches)> kept = [];

    /// <summary>
    /// Read noise (ADU) from the new frame against each matching frame kept, then keeps the new frame. Empty for the
    /// first frame of a setting, and when a frame matches nothing kept (the earlier ones are dropped: another setting
    /// has started).
    /// </summary>
    public IReadOnlyList<double> Add(ImageHeader header, FramePatches patches) {
        kept.RemoveAll(k => !k.Header.PairsWith(header));
        var noises = new List<double>(kept.Count);
        foreach (var (_, earlier) in kept) {
            if (BackgroundNoise.PairNoise(earlier, patches) is double noise && noise > 0) {
                noises.Add(noise);
            }
        }
        kept.Add((header, patches));
        if (kept.Count > Kept) {
            kept.RemoveAt(0);
        }
        return noises;
    }

    /// <summary>
    /// From a setting's read-noise frames on disk (newest first), up to <paramref name="max"/> that can be paired with
    /// each other: the newest and the next ones matching it. A single frame when nothing matches the newest.
    /// </summary>
    public static IReadOnlyList<T> Choose<T>(IReadOnlyList<T> frames, Func<T, ImageHeader> header, int max) {
        if (frames.Count == 0) {
            return [];
        }
        var first = header(frames[0]);
        return frames.Where((f, i) => i == 0 || header(f).PairsWith(first)).Take(max).ToList();
    }
}
