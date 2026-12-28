namespace NightManager.Core.Contracts;

/// <summary>
/// A flight recording (the 11 minutes around a failure): this small summary becomes one Firestore document, and
/// the recording itself (gzip'd JSON, a side-car blob) goes to Cloud Storage through a signed upload link.
/// </summary>
public sealed record RecordingItem : IngestItem {
    /// <summary>Tonight's recording number for this rig, 1…5: the server keeps one document per slot.</summary>
    public required int Slot { get; init; }
    public string? SessionId { get; init; }
    public required string TriggerKind { get; init; }
    public required string Title { get; init; }
    public required string Headline { get; init; }
    public string? Severity { get; init; }
    public required DateTimeOffset From { get; init; }
    public required DateTimeOffset To { get; init; }
    public bool Crash { get; init; }
    /// <summary>Size of the gzip'd file.</summary>
    public required long Bytes { get; init; }
    /// <summary>What's inside, for the list: samples, guide steps, events, device changes, subs, log lines.</summary>
    public IReadOnlyDictionary<string, int>? Counts { get; init; }
}
