using NightManager.Core.Recorder;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// Windows' own device-change messages (WM_DEVICECHANGE) on NINA's main window: USB devices arriving and going,
    /// and serial ports. Windows sends these when something changes; nothing is polled. One notification is
    /// registered for the USB device interface class, so each physical device reports once.
    /// </summary>
    internal sealed class UsbWatcher : IDisposable {
        private const int WmDeviceChange = 0x0219;
        private const int DbtDeviceArrival = 0x8000;
        private const int DbtDeviceRemoveComplete = 0x8004;
        private const int DbtDevtypPort = 3;
        private const int DbtDevtypDeviceInterface = 5;
        private static readonly Guid UsbDeviceInterface = new("A5DCBF10-6530-11D2-901F-00C04FB951ED");

        private readonly Action<string, bool> changed;
        private readonly UsbDevices.Debounce debounce = new();
        private HwndSource source;
        private IntPtr registration;

        private UsbWatcher(Action<string, bool> changed) {
            this.changed = changed;
        }

        /// <summary>
        /// Attaches to NINA's main window on its UI thread without waiting for it; <paramref name="attached"/> gets the
        /// watcher, or null while the window doesn't exist yet (try again later).
        /// </summary>
        public static void TryStart(Action<string, bool> changed, Action<UsbWatcher> attached) {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null) {
                attached(null);
                return;
            }
            dispatcher.InvokeAsync(() => {
                try {
                    var window = Application.Current?.MainWindow;
                    var handle = window is null ? IntPtr.Zero : new WindowInteropHelper(window).Handle;
                    if (handle == IntPtr.Zero || HwndSource.FromHwnd(handle) is not { } hwnd) {
                        attached(null);
                        return;
                    }
                    var watcher = new UsbWatcher(changed) { source = hwnd };
                    hwnd.AddHook(watcher.Hook);
                    var filter = new DevBroadcastDeviceInterface {
                        Size = Marshal.SizeOf<DevBroadcastDeviceInterface>(),
                        DeviceType = DbtDevtypDeviceInterface,
                        ClassGuid = UsbDeviceInterface,
                    };
                    watcher.registration = RegisterDeviceNotification(handle, ref filter, 0);
                    attached(watcher);
                } catch (Exception ex) {
                    NinaLog.Instance.Debug($"Device watcher not attached: {ex.Message}");
                    attached(null);
                }
            });
        }

        private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) {
            if (msg != WmDeviceChange || lParam == IntPtr.Zero) {
                return IntPtr.Zero;
            }
            try {
                var kind = wParam.ToInt64();
                if (kind != DbtDeviceArrival && kind != DbtDeviceRemoveComplete) {
                    return IntPtr.Zero;
                }
                var type = Marshal.ReadInt32(lParam, 4);
                // DEV_BROADCAST_DEVICEINTERFACE: size, type, reserved, class GUID, then the name. DEV_BROADCAST_PORT: size, type, reserved, name.
                var name = type switch {
                    DbtDevtypDeviceInterface => Marshal.PtrToStringUni(lParam + 28),
                    DbtDevtypPort => Marshal.PtrToStringUni(lParam + 12),
                    _ => null,
                };
                var added = kind == DbtDeviceArrival;
                if (UsbDevices.Describe(name) is { } label && debounce.IsNew(label, added, DateTimeOffset.UtcNow)) {
                    changed(label, added);
                }
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Device change not read: {ex.Message}");
            }
            return IntPtr.Zero;
        }

        public void Dispose() {
            try {
                Application.Current?.Dispatcher.InvokeAsync(() => {
                    source?.RemoveHook(Hook);
                    if (registration != IntPtr.Zero) {
                        UnregisterDeviceNotification(registration);
                        registration = IntPtr.Zero;
                    }
                });
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Device watcher not removed: {ex.Message}");
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DevBroadcastDeviceInterface {
            public int Size;
            public int DeviceType;
            public int Reserved;
            public Guid ClassGuid;
            public short Name;
        }

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr RegisterDeviceNotification(IntPtr recipient, ref DevBroadcastDeviceInterface filter, int flags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterDeviceNotification(IntPtr handle);
    }
}
