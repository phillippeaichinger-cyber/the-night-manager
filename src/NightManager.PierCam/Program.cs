using NightManager.Core.Cameras;
using NightManager.Core.Json;
using System.Diagnostics;

namespace NightManager.PierCam;

/// <summary>
/// The pier camera helper. Usage: NightManager.PierCam.exe &lt;path to ASICamera2.dll&gt; &lt;NINA's process id&gt;.
/// Reads one PierCamRequest per line on stdin and answers one PierCamReply per line on stdout. Exits when stdin
/// closes or NINA's process goes away, letting the pier camera go.
/// </summary>
internal static class Program {
    private static int Main(string[] args) {
        if (args.Length < 2 || !int.TryParse(args[1], out var parentId)) {
            return 2;
        }
        ZwoCameras.DriverPath = args[0];
        WatchParent(parentId);
        try {
            string? line;
            while ((line = Console.In.ReadLine()) is not null) {
                if (string.IsNullOrWhiteSpace(line)) {
                    continue;
                }
                PierCamReply reply;
                try {
                    reply = Handle(NmJson.Deserialize<PierCamRequest>(line) ?? throw new InvalidOperationException("Empty request"));
                } catch (Exception ex) {
                    reply = PierCamReply.Fail(ex.Message); // the camera was let go: Opened stays false
                }
                Console.Out.WriteLine(NmJson.Serialize(reply));
                Console.Out.Flush();
            }
        } finally {
            ZwoCameras.Close();
        }
        return 0;
    }

    private static PierCamReply Handle(PierCamRequest request) {
        switch (request.Op) {
            case "list": {
                var cameras = ZwoCameras.List(request.InUse, out var error);
                return new PierCamReply { Ok = error is null, Error = error, Names = cameras.Select(c => c.Name).ToList() };
            }
            case "open":
                ZwoCameras.Prepare(request.Name, request.InUse);
                return new PierCamReply { Ok = true, Opened = true };
            case "capture": {
                var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(Math.Max(1000, request.DeadlineMilliseconds));
                var frame = ZwoCameras.Capture(request.Name, request.InUse, request.StartMicroseconds, request.Dark, request.MaxNightSeconds,
                    request.DayGain, request.NightGain, request.Width, deadline);
                var small = PierFrame.Process(frame.Pixels, frame.Width, frame.Height, frame.Channels, request.Width);
                File.WriteAllBytes(request.OutputPath, small.Pixels);
                return new PierCamReply {
                    Ok = true, Width = small.Width, Height = small.Height, Channels = small.Channels,
                    Microseconds = frame.Microseconds, Gain = frame.Gain, Opened = ZwoCameras.IsOpen(request.Name),
                };
            }
            default:
                return PierCamReply.Fail($"Unknown request {request.Op}");
        }
    }

    /// <summary>Leave (and let the camera go) if NINA closes or crashes without closing our stdin.</summary>
    private static void WatchParent(int parentId) {
        var thread = new Thread(() => {
            while (true) {
                try {
                    using var parent = Process.GetProcessById(parentId);
                    if (parent.HasExited) {
                        break;
                    }
                } catch (ArgumentException) {
                    break; // gone
                }
                Thread.Sleep(5000);
            }
            ZwoCameras.Close();
            Environment.Exit(0);
        }) { IsBackground = true, Name = "parent watch" };
        thread.Start();
    }
}
