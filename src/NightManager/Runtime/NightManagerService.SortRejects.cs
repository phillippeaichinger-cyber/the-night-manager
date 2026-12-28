using NightManager.Core.Contracts;
using NightManager.Core.Sessions;
using NightManager.Core.Sorting;
using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// "Move rejected subs" (Core <see cref="RejectSorter"/>): pressed on the phone for a finished night, never by
    /// itself. When a night ends this PC keeps a small list of its lights with their verdicts; the phone's command
    /// checks, moves or undoes against that list. Target Scheduler's database is only ever read.
    /// </summary>
    public sealed partial class NightManagerService {
        private RejectSortService rejectSorting;
        private string rejectSortingFolder;

        private NightManifestStore NightManifests => dataDirectory is null ? null : new NightManifestStore(Path.Combine(dataDirectory, "nights"));

        private RejectSortService RejectSorting {
            get {
                if (dataDirectory is null) return null;
                if (rejectSorting is null || rejectSortingFolder != dataDirectory) {
                    rejectSorting = new RejectSortService(NightManifests, new MoveLog(Path.Combine(dataDirectory, "reject-moves.log")), new RejectSorter());
                    rejectSortingFolder = dataDirectory;
                }
                return rejectSorting;
            }
        }

        /// <summary>The night's lights and verdicts, kept on this PC whether or not a cull list is written.</summary>
        private void KeepNightManifest(SessionEnded ended) {
            try {
                var manifest = NightManifest.From(ended, DateTimeOffset.UtcNow);
                if (manifest.Subs.Count > 0) NightManifests?.Add(manifest);
            } catch (Exception ex) {
                NinaLog.Instance.Warning($"The night's file list could not be saved: {ex.Message}");
            }
        }

        private Task<string> HandleSortRejects(RemoteCommand command, CancellationToken token) {
            var sorting = RejectSorting ?? throw new InvalidOperationException("The Night Manager isn't ready for this yet.");
            var action = command.Args is not null && command.Args.TryGetValue("action", out var a) ? a : RejectSortService.ActionPreview;
            var sessionId = command.Args is not null && command.Args.TryGetValue("sessionId", out var s) ? s : null;
            var profileId = RigId;
            var host = new RejectSortService.Host {
                SequenceRunning = SequenceRunningNow(),
                OpenSessionId = sessions?.CurrentSessionId,
                SchedulerGrades = night => ReadSchedulerGrades(profileId, night),
                Pattern = Settings.RejectedFolderPattern,
                By = command.IssuedBy,
            };
            // Off the command thread's caller: moving a few hundred files on a slow disk takes seconds.
            return Task.Run(() => {
                var answer = sorting.Run(action, sessionId, host, token);
                if (action != RejectSortService.ActionPreview) NinaLog.Instance.Info($"[NightManager] Rejected subs ({action}, night {sessionId}): {answer}");
                return answer;
            }, token);
        }

        /// <summary>
        /// Target Scheduler's grades for the subs it took during this night (read only, as everywhere). No database:
        /// Target Scheduler isn't installed, so the Night Manager's own grades decide. A database that can't be read:
        /// nobody can say, and nothing is moved.
        /// </summary>
        private static SchedulerGrades ReadSchedulerGrades(string profileId, NightManifest night) {
            if (!File.Exists(TargetSchedulerBridge.DatabasePath)) return SchedulerGrades.None;
            try {
                using var connection = new SQLiteConnection($"Data Source={TargetSchedulerBridge.DatabasePath};Read Only=True;Pooling=False;");
                connection.Open();
                connection.BusyTimeout = 5000;

                // Projects whose grader is switched off: Target Scheduler never grades their subs.
                var graderOff = new HashSet<long>();
                if (TableColumns(connection, "project").Contains("enablegrader")) {
                    using var cmd = connection.CreateCommand();
                    cmd.CommandText = "select Id from project where enablegrader = 0";
                    using var r = cmd.ExecuteReader();
                    while (r.Read()) graderOff.Add(r.GetInt64(0));
                }

                var imageColumns = TableColumns(connection, "acquiredimage");
                var subs = new List<SchedulerGrade>();
                using (var cmd = connection.CreateCommand()) {
                    cmd.CommandText = "select * from acquiredimage where acquireddate between @from and @to" + (imageColumns.Contains("profileId") ? " and profileId = @p" : "");
                    cmd.Parameters.AddWithValue("@from", night.StartedAt.AddHours(-1).ToUnixTimeSeconds());
                    cmd.Parameters.AddWithValue("@to", night.EndedAt.AddHours(1).ToUnixTimeSeconds());
                    cmd.Parameters.AddWithValue("@p", profileId);
                    using var r = cmd.ExecuteReader();
                    while (r.Read()) {
                        string fileName = null;
                        try {
                            using var meta = JsonDocument.Parse(r["metadata"] as string ?? "{}");
                            if (meta.RootElement.TryGetProperty("FileName", out var name) && name.ValueKind == JsonValueKind.String) fileName = name.GetString();
                        } catch (JsonException) {
                            // No readable record: counted as a sub whose file isn't named.
                        }
                        var project = imageColumns.Contains("projectId") && r["projectId"] is not DBNull ? Convert.ToInt64(r["projectId"]) : (long?)null;
                        subs.Add(new SchedulerGrade {
                            FileName = fileName,
                            GradingStatus = Convert.ToInt32(r["gradingStatus"]),
                            GraderEnabled = project is not long id || !graderOff.Contains(id),
                        });
                    }
                }
                return new SchedulerGrades { Subs = subs };
            } catch (Exception ex) {
                NinaLog.Instance.Warning($"Target Scheduler's grades could not be read: {ex.Message}");
                return new SchedulerGrades { Unreadable = true };
            }
        }

        private static HashSet<string> TableColumns(SQLiteConnection connection, string table) {
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"pragma table_info({table})";
            using var r = cmd.ExecuteReader();
            while (r.Read()) columns.Add(r["name"] as string);
            return columns;
        }
    }
}
