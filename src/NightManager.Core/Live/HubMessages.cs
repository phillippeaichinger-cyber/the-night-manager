using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NightManager.Core.Contracts;
using NightManager.Core.Json;

namespace NightManager.Core.Live;

/// <summary>
/// The rig's side of the hub's wire protocol, version 1: one JSON object per text message.
/// Telemetry is today's live JSON (<see cref="LiveTelemetry"/>) inside an envelope; a record is the item exactly as
/// <c>/v2/ingest</c> takes it.
/// </summary>
public static class HubMessages {
    public const int Version = 1;

    /// <summary><c>{"t":"tel","d":{…}}</c>; with <paramref name="full"/> the payload replaces the hub's whole state.</summary>
    public static string Tel(JsonObject d, bool full) =>
        full ? "{\"t\":\"tel\",\"full\":true,\"d\":" + d.ToJsonString() + "}" : "{\"t\":\"tel\",\"d\":" + d.ToJsonString() + "}";

    /// <summary><c>{"t":"rec","id":…,"k":…,"d":{the item}}</c>. <paramref name="itemJson"/> is embedded as it is.</summary>
    public static string Rec(string id, string kind, string itemJson) =>
        "{\"t\":\"rec\",\"id\":" + Quote(id) + ",\"k\":" + Quote(kind) + ",\"d\":" + itemJson + "}";

    /// <summary>Finished ten-minute blocks (<see cref="NightLog.DueBlocks"/>), never the nulls that delete old ones.</summary>
    public static string Night(JsonObject blocks, string rid) =>
        "{\"t\":\"night\",\"rid\":" + Quote(rid) + ",\"blocks\":" + blocks.ToJsonString() + "}";

    /// <summary>Which blocks does the hub hold, newer than <paramref name="afterMs"/>?</summary>
    public static string NightHave(long? afterMs, string rid) =>
        afterMs is { } after
            ? "{\"t\":\"night.have\",\"rid\":" + Quote(rid) + ",\"after\":\"" + after.ToString(CultureInfo.InvariantCulture) + "\"}"
            : "{\"t\":\"night.have\",\"rid\":" + Quote(rid) + "}";

    public static string CmdAck(string id) => "{\"t\":\"cmd.ack\",\"id\":" + Quote(id) + "}";

    public const string Ping = "{\"t\":\"ping\"}";

    private static string Quote(string text) => JsonSerializer.Serialize(text);

    /// <summary>Ids the hub takes for records: 1–128 printable ASCII characters, no spaces, quotes or backslashes.</summary>
    public static bool ValidId(string? id) => id is { Length: >= 1 and <= 128 } && id.All(c => c is > ' ' and < (char)0x7f and not '"' and not '\\');

    /// <summary>Record kinds: 1–40 of letters, digits, <c>. _ -</c>.</summary>
    public static bool ValidKind(string? kind) => kind is { Length: >= 1 and <= 40 } && kind.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    /// <summary>An item's kind for the hub: its <c>type</c> as ingest reads it ("frame", "event", "commandResult"…).</summary>
    public static string? KindOf(string itemJson) {
        try {
            using var doc = JsonDocument.Parse(itemJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                ? type.GetString() : null;
        } catch (JsonException) {
            return null;
        }
    }

    public static int Utf8Length(string text) => Encoding.UTF8.GetByteCount(text);
}

/// <summary>One message from the hub, read loosely: unknown fields and unknown types are ignored (PROTOCOL.md §15).</summary>
public sealed class HubMessage {
    private HubMessage(string type, JsonObject body) {
        Type = type;
        Body = body;
    }

    public string Type { get; }
    public JsonObject Body { get; }

    public string? Id => Text("id");
    public string? Rid => Text("rid");
    public string? Code => Text("code");
    /// <summary>For <c>err</c>: the type of the message it answers.</summary>
    public string? Re => Text("re");

    public static HubMessage? Parse(string text) {
        try {
            return JsonNode.Parse(text) is JsonObject body && body["t"] is JsonValue t && t.TryGetValue<string>(out var type) ? new HubMessage(type, body) : null;
        } catch (JsonException) {
            return null;
        }
    }

    public string? Text(string name) => Body[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public long? Number(string name) {
        if (Body[name] is not JsonValue value) return null;
        if (value.TryGetValue<long>(out var whole)) return whole;
        return value.TryGetValue<double>(out var number) && double.IsFinite(number) ? (long)number : null;
    }

    public bool Flag(string name) => Body[name] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    /// <summary><c>keys</c> of <c>night.ack</c> and <c>night.keys</c>.</summary>
    public IReadOnlyList<string> Keys() =>
        Body["keys"] is JsonArray keys ? keys.Select(k => k is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).Where(s => s is not null).Select(s => s!).ToList() : [];

    /// <summary>
    /// The command of a <c>cmd</c> message: <c>d</c> is the object the check-in answer delivers today. The envelope's
    /// <c>exp</c> (Unix ms) wins when it is earlier than the command's own expiry. Null when it can't be read.
    /// </summary>
    public RemoteCommand? Command() {
        if (Body["d"] is not JsonObject d) {
            return null;
        }
        try {
            var command = NmJson.Deserialize<RemoteCommand>(d.ToJsonString());
            if (command is null || string.IsNullOrEmpty(command.Id) || string.IsNullOrEmpty(command.Type)) {
                return null;
            }
            if (Number("exp") is { } exp && exp > 0 && DateTimeOffset.FromUnixTimeMilliseconds(exp) is var limit && limit < command.ExpiresAt) {
                command = command with { ExpiresAt = limit };
            }
            return command;
        } catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentOutOfRangeException) {
            return null;
        }
    }
}
