#nullable enable
using NightManager.Core.Cameras;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace NightManager.PierCam {

    /// <summary>
    /// Pier cameras through ZWO's own camera driver (ASICamera2.dll, the copy NINA installs with itself), loaded in this
    /// helper process only. Written against ZWO's published C interface. The pier camera is opened once and kept open
    /// between pictures, and the USB bus is only scanned when the camera isn't open yet (or was lost): a scan or an
    /// open/close while another ZWO camera is downloading is what upset NINA's imaging camera. Never used for a camera
    /// NINA has connected.
    /// </summary>
    internal static class ZwoCameras {
        public sealed record Camera(int Index, int Id, string Name, int MaxWidth, int MaxHeight, bool IsColour, int[] Bins);

        public sealed record Frame(byte[] Pixels, int Width, int Height, int Channels, int Microseconds, int Gain);

        // ASI control types, image types and exposure states (ASICamera2.h).
        private const int ControlGain = 0, ControlExposure = 1, ControlBandwidth = 6;
        private const int ImageRaw8 = 0, ImageRgb24 = 1;
        private const int ExposureWorking = 1, ExposureSuccess = 2, ExposureFailed = 3;

        private static readonly object Gate = new();
        private static Native? native;
        private static string? loadError;
        /// <summary>Where NINA keeps the driver (passed in by the plugin).</summary>
        public static string DriverPath { get; set; } = string.Empty;
        /// <summary>The pier camera held open between pictures.</summary>
        private static Camera? open;

        /// <summary>Every ZWO camera plugged in, except the ones named in <paramref name="inUse"/>.</summary>
        public static IReadOnlyList<Camera> List(IEnumerable<string?> inUse, out string? error) {
            lock (Gate) {
                if (Load() is not { } api) {
                    error = loadError;
                    return [];
                }
                error = null;
                var busy = new HashSet<string>(inUse.Where(n => !string.IsNullOrWhiteSpace(n))!, StringComparer.OrdinalIgnoreCase);
                var all = Enumerable.Range(0, api.GetNumOfConnectedCameras()).Select(i => Describe(api, i)).OfType<Camera>().ToList();
                // Two cameras of the same model have the same name: we can't tell which one NINA has, so neither is offered.
                return all.Where(c => !busy.Contains(c.Name) && all.Count(o => string.Equals(o.Name, c.Name, StringComparison.OrdinalIgnoreCase)) == 1).ToList();
            }
        }

        /// <summary>
        /// One picture: a few quick tries until the brightness is usable (each guided by the last), then the frame. No
        /// try starts unless it can finish by <paramref name="deadline"/> (the imaging camera's download comes after).
        /// </summary>
        public static Frame Capture(string name, IEnumerable<string?> inUse, int startMicroseconds, bool dark, double maxNightSeconds,
                                    int? dayGain, int? nightGain, int outputWidth, DateTime deadline) {
            lock (Gate) {
                var api = Load() ?? throw new InvalidOperationException(loadError ?? "ZWO's camera driver isn't available");
                if (inUse.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase))) {
                    Close();
                    throw new InvalidOperationException($"{name} is connected in NINA: pick a camera NINA isn't using");
                }
                try {
                    var camera = Open(api, name);
                    var (gainMin, gainMax) = GainRange(api, camera.Id);
                    var gain = Math.Clamp(dark ? nightGain ?? (gainMin + gainMax) / 2 : dayGain ?? gainMin, gainMin, gainMax);
                    // Binned 2×2 when that still covers the width wanted: faster, less noise, half the USB traffic.
                    var bin = camera.Bins.Contains(2) && camera.MaxWidth / 2 >= outputWidth ? 2 : 1;
                    var width = camera.MaxWidth / bin / 8 * 8;
                    var height = camera.MaxHeight / bin / 2 * 2;
                    var channels = camera.IsColour ? 3 : 1;
                    Check(api.SetROIFormat(camera.Id, width, height, bin, camera.IsColour ? ImageRgb24 : ImageRaw8), "set the picture size");
                    // The smallest share of the USB bus: never in the way of the imaging camera's downloads.
                    api.SetControlValue(camera.Id, ControlBandwidth, 40, 0);
                    api.SetControlValue(camera.Id, ControlGain, gain, 0);
                    var buffer = new byte[width * height * channels];
                    var microseconds = Math.Clamp(startMicroseconds, PierExposure.Floor(dark), PierExposure.Cap(dark, maxNightSeconds));
                    for (var attempt = 0; ; attempt++) {
                        Expose(api, camera.Id, microseconds, buffer, deadline);
                        var (median, saturated) = PierFrame.Brightness(buffer, width, height, channels);
                        var next = PierExposure.Next(microseconds, median, saturated, dark, maxNightSeconds);
                        var nextDone = DateTime.UtcNow + TimeSpan.FromMilliseconds(next / 1000.0) + TimeSpan.FromSeconds(1);
                        // Good, or no better to be had, or a retry would take long or run past the deadline: keep this one.
                        if (PierExposure.Good(median, saturated) || next == microseconds || attempt >= 3 || next > 2_000_000 || nextDone > deadline) {
                            return new Frame(buffer, width, height, channels, PierExposure.Good(median, saturated) ? microseconds : next, gain);
                        }
                        microseconds = next;
                    }
                } catch {
                    Close(); // start clean next time (and let the camera go)
                    throw;
                }
            }
        }

        /// <summary>Starts the pier camera and keeps it open, without an exposure (done while the imaging camera is idle).</summary>
        public static void Prepare(string name, IEnumerable<string?> inUse) {
            lock (Gate) {
                var api = Load() ?? throw new InvalidOperationException(loadError ?? "ZWO's camera driver isn't available");
                if (inUse.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase))) {
                    Close();
                    throw new InvalidOperationException($"{name} is connected in NINA: pick a camera NINA isn't using");
                }
                try {
                    Open(api, name);
                } catch {
                    Close();
                    throw;
                }
            }
        }

        public static bool IsOpen(string name) {
            lock (Gate) {
                return open is { } held && string.Equals(held.Name, name, StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>The named camera, opened (kept open from the last picture when it's the same one).</summary>
        private static Camera Open(Native api, string name) {
            if (open is { } held && string.Equals(held.Name, name, StringComparison.OrdinalIgnoreCase)) {
                return held;
            }
            Close();
            var matching = Enumerable.Range(0, api.GetNumOfConnectedCameras()).Select(i => Describe(api, i))
                .Where(c => c is not null && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matching.Count > 1) {
                // Same model twice (say the imaging camera and the pier camera): opening "the" camera could take NINA's.
                throw new InvalidOperationException($"Two cameras are called {name}: the pier camera can't tell them apart, so it isn't used");
            }
            var camera = matching.FirstOrDefault() ?? throw new InvalidOperationException($"{name} isn't plugged in (or its USB connection dropped)");
            if (api.OpenCamera(camera.Id) != 0) {
                throw new InvalidOperationException($"{name} is busy: another program (PHD2?) has it open");
            }
            if (api.InitCamera(camera.Id) is var code and not 0) {
                api.CloseCamera(camera.Id);
                throw new InvalidOperationException($"The camera couldn't start the camera (ZWO error {code})");
            }
            open = camera;
            return camera;
        }

        /// <summary>Lets the pier camera go (on errors and when the helper exits).</summary>
        public static void Close() {
            lock (Gate) {
                if (open is { } held && native is { } api) {
                    api.CloseCamera(held.Id);
                }
                open = null;
            }
        }

        private static void Expose(Native api, int id, int microseconds, byte[] buffer, DateTime deadline) {
            Check(api.SetControlValue(id, ControlExposure, microseconds, 0), "set the exposure");
            Check(api.StartExposure(id, 0), "start the exposure");
            var giveUp = DateTime.UtcNow + TimeSpan.FromMilliseconds(microseconds / 1000.0) + TimeSpan.FromSeconds(10);
            while (true) {
                if (DateTime.UtcNow > deadline + TimeSpan.FromSeconds(5)) {
                    api.StopExposure(id);
                    throw new InvalidOperationException("Stopped: the imaging camera's download was due");
                }
                api.GetExpStatus(id, out var status);
                if (status == ExposureSuccess) {
                    break;
                }
                if (status == ExposureFailed) {
                    throw new InvalidOperationException("The exposure failed (USB?)");
                }
                if (DateTime.UtcNow > giveUp) {
                    api.StopExposure(id);
                    throw new InvalidOperationException("The exposure never finished");
                }
                Thread.Sleep(status == ExposureWorking && microseconds > 200_000 ? 100 : 20);
            }
            var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try {
                Check(api.GetDataAfterExp(id, handle.AddrOfPinnedObject(), buffer.Length), "read the picture");
            } finally {
                handle.Free();
            }
        }

        private static void Check(int code, string what) {
            if (code != 0) {
                throw new InvalidOperationException($"The camera couldn't {what} (ZWO error {code})");
            }
        }

        // ASI_CAMERA_INFO, read by offset (C layout, Windows: long = 4 bytes): 240 bytes.
        private static Camera? Describe(Native api, int index) {
            var info = Marshal.AllocHGlobal(512);
            try {
                if (api.GetCameraProperty(info, index) != 0) {
                    return null;
                }
                var nameBytes = new byte[64];
                Marshal.Copy(info, nameBytes, 0, 64);
                var name = Encoding.ASCII.GetString(nameBytes).Split('\0')[0].Trim();
                var bins = Enumerable.Range(0, 16).Select(i => Marshal.ReadInt32(info, 84 + 4 * i)).TakeWhile(b => b > 0).ToArray();
                return new Camera(index, Marshal.ReadInt32(info, 64), name, MaxWidth: Marshal.ReadInt32(info, 72), MaxHeight: Marshal.ReadInt32(info, 68),
                    IsColour: Marshal.ReadInt32(info, 76) != 0, Bins: bins.Length > 0 ? bins : [1]);
            } finally {
                Marshal.FreeHGlobal(info);
            }
        }

        // ASI_CONTROL_CAPS by offset: Name[64], Description[128], MaxValue @192, MinValue @196, ControlType @212.
        private static (int Min, int Max) GainRange(Native api, int id) {
            if (api.GetNumOfControls(id, out var count) != 0) {
                return (0, 100);
            }
            var caps = Marshal.AllocHGlobal(512);
            try {
                for (var i = 0; i < count; i++) {
                    if (api.GetControlCaps(id, i, caps) == 0 && Marshal.ReadInt32(caps, 212) == ControlGain) {
                        return (Marshal.ReadInt32(caps, 196), Marshal.ReadInt32(caps, 192));
                    }
                }
                return (0, 100);
            } finally {
                Marshal.FreeHGlobal(caps);
            }
        }

        // MARK: Loading the driver

        private static Native? Load() {
            if (native is not null || loadError is not null) {
                return native;
            }
            // NINA keeps it in External\x64\ASI next to NINA.exe; the plugin passes that path (this process loads its own copy).
            var path = DriverPath;
            if (!(File.Exists(path) && NativeLibrary.TryLoad(path, out var handle)) && !NativeLibrary.TryLoad("ASICamera2.dll", out handle)) {
                loadError = "ZWO's camera driver wasn't found in NINA's folder";
                return null;
            }
            try {
                native = new Native(handle);
            } catch (Exception ex) when (ex is EntryPointNotFoundException or ArgumentException) {
                loadError = "ZWO's camera driver is too old";
            }
            return native;
        }

        private sealed class Native(IntPtr library) {
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int NoArgs();
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int ById(int id);
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int ByPointer(IntPtr info, int index);
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int RoiFormat(int id, int width, int height, int bin, int imageType);
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int ControlValue(int id, int control, int value, int auto);
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int ByIdAndFlag(int id, int flag);
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int OutInt(int id, out int value);
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int ControlCaps(int id, int index, IntPtr caps);
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int Data(int id, IntPtr buffer, int size);

            public readonly NoArgs GetNumOfConnectedCameras = Get<NoArgs>(library, "ASIGetNumOfConnectedCameras");
            public readonly ByPointer GetCameraProperty = Get<ByPointer>(library, "ASIGetCameraProperty");
            public readonly ById OpenCamera = Get<ById>(library, "ASIOpenCamera");
            public readonly ById InitCamera = Get<ById>(library, "ASIInitCamera");
            public readonly ById CloseCamera = Get<ById>(library, "ASICloseCamera");
            public readonly OutInt GetNumOfControls = Get<OutInt>(library, "ASIGetNumOfControls");
            public readonly ControlCaps GetControlCaps = Get<ControlCaps>(library, "ASIGetControlCaps");
            public readonly RoiFormat SetROIFormat = Get<RoiFormat>(library, "ASISetROIFormat");
            public readonly ControlValue SetControlValue = Get<ControlValue>(library, "ASISetControlValue");
            public readonly ByIdAndFlag StartExposure = Get<ByIdAndFlag>(library, "ASIStartExposure");
            public readonly ById StopExposure = Get<ById>(library, "ASIStopExposure");
            public readonly OutInt GetExpStatus = Get<OutInt>(library, "ASIGetExpStatus");
            public readonly Data GetDataAfterExp = Get<Data>(library, "ASIGetDataAfterExp");

            private static T Get<T>(IntPtr library, string name) where T : Delegate =>
                Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));
        }
    }
}
