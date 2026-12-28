using Microsoft.Win32;
using NightManager.Core.Readiness;
using System.Runtime.InteropServices;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// Reads the Windows settings the readiness check looks at (docs/WINDOWS-CHECKS.md lists every key and call). Reads
    /// only: nothing is ever written. Each value is read on its own and left null when Windows won't give it (an
    /// edition without the setting, a locked-down account), so one failure never hides the rest.
    /// </summary>
    public sealed class WindowsFactsReader : IWindowsFactsReader {
        private static readonly Guid SleepSubgroup = new("238c9fa8-0aad-41ed-83f4-97be242c8f20");
        private static readonly Guid SleepAfter = new("29f6c1db-86da-48c5-9fdb-f2b67b1f44da");
        private static readonly Guid HibernateAfter = new("9d7815a6-7ee4-497e-8888-515a05f02364");
        private static readonly Guid VideoSubgroup = new("7516b95f-f776-4464-8c53-06167f40cc99");
        private static readonly Guid ScreenOffAfter = new("3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e");
        private static readonly Guid UsbSubgroup = new("2a737441-1930-4402-8d77-b2bebba308a3");
        private static readonly Guid UsbSelectiveSuspend = new("48e6b7a6-50f5-4782-a5d4-53bb8f07e226");

        public WindowsFacts Read() {
            var mains = Try(OnMains);
            var battery = mains == false;
            var (start, end, automatic) = ActiveHours();
            return new WindowsFacts {
                RestartPending = Try(RestartPending),
                ActiveHoursStart = start,
                ActiveHoursEnd = end,
                ActiveHoursAutomatic = automatic,
                NoRestartWhileLoggedOn = Try(() => Number(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "NoAutoRebootWithLoggedOnUsers") is int v ? v == 1 : (bool?)false),
                OnMainsPower = mains,
                SleepAfterSeconds = Try(() => PowerValue(SleepSubgroup, SleepAfter, battery)),
                HibernateAfterSeconds = Try(() => PowerValue(SleepSubgroup, HibernateAfter, battery)),
                ScreenOffAfterSeconds = Try(() => PowerValue(VideoSubgroup, ScreenOffAfter, battery)),
                ModernStandby = Try(ModernStandby),
                UsbSelectiveSuspend = Try(() => PowerValue(UsbSubgroup, UsbSelectiveSuspend, battery) is int v ? v != 0 : (bool?)null),
                TimeSyncType = TryText(() => Text(@"SYSTEM\CurrentControlSet\Services\W32Time\Parameters", "Type")),
                TimeServiceDisabled = Try(() => Number(@"SYSTEM\CurrentControlSet\Services\W32Time", "Start") is int v ? v == 4 : (bool?)null),
            };
        }

        private static T? Try<T>(Func<T?> read) where T : struct {
            try {
                return read();
            } catch (Exception) {
                return null;
            }
        }

        private static string TryText(Func<string> read) {
            try {
                return read();
            } catch (Exception) {
                return null;
            }
        }

        private static RegistryKey Machine() => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

        private static int? Number(string key, string name) {
            using var machine = Machine();
            using var opened = machine.OpenSubKey(key, writable: false);
            return opened?.GetValue(name) is int value ? value : null;
        }

        private static string Text(string key, string name) {
            using var machine = Machine();
            using var opened = machine.OpenSubKey(key, writable: false);
            return opened?.GetValue(name) as string;
        }

        private static bool Exists(string key) {
            using var machine = Machine();
            using var opened = machine.OpenSubKey(key, writable: false);
            return opened is not null;
        }

        /// <summary>Windows Update or component servicing has left its "restart needed" marker.</summary>
        private static bool? RestartPending() =>
            Exists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired")
            || Exists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending");

        /// <summary>A policy's active hours win over the user's; "automatic" is Windows adjusting them itself.</summary>
        private static (int? Start, int? End, bool? Automatic) ActiveHours() {
            try {
                const string policy = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
                if (Number(policy, "SetActiveHours") == 1 && Number(policy, "ActiveHoursStart") is int ps && Number(policy, "ActiveHoursEnd") is int pe) {
                    return (ps, pe, false);
                }
                const string user = @"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings";
                var automatic = Number(user, "SmartActiveHoursState") is int state ? state == 1 : (bool?)null;
                return (Number(user, "ActiveHoursStart"), Number(user, "ActiveHoursEnd"), automatic);
            } catch (Exception) {
                return (null, null, null);
            }
        }

        private static bool? OnMains() {
            if (!GetSystemPowerStatus(out var status)) return null;
            return status.ACLineStatus switch { 0 => false, 1 => true, _ => null };
        }

        /// <summary>One setting of the active power plan, in its own unit (seconds for the timeouts); null when the plan has no such setting.</summary>
        private static int? PowerValue(Guid subgroup, Guid setting, bool battery) {
            if (PowerGetActiveScheme(IntPtr.Zero, out var schemePointer) != 0 || schemePointer == IntPtr.Zero) return null;
            try {
                var scheme = Marshal.PtrToStructure<Guid>(schemePointer);
                var result = battery
                    ? PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, out var value)
                    : PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, out value);
                return result == 0 ? (int)Math.Min(value, int.MaxValue) : null;
            } finally {
                LocalFree(schemePointer);
            }
        }

        /// <summary>SYSTEM_POWER_CAPABILITIES.AoAc: the PC uses Modern Standby (S0 low power idle) instead of S3 sleep.</summary>
        private static bool? ModernStandby() {
            const int SystemPowerCapabilities = 4;
            const int AoAcOffset = 20;
            var buffer = new byte[128];
            return CallNtPowerInformation(SystemPowerCapabilities, IntPtr.Zero, 0, buffer, buffer.Length) == 0 ? buffer[AoAcOffset] != 0 : null;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SystemPowerStatus {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr handle);

        [DllImport("powrprof.dll")]
        private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerReadACValueIndex(IntPtr rootPowerKey, ref Guid scheme, ref Guid subgroup, ref Guid setting, out uint value);

        [DllImport("powrprof.dll")]
        private static extern uint PowerReadDCValueIndex(IntPtr rootPowerKey, ref Guid scheme, ref Guid subgroup, ref Guid setting, out uint value);

        [DllImport("powrprof.dll")]
        private static extern uint CallNtPowerInformation(int informationLevel, IntPtr inputBuffer, int inputBufferLength, [Out] byte[] outputBuffer, int outputBufferLength);
    }
}
