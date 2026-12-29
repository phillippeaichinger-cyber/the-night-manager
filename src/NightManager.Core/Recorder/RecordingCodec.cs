using System.IO.Compression;
using System.Text.Json;
using NightManager.Core.Json;

namespace NightManager.Core.Recorder;

/// <summary>A recording as gzip'd JSON: what is uploaded, and what the crash checkpoint holds on disk.</summary>
public static class RecordingCodec {
    /// <summary>The upload link refuses anything bigger (the server signs this size into it).</summary>
    public const int MaxBytes = 512 * 1024;

    public static byte[] Encode(Recording recording) {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true)) {
            JsonSerializer.Serialize(gzip, recording, NmJson.Options);
        }
        return buffer.ToArray();
    }

    public static Recording? Decode(ReadOnlySpan<byte> bytes) {
        try {
            using var input = new MemoryStream(bytes.ToArray());
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            return JsonSerializer.Deserialize<Recording>(gzip, NmJson.Options);
        } catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or NotSupportedException) {
            return null;
        }
    }

    /// <summary>
    /// Shrinks a recording until it fits <see cref="MaxBytes"/>: guide steps and star readings thinned first, then the
    /// oldest log lines. A normal recording is a few tens of KB, so this only matters for pathological nights.
    /// </summary>
    public static byte[] EncodeWithin(Recording recording, int maxBytes = MaxBytes) {
        var bytes = Encode(recording);
        for (var round = 0; bytes.Length > maxBytes && round < 6; round++) {
            recording = recording with {
                Guide = recording.Guide.Where((_, i) => i % 2 == 0).ToList(),
                Star = recording.Star.Where((_, i) => i % 2 == 0).ToList(),
                Log = recording.Log.Skip(recording.Log.Count / 3).ToList(),
                Events = recording.Events.Skip(recording.Events.Count / 4).ToList(),
            };
            bytes = Encode(recording);
        }
        return bytes;
    }
}

/// <summary>
/// The crash checkpoint: one small file in the rig's folder, overwritten at most once a minute while a sequence
/// runs, deleted when NINA closes normally. Found on the next start, it means NINA didn't close normally.
/// </summary>
public sealed class RecorderCheckpointFile {
    private readonly string path;

    public RecorderCheckpointFile(string path) {
        this.path = path;
    }

    public string Path => path;

    public void Save(Recording checkpoint) {
        var bytes = RecordingCodec.EncodeWithin(checkpoint);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, bytes);
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>The checkpoint left by the previous run, if one is there and recent enough to matter.</summary>
    public Recording? TakeLeftover(DateTimeOffset now, TimeSpan maxAge) {
        try {
            if (!File.Exists(path)) {
                return null;
            }
            var age = now.UtcDateTime - File.GetLastWriteTimeUtc(path);
            var bytes = File.ReadAllBytes(path);
            Delete();
            return age <= maxAge ? RecordingCodec.Decode(bytes) : null;
        } catch (IOException) {
            return null;
        } catch (UnauthorizedAccessException) {
            return null;
        }
    }

    public void Delete() {
        try {
            File.Delete(path);
            File.Delete(path + ".tmp");
        } catch (IOException) {
        } catch (UnauthorizedAccessException) {
        }
    }
}

/// <summary>Turns a recording into what the sync engine sends: the summary item and the gzip'd file beside it.</summary>
public static class RecordingUpload {
    public static (Contracts.RecordingItem Item, byte[] Bytes) Build(Recording recording, int slot) {
        // Everything textual in it, once more as it leaves (a checkpoint written by an older build is not clean yet).
        recording = Privacy.PathScrubber.Clean(recording);
        var bytes = RecordingCodec.EncodeWithin(recording);
        var item = new Contracts.RecordingItem {
            Id = recording.Id,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(recording.Trigger.T),
            Slot = slot,
            SessionId = recording.SessionId,
            TriggerKind = recording.Trigger.Kind,
            Title = recording.Trigger.Title,
            Headline = recording.Headline,
            Severity = recording.Trigger.Sev,
            From = DateTimeOffset.FromUnixTimeMilliseconds(recording.From),
            To = DateTimeOffset.FromUnixTimeMilliseconds(recording.To),
            Crash = recording.Crash,
            Bytes = bytes.Length,
            Counts = new Dictionary<string, int> {
                ["samples"] = recording.Samples.Count,
                ["guide"] = recording.Guide.Count,
                ["events"] = recording.Events.Count,
                ["devices"] = recording.Devices.Count,
                ["subs"] = recording.Subs.Count,
                ["log"] = recording.Log.Count,
            },
        };
        return (item, bytes);
    }
}
