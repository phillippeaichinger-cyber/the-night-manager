using NightManager.Core.Analysis;
using NightManager.Core.Contracts;
using NightManager.Core.Settings;
using NightManager.Core.Sync;
using System.IO;
using System.Windows.Media.Imaging;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// The full-size best sub (docs/RIG-VOICE.md, "Wallpaper resolution"): while imaging, one 2048 px JPEG per night
    /// stays on this PC's disk, the night's best so far by the server's own rule (Core BestSubRule). A sub only costs
    /// an encode when it beats the kept one, from the picture NINA already rendered (the FITS is never read again).
    /// Nothing is uploaded unless a phone asks: the bestSubFull command, or straight over the home network.
    /// </summary>
    public sealed partial class NightManagerService {
        private BestSubStore bestSubStore;
        private DateTimeOffset bestSubPrunedAt = DateTimeOffset.MinValue;

        /// <summary>This rig's store (the folder follows the NINA profile).</summary>
        private BestSubStore BestSubs {
            get {
                if (dataDirectory is null) return null;
                var folder = Path.Combine(dataDirectory, "best-full");
                var store = bestSubStore;
                if (store is null || store.Folder != folder) {
                    store = new BestSubStore(folder);
                    bestSubStore = store;
                }
                return store;
            }
        }

        private static string BestSubNight(DateTimeOffset now) =>
            BestSubRule.NightKey(now, (int)Math.Round(TimeZoneInfo.Local.GetUtcOffset(now.UtcDateTime).TotalMinutes));

        /// <summary>A light was graded: keep its full-size picture if it's the night's best so far.</summary>
        private void KeepBestSubFull(BitmapSource image, FrameMetrics metrics, FrameGrade grade, string frameId, DateTimeOffset now) {
            // Pictures switched off in the app: nothing kept that could ever be sent.
            if (image is null || !DataOn(DataFeatures.Thumbnails) || BestSubs is not { } store) return;
            try {
                PruneBestSubs(store, now);
                var night = BestSubNight(now);
                var candidate = new BestSubCandidate {
                    FrameId = frameId, Verdict = grade.Verdict, Score = grade.Score, Hfr = metrics.Hfr, Stars = metrics.Stars,
                    Target = metrics.Target, Filter = metrics.Filter, ExposureSeconds = metrics.ExposureSeconds, At = now,
                };
                if (!store.ShouldKeep(candidate, night)) return;
                var encoded = ThumbnailEncoder.EncodeFull(image, BestSubStore.MaxEdge, BestSubStore.JpegQuality, BestSubStore.MaxBytes);
                if (encoded is null) return;
                store.Save(candidate with { Width = encoded.Width, Height = encoded.Height }, night, encoded.Bytes);
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Full-size best sub not kept: {ex.Message}");
            }
        }

        /// <summary>At most once an hour: nights older than 14 days go.</summary>
        private void PruneBestSubs(BestSubStore store, DateTimeOffset now) {
            if (now - bestSubPrunedAt < TimeSpan.FromHours(1)) return;
            bestSubPrunedAt = now;
            var removed = store.Prune(now);
            if (removed > 0) NinaLog.Instance.Debug($"Full-size best sub: {removed} old night(s) deleted.");
        }

        /// <summary>
        /// The bestSubFull command: queue the night's picture for the server, which answers with a signed upload link
        /// to best/{obs}/{setup}/{night}.jpg (deleted there after a day). Returns at once; the upload follows within
        /// seconds and the phone asks the server for its link.
        /// </summary>
        private string SendBestSubFull(RemoteCommand command) {
            if (sync is null) throw new InvalidOperationException("The Night Manager isn't connected yet.");
            if (!DataOn(DataFeatures.Thumbnails)) throw new InvalidOperationException("Sub pictures are switched off for this observatory.");
            var night = command.Args?.GetValueOrDefault("night");
            if (night is not null && !BestSubRule.IsNightKey(night)) throw new InvalidOperationException("That isn't a night.");
            if (BestSubs?.Find(night) is not { } found) {
                throw new InvalidOperationException("This PC has no full-size picture of that night (they're kept 14 days, by an up-to-date plugin).");
            }
            var bytes = File.ReadAllBytes(found.Path);
            sync.Enqueue(new BestSubFullItem {
                Id = SyncEngine.NewId(), Timestamp = DateTimeOffset.UtcNow, Night = found.Night, FrameId = found.Meta?.FrameId,
                Width = found.Meta?.Width ?? 0, Height = found.Meta?.Height ?? 0, Bytes = bytes.LongLength,
            }, bytes);
            return $"Sending the full-size best sub of {found.Night} ({bytes.Length / 1024} KB).";
        }

        /// <summary>For the local link: the kept picture, straight from disk.</summary>
        private (string FrameId, byte[] Jpeg)? LocalBestSubFull(string night) {
            if (!DataOn(DataFeatures.Thumbnails) || BestSubs?.Find(night) is not { } found) return null;
            try {
                return (found.Meta?.FrameId ?? "", File.ReadAllBytes(found.Path));
            } catch (IOException) {
                return null;
            }
        }
    }
}
