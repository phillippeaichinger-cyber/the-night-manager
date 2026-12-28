using System.Text.Json;

namespace NightManager.Core.Analysis;

/// <summary>
/// Reads PHD2's event server stream (one JSON object per line, as PHD2 documents it) and reports each finished
/// settle: SettleBegin … Settling … SettleDone. We only listen; nothing is ever sent to PHD2.
/// </summary>
public sealed class Phd2Settle {
    private DateTimeOffset? begin;
    private double? lastElapsed;

    /// <summary>When the settle in progress began (SettleBegin, or its first Settling), null when not settling.</summary>
    public DateTimeOffset? SettlingSince => begin;

    /// <summary>One line from PHD2. Returns the settle when this line was its SettleDone.</summary>
    public SettleResult? Feed(string line, DateTimeOffset received) {
        if (string.IsNullOrWhiteSpace(line) || line[0] != '{') {
            return null;
        }
        try {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Event", out var e) || e.ValueKind != JsonValueKind.String) {
                return null;
            }
            var at = root.TryGetProperty("Timestamp", out var ts) && ts.ValueKind == JsonValueKind.Number && ts.TryGetDouble(out var unix) && unix > 1e9
                ? DateTimeOffset.FromUnixTimeMilliseconds((long)(unix * 1000))
                : received;
            switch (e.GetString()) {
                case "SettleBegin":
                    begin = at;
                    lastElapsed = null;
                    return null;
                case "Settling":
                    begin ??= at;
                    if (root.TryGetProperty("Time", out var t) && t.ValueKind == JsonValueKind.Number) {
                        lastElapsed = t.GetDouble();
                    }
                    return null;
                case "SettleDone": {
                    var ok = root.TryGetProperty("Status", out var s) && s.ValueKind == JsonValueKind.Number && s.GetInt32() == 0;
                    var error = root.TryGetProperty("Error", out var err) && err.ValueKind == JsonValueKind.String ? err.GetString() : null;
                    double? seconds = begin is { } b && at >= b && at - b < TimeSpan.FromMinutes(30)
                        ? Math.Round((at - b).TotalSeconds, 1)
                        : lastElapsed is double l ? Math.Round(l, 1) : null;
                    begin = null;
                    lastElapsed = null;
                    return new SettleResult(at, seconds, ok, string.IsNullOrWhiteSpace(error) ? null : error);
                }
                default:
                    return null;
            }
        } catch (JsonException) {
            return null;
        }
    }
}
