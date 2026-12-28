using NightManager.Core.Contracts;
using NightManager.Core.Settings;

namespace NightManager.Core.Live;

/// <summary>How this observatory uses the hub, as the server last said (docs/HUB-CLIENT-PLUGIN.md).</summary>
public enum HubMode {
    /// <summary>No hub socket at all: everything goes the way it did before the hub existed.</summary>
    Off,
    /// <summary>Dual-send: Firebase and <c>/v2/ingest</c> exactly as before, and a copy of everything to the hub.</summary>
    Dual,
    /// <summary>A later phase: the hub is the primary path. This build treats it as <see cref="Dual"/>.</summary>
    Primary
}

/// <summary>
/// The server-controlled hub switch, from the <c>hub</c> field of the check-in answer. Absent, null, an unknown mode
/// or an address that isn't a secure WebSocket all mean <see cref="Off"/>: a plugin that can't be sure does what
/// version 2.4.1 did.
/// </summary>
public sealed record HubSwitch(HubMode Mode, Uri? Url) {
    public static readonly HubSwitch Off = new(HubMode.Off, null);

    public bool Enabled => Mode != HubMode.Off && Url is not null;

    /// <summary>
    /// Only the dev channel's build listens to the switch in this version. The normal (live) build ignores it whatever
    /// the server sends, so it behaves exactly as before; this goes when the hub is rolled out to the live channel.
    /// </summary>
    public static bool ChannelAllowsHub => InstallationSettings.IsDevChannel;

    /// <summary>The switch as this build obeys it (<see cref="Parse"/>, and <see cref="Off"/> on the live channel).</summary>
    public static HubSwitch Resolve(HubInfo? info) => ChannelAllowsHub ? Parse(info) : Off;

    /// <summary>What the server's field means, whatever the channel.</summary>
    public static HubSwitch Parse(HubInfo? info) {
        if (info is null) {
            return Off;
        }
        var mode = info.Mode?.Trim().ToLowerInvariant() switch {
            "dual" => HubMode.Dual,
            "primary" => HubMode.Primary,
            _ => HubMode.Off,
        };
        if (mode == HubMode.Off || HubAddress.Base(info.Url) is not { } url) {
            return Off;
        }
        return new HubSwitch(mode, url);
    }
}

/// <summary>The hub's address: <c>wss://host[/prefix]</c>; plain <c>ws://</c> only on this PC (development).</summary>
public static class HubAddress {
    /// <summary>The address as a WebSocket base (no query, no trailing slash), or null when it can't be used.</summary>
    public static Uri? Base(string? url) {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) {
            return null;
        }
        var scheme = uri.Scheme.ToLowerInvariant() switch {
            "wss" or "https" => "wss",
            "ws" or "http" when uri.IsLoopback => "ws",
            _ => null,
        };
        if (scheme is null || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.Host.Length == 0) {
            return null;
        }
        var builder = new UriBuilder(uri) { Scheme = scheme, Port = uri.IsDefaultPort ? -1 : uri.Port, Path = uri.AbsolutePath.TrimEnd('/') };
        return builder.Uri;
    }

    /// <summary>Rig ids the hub takes: 1–64 of A–Z a–z 0–9 _ - (NINA's profile ids are).</summary>
    public static bool ValidRigId(string? rigId) =>
        rigId is { Length: >= 1 and <= 64 } && rigId.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    /// <summary>The rig's socket: <c>{base}/rig/{rigId}?v=1</c>. The path (with the rig id) is what gets signed.</summary>
    public static Uri Rig(Uri hub, string rigId) {
        var builder = new UriBuilder(hub) { Path = hub.AbsolutePath.TrimEnd('/') + "/rig/" + rigId, Query = "v=" + HubMessages.Version };
        return builder.Uri;
    }
}
