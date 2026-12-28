using NightManager.Core.Contracts;
using NightManager.Core.Site;
using NightManager.Core.Commands;
using System.IO;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// NINA's custom horizon: read from the file the profile names (so the app can show and edit it) and written when
    /// one is drawn on the phone. A new file is written next to NINA's other files and the profile pointed at it; a
    /// horizon file the owner made by hand is never overwritten.
    /// </summary>
    public sealed partial class NightManagerService {
        private string horizonReadPath;
        private DateTime horizonReadAt;

        private static string HorizonFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "N.I.N.A", "Horizons");

        /// <summary>From the tick: read the profile's horizon file again when the path or the file changed.</summary>
        private void TickHorizon() {
            try {
                var path = profiles.ActiveProfile?.AstrometrySettings?.HorizonFilePath;
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) {
                    if (collector.Horizon is not null) {
                        collector.Horizon = null;
                        horizonReadPath = null;
                    }
                    return;
                }
                var written = File.GetLastWriteTimeUtc(path);
                if (path == horizonReadPath && written == horizonReadAt) {
                    return;
                }
                horizonReadPath = path;
                horizonReadAt = written;
                var points = Horizon.Parse(File.ReadAllText(path));
                collector.Horizon = points is null ? null : new HorizonState { Name = Path.GetFileName(path), Alt = Horizon.Resample(points) };
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                NinaLog.Instance.Debug($"Horizon file not read: {ex.Message}");
            }
        }

        /// <summary>The phone's drawing: saved as a NINA horizon file and chosen in this rig's profile.</summary>
        private string SetHorizonFromPhone(RemoteCommand command) {
            var altitudes = Horizon.Decode(command.Args);
            var settings = profiles.ActiveProfile?.AstrometrySettings ?? throw new InvalidOperationException("NINA has no active profile.");
            var name = EquipmentActions.Arg(command, "name");
            Directory.CreateDirectory(HorizonFolder);
            var path = Path.Combine(HorizonFolder, Horizon.FileName(name, RigName ?? "horizon"));
            File.WriteAllText(path, Horizon.Write(altitudes, name));
            // A profile setting: changed on NINA's UI thread (its views listen to it), directly when there's no UI.
            OnUi(() => {
                settings.HorizonFilePath = path;
                return true;
            });
            horizonReadPath = null; // read it back on the next tick
            TickHorizon();
            PushSnapshot();
            NinaLog.Instance.Info($"Custom horizon from the phone saved to {path} and chosen in the profile");
            return $"Horizon saved in NINA ({Path.GetFileName(path)}). NINA's altitude charts, Target Scheduler and \"above horizon\" conditions use it now.";
        }
    }
}
