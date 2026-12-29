using System.Data.SQLite;
using System.Globalization;
using System.IO;
using NightManager.Core.Contracts;
using NightManager.Core.Scheduler;
using NightManager.Core.Settings;
using NINA.Plugin.Interfaces;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// The plugin's part in the fleet's data (docs/FLEET.md, docs/LABELS.md):
    /// - starting values from rigs like this one, kept from the server's answers and handed to the sub-length advice and
    ///   the focus coach, which say where the numbers came from;
    /// - "My optics changed": the grader's lasting star-size reference starts again;
    /// - Target Scheduler's own accept / reject for the night's subs, sent with the ended session;
    /// - Three Point Polar Alignment's first measurement of a run, as an event.
    /// Nothing here moves equipment or changes a sequence.
    /// </summary>
    public sealed partial class NightManagerService {
        /// <summary>The last starting values the server sent (memory only: the next answer after NINA starts brings them again).</summary>
        private volatile FleetStart fleetStart;
        private PolarMeasurementListener polarMeasurements;

        /// <summary>
        /// The optics changed (a new reducer, spacing, a different telescope): the star sizes of earlier nights no longer
        /// describe this rig, so the lasting reference starts again from tonight's accepted subs. Star brightness per
        /// field is kept. Reported as an event, which the server keeps as a label when the owner shares research data.
        /// </summary>
        public string OpticsChanged(string source) {
            try {
                lock (analysisGate) {
                    Lasting().ResetStarSize(DateTimeOffset.UtcNow);
                }
                SaveReferences();
                Enqueue(Event("optics.referenceReset", Severity.Info, "Optics changed",
                    "Star sizes are compared with new nights from now on. Until three nights are in, subs are graded against the last few subs only.",
                    new Dictionary<string, object> { ["source"] = source == "app" ? "app" : "plugin" }));
                sync?.Wake();
                NinaLog.Instance.Info($"Lasting star-size reference reset ({source}).");
                return "Done. Star sizes are compared with new nights from now on.";
            } catch (Exception ex) {
                NinaLog.Instance.Warning($"Lasting reference not reset: {ex.Message}");
                return "That didn't work: " + NightManager.Core.Privacy.PathScrubber.Scrub(ex.Message);
            }
        }

        /// <summary>
        /// Target Scheduler's grading of the subs it recorded for this profile during the session: when each was
        /// acquired and its status. Read-only, two columns, never the images or their metadata. Null when Target
        /// Scheduler isn't installed, its data is switched off, or nothing is graded yet.
        /// </summary>
        private SchedulerGrades SchedulerGradesFor(DateTimeOffset start, DateTimeOffset end) {
            if (!TargetSchedulerBridge.IsInstalled || !File.Exists(TargetSchedulerBridge.DatabasePath) || !DataOn(DataFeatures.Scheduler) || !DataOn(DataFeatures.Frames)) {
                return null;
            }
            var profileId = profiles.ActiveProfile?.Id.ToString();
            if (string.IsNullOrEmpty(profileId)) return null;
            var rows = new List<(long, int)>();
            using var connection = new SQLiteConnection($"Data Source={TargetSchedulerBridge.DatabasePath};Read Only=True;Pooling=False;");
            connection.Open();
            connection.BusyTimeout = 3000;
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "select acquireddate, gradingStatus from acquiredimage where acquireddate >= @from and profileId = @profile order by acquireddate limit 4000";
            cmd.Parameters.AddWithValue("@from", start.ToUnixTimeSeconds() - 60);
            cmd.Parameters.AddWithValue("@profile", profileId);
            using var r = cmd.ExecuteReader();
            while (r.Read()) {
                if (r.IsDBNull(0) || r.IsDBNull(1)) continue;
                rows.Add((r.GetInt64(0), Convert.ToInt32(r.GetValue(1), CultureInfo.InvariantCulture)));
            }
            return SchedulerGrades.Build(rows, start, end);
        }

        /// <summary>A measured polar alignment error, in arcminutes: sent once per alignment run.</summary>
        private void PolarMeasured(double totalArcmin, double? azimuthArcmin, double? altitudeArcmin) {
            var data = new Dictionary<string, object> { ["totalArcmin"] = Math.Round(totalArcmin, 1) };
            if (azimuthArcmin is double az) data["azimuthArcmin"] = Math.Round(az, 1);
            if (altitudeArcmin is double alt) data["altitudeArcmin"] = Math.Round(alt, 1);
            Enqueue(Event("polar.measured", Severity.Info, "Polar alignment measured", $"Three Point Polar Alignment measured {totalArcmin:0.0}′ before any adjustment.", data));
        }

        /// <summary>
        /// Hears Three Point Polar Alignment's error messages, whoever started it. Every reading goes into the run log
        /// (<see cref="NightManager.Core.Analysis.PolarAlignmentLog"/>: first and last of each run ride with the night's
        /// totals), and the first of each run is reported at once: the error as it stood before the user turned a knob.
        /// A run is over after five minutes without a message. The one listener for both.
        /// </summary>
        private sealed class PolarMeasurementListener(NightManagerService owner) : ISubscriber {

            public Task OnMessageReceived(IMessage message) {
                try {
                    var content = message?.Content;
                    if (content is null) return Task.CompletedTask;
                    var now = DateTimeOffset.UtcNow;
                    var type = content.GetType();
                    double? Read(string name) => type.GetProperty(name)?.GetValue(content) is double d && double.IsFinite(d) ? d * 60 : null;
                    var az = Read("AzimuthError");
                    var alt = Read("AltitudeError");
                    var total = Read("TotalError") ?? (az is double a && alt is double b ? Math.Sqrt(a * a + b * b) : (double?)null);
                    bool first;
                    lock (owner.polarLog) first = owner.polarLog.Note(now, alt, az, total) && owner.polarLog.StartedRun;
                    if (first && total is double t) owner.PolarMeasured(t, az, alt);
                } catch (Exception ex) {
                    NinaLog.Instance.Debug($"Polar measurement not read: {ex.Message}");
                }
                return Task.CompletedTask;
            }
        }
    }
}
