namespace NightManager.Core.Contracts;

/// <summary>
/// The whole night's guiding and minute readings as one gzip'd JSON file (NightLog.Archive), sent once the night is
/// over and kept 14 days for Pro (the server skips it for free owners). The file goes straight to Storage through the
/// upload link the server answers with, like flight recordings.
/// </summary>
public sealed record NightLogItem : IngestItem {
    /// <summary>Noon-to-noon UTC night: "20261111".</summary>
    public required string Night { get; init; }
    public required DateTimeOffset From { get; init; }
    public required DateTimeOffset To { get; init; }
    public required long Bytes { get; init; }
    public int Steps { get; init; }
}
