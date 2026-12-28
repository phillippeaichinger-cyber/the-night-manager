using System.Globalization;
using NightManager.HubSoak;

// Hub soak and dual-send comparison (docs/HUB-CLIENT-PLUGIN.md). Loopback only.
//
//   NightManager.HubSoak soak    [--minutes 10] [--seed 1] [--out <folder>] [--restart-at <minutes>] [--low-bandwidth]
//       Starts nm-hub on this PC, streams a simulated rig through the plugin's HubLink and compares what a watcher
//       on the hub gets with the Firebase-format output for the same input. Exit 0 = passed, 1 = failed, 2 = no hub.
//   NightManager.HubSoak remote  --state <state.json> --out <folder> [--minutes 12] [--restart-at <min> --restart-cmd "<shell>"]
//       DEV ONLY: the end-to-end proof against the dev servers (Remote.cs); the state file comes from
//       backend/functions/scripts/hub-e2e-dev.ts setup, which also deletes everything afterwards (cleanup).
//   NightManager.HubSoak compare --reference <jsonl> --hub <jsonl> [--reference-src firebase] [--hub-src hub]
//       Compares two captures (one JSON object per line: {"src": "...", "m": {"t": "tel"|"state", "d": {...}}}).

var argv = args.ToList();
var mode = argv.Count > 0 && !argv[0].StartsWith("--") ? argv[0] : "soak";
string? Opt(string name) { var i = argv.IndexOf("--" + name); return i >= 0 && i + 1 < argv.Count ? argv[i + 1] : null; }
bool Flag(string name) => argv.Contains("--" + name);
double? Number(string name) => Opt(name) is { } text ? double.Parse(text, CultureInfo.InvariantCulture) : null;

switch (mode) {
    case "soak": {
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => {
            e.Cancel = true;
            cancel.Cancel();
        };
        try {
            var report = await Soak.RunAsync(new SoakOptions {
                Minutes = Number("minutes") ?? 10, Seed = (int)(Number("seed") ?? 1), Output = Opt("out"), RestartAtMinutes = Number("restart-at"), LowBandwidth = Flag("low-bandwidth"),
            }, cancel.Token);
            return report is null ? 2 : report.Passed ? 0 : 1;
        } catch (OperationCanceledException) {
            Console.WriteLine("Stopped.");
            return 1;
        }
    }
    case "remote": {
        if (Opt("state") is not { } stateFile || Opt("out") is not { } outFolder) {
            Console.Error.WriteLine("usage: remote --state <state.json> --out <folder> [--minutes 12] [--restart-at <min> --restart-cmd \"<shell>\"]");
            return 2;
        }
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => {
            e.Cancel = true;
            cancel.Cancel();
        };
        return await Remote.RunAsync(new RemoteOptions {
            StateFile = stateFile, Output = outFolder, Minutes = Number("minutes") ?? 12, RestartAtMinutes = Number("restart-at"), RestartCommand = Opt("restart-cmd"),
        }, cancel.Token);
    }
    case "compare": {
        if (Opt("reference") is not { } referenceFile || Opt("hub") is not { } hubFile) {
            Console.Error.WriteLine("usage: compare --reference <jsonl> --hub <jsonl> [--reference-src firebase] [--hub-src hub]");
            return 2;
        }
        var captures = LiveCapture.Load([referenceFile, hubFile]);
        var referenceName = Opt("reference-src") ?? "firebase";
        var hubName = Opt("hub-src") ?? "hub";
        if (!captures.TryGetValue(referenceName, out var reference) || !captures.TryGetValue(hubName, out var hub)) {
            Console.Error.WriteLine($"The files hold these sources: {string.Join(", ", captures.Keys)}; wanted \"{referenceName}\" and \"{hubName}\".");
            return 2;
        }
        var compared = LiveComparer.Compare(reference, hub);
        Console.WriteLine($"reference \"{referenceName}\": {reference.Updates} updates; hub \"{hubName}\": {hub.Updates} updates");
        Console.WriteLine(compared.Describe());
        Console.WriteLine(compared.Equal ? "EQUAL" : "DIFFERENT");
        return compared.Equal ? 0 : 1;
    }
    default:
        Console.Error.WriteLine("usage: NightManager.HubSoak soak|remote|compare ...");
        return 2;
}
