using System.Text.Json;
using System.Text.RegularExpressions;

namespace NightManager.Core.Recorder;

/// <summary>
/// Names a USB device from the path Windows gives in its device-change notification
/// (<c>\\?\USB#VID_03C3&amp;PID_120A#…#{a5dcbf10-…}</c>) or a serial port ("COM5"). Only the vendor is named;
/// the table covers makers common in astronomy.
/// </summary>
public static partial class UsbDevices {
    private static readonly Dictionary<string, string> Vendors = new(StringComparer.OrdinalIgnoreCase) {
        ["03C3"] = "ZWO",
        ["1618"] = "QHY",
        ["A0A0"] = "Player One",
        ["1278"] = "Starlight Xpress",
        ["0403"] = "FTDI serial adapter",
        ["067B"] = "Prolific serial adapter",
        ["10C4"] = "Silicon Labs serial adapter",
        ["1A86"] = "CH340 serial adapter",
        ["2341"] = "Arduino",
        ["16C0"] = "Teensy",
        ["0483"] = "STMicroelectronics device",
        ["04D8"] = "Microchip device",
        ["05E3"] = "USB hub",
        ["2109"] = "USB hub",
        ["0BDA"] = "Realtek device",
    };

    [GeneratedRegex(@"VID_([0-9A-F]{4})[&+]PID_([0-9A-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex VidPid();

    [GeneratedRegex(@"^COM\d{1,3}$", RegexOptions.IgnoreCase)]
    private static partial Regex Port();

    /// <summary>"ZWO USB device (03C3:120A)", "serial port COM5", or null for anything else.</summary>
    public static string? Describe(string? path) {
        if (string.IsNullOrWhiteSpace(path)) {
            return null;
        }
        var trimmed = path.Trim();
        if (Port().IsMatch(trimmed)) {
            return $"serial port {trimmed.ToUpperInvariant()}";
        }
        var match = VidPid().Match(trimmed);
        if (!match.Success) {
            return null;
        }
        var vid = match.Groups[1].Value.ToUpperInvariant();
        var pid = match.Groups[2].Value.ToUpperInvariant();
        var vendor = Vendors.TryGetValue(vid, out var name) ? name : "USB device";
        return vendor.EndsWith("device", StringComparison.Ordinal) || vendor.EndsWith("adapter", StringComparison.Ordinal) || vendor.EndsWith("hub", StringComparison.Ordinal)
            ? $"{vendor} ({vid}:{pid})"
            : $"{vendor} USB device ({vid}:{pid})";
    }

    /// <summary>One physical device raises several notifications: the same device again within 2 s is the same change.</summary>
    public sealed class Debounce {
        private readonly Dictionary<string, DateTimeOffset> seen = [];

        public bool IsNew(string name, bool added, DateTimeOffset now) {
            var key = (added ? "+" : "-") + name;
            if (seen.TryGetValue(key, out var at) && now - at < TimeSpan.FromSeconds(2)) {
                return false;
            }
            seen[key] = now;
            if (seen.Count > 64) {
                foreach (var old in seen.Where(p => now - p.Value > TimeSpan.FromMinutes(1)).Select(p => p.Key).ToList()) {
                    seen.Remove(old);
                }
            }
            return true;
        }
    }
}

/// <summary>What the recorder takes from PHD2's event stream: each guide step's star SNR and mass, and star-lost alerts.</summary>
public readonly record struct Phd2StarSignal(DateTimeOffset At, bool Lost, double? Snr, double? Mass);

public static class Phd2Star {
    /// <summary>Parses a GuideStep or StarLost line (PHD2's documented event names); anything else is skipped without parsing.</summary>
    public static Phd2StarSignal? Read(string line, DateTimeOffset received) {
        if (line.Length < 10 || line[0] != '{') {
            return null;
        }
        var step = line.Contains("\"GuideStep\"", StringComparison.Ordinal);
        var lost = !step && line.Contains("\"StarLost\"", StringComparison.Ordinal);
        if (!step && !lost) {
            return null;
        }
        try {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("Event", out var e) || e.ValueKind != JsonValueKind.String) {
                return null;
            }
            var name = e.GetString();
            if (name is not ("GuideStep" or "StarLost")) {
                return null;
            }
            var at = root.TryGetProperty("Timestamp", out var ts) && ts.ValueKind == JsonValueKind.Number && ts.TryGetDouble(out var unix) && unix > 1e9
                ? DateTimeOffset.FromUnixTimeMilliseconds((long)(unix * 1000))
                : received;
            double? Number(string field) => root.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;
            return new Phd2StarSignal(at, name == "StarLost", Number("SNR"), Number("StarMass"));
        } catch (JsonException) {
            return null;
        }
    }
}
