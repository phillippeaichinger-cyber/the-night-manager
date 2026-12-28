namespace NightManager.Core.Recorder;

// The flight recorder's file: one gzip'd JSON object per incident, uploaded to Cloud Storage once.
// Times are Unix milliseconds (UTC) to keep the file small; the apps align every track on them.
// Format version 1. Field names are part of the contract with the iOS and Android apps and the backend.

/// <summary>Every ~10 s: what the snapshot already holds (no device is asked for anything new).</summary>
public sealed record RecorderSample {
    public long T { get; init; }
    /// <summary>Guiding RMS total, RA and Dec (arcsec, NINA's running figure).</summary>
    public double? Rms { get; init; }
    public double? RmsRa { get; init; }
    public double? RmsDec { get; init; }
    /// <summary>Camera sensor temperature, cooler power (%).</summary>
    public double? CamTemp { get; init; }
    public double? CoolerPower { get; init; }
    public double? FocTemp { get; init; }
    public int? FocPos { get; init; }
    /// <summary>Weather station: air temperature, humidity (%), dew point, wind and gust (m/s), cloud cover (%), rain rate, sky quality (mag/arcsec²).</summary>
    public double? AirTemp { get; init; }
    public double? Humidity { get; init; }
    public double? DewPoint { get; init; }
    public double? Wind { get; init; }
    public double? Gust { get; init; }
    public double? Cloud { get; init; }
    public double? Rain { get; init; }
    public double? Sqm { get; init; }
    public bool? Safe { get; init; }
    /// <summary>Mount altitude (°) and whether guiding is running.</summary>
    public double? Alt { get; init; }
    public bool? Guiding { get; init; }
}

/// <summary>A guide step as NINA reports it (arcsec when the guider's pixel scale is known, else pixels).</summary>
public readonly record struct RecorderGuideStep(long T, double Ra, double Dec);

/// <summary>PHD2's guide star: signal-to-noise and mass, from the event stream we already listen to.</summary>
public readonly record struct RecorderStar(long T, double? Snr, double? Mass);

public sealed record RecorderEvent {
    public long T { get; init; }
    public required string Kind { get; init; }
    public string? Sev { get; init; }
    public required string Title { get; init; }
    public string? Msg { get; init; }
}

public static class DeviceStates {
    public const string Connected = "connected";
    public const string Disconnected = "disconnected";
    public const string Added = "usbAdded";
    public const string Removed = "usbRemoved";
}

/// <summary>A device connecting or going away: NINA's view ("nina") or Windows' USB/serial notifications ("usb").</summary>
public sealed record RecorderDevice {
    public long T { get; init; }
    public required string Device { get; init; }
    public string? Name { get; init; }
    public required string State { get; init; }
    public required string Source { get; init; }
}

public sealed record RecorderSub {
    public long T { get; init; }
    public string? Type { get; init; }
    public string? Target { get; init; }
    public string? Filter { get; init; }
    public double? Exposure { get; init; }
    public double? Hfr { get; init; }
    public int? Stars { get; init; }
    public double? Rms { get; init; }
    public string? Verdict { get; init; }
    /// <summary>The frame's id: the app shows its thumbnail when the cloud still has one.</summary>
    public string? FrameId { get; init; }
}

/// <summary>A WARNING or ERROR line from the user's NINA log. Repeats of the same line are folded: N times, last at TLast.</summary>
public sealed record RecorderLogLine {
    public long T { get; init; }
    public required string Level { get; init; }
    public string? Src { get; init; }
    public required string Msg { get; init; }
    public int N { get; init; } = 1;
    public long? TLast { get; init; }
}

public sealed record RecordingTrigger {
    public long T { get; init; }
    public required string Kind { get; init; }
    public required string Title { get; init; }
    public string? Msg { get; init; }
    public string? Sev { get; init; }
}

/// <summary>Something that changed shortly before the failure, as the headline explains it.</summary>
public sealed record RecordingCause {
    public long T { get; init; }
    public required string Text { get; init; }
}

public sealed record Recording {
    public int V { get; init; } = 1;
    public required string Id { get; init; }
    public string? RigName { get; init; }
    public string? PluginVersion { get; init; }
    public string? NinaVersion { get; init; }
    public string? SessionId { get; init; }
    /// <summary>"arcsec" or "px": the unit of <see cref="Guide"/>.</summary>
    public string GuideUnit { get; init; } = "arcsec";
    public long From { get; init; }
    public long To { get; init; }
    public required RecordingTrigger Trigger { get; init; }
    /// <summary>Other failures in the same window (folded into this one recording).</summary>
    public IReadOnlyList<RecordingTrigger> Also { get; init; } = [];
    /// <summary>Plain-language summary: "Guide star lost 2 min after clouds rose to 60%".</summary>
    public required string Headline { get; init; }
    public IReadOnlyList<RecordingCause> Causes { get; init; } = [];
    /// <summary>True when NINA stopped without closing (found on the next start).</summary>
    public bool Crash { get; init; }
    public IReadOnlyList<RecorderSample> Samples { get; init; } = [];
    public IReadOnlyList<RecorderGuideStep> Guide { get; init; } = [];
    public IReadOnlyList<RecorderStar> Star { get; init; } = [];
    public IReadOnlyList<RecorderEvent> Events { get; init; } = [];
    public IReadOnlyList<RecorderDevice> Devices { get; init; } = [];
    public IReadOnlyList<RecorderSub> Subs { get; init; } = [];
    public IReadOnlyList<RecorderLogLine> Log { get; init; } = [];
}
