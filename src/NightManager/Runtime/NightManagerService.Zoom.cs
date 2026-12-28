using NightManager.Core.Analysis;
using NightManager.Core.Contracts;
using NightManager.Core.Settings;
using NightManager.Core.Sync;
using System.IO;
using System.Windows.Media.Imaging;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// Cloud zoom (docs/CLOUD-ZOOM.md): a phone away from home zooms into the newest sub. The picture NINA rendered
    /// for the newest light is remembered (one frame, by reference: no copy when NINA hands it over frozen, and the
    /// local link's own copy is shared when it has one); the frame before it is let go at once. Nothing is encoded
    /// until a phone asks (the zoomTiles command), and then on a worker thread: NINA's imaging and sequence threads
    /// are never held up, and nothing here touches equipment or the sequence. The local Wi-Fi link is not changed.
    /// </summary>
    public sealed partial class NightManagerService {
        private sealed class ZoomFrame(string id, BitmapSource image) {
            public string Id { get; } = id;
            public BitmapSource Image { get; } = image;
            /// <summary>The frame's one stretch curve: worked out at the first zoom into it, then reused.</summary>
            public ZoomStretch Curve { get; set; }
        }

        private readonly object zoomGate = new();
        private ZoomFrame zoomFrame;

        /// <summary>The newest light's rendered picture, for zooming (only while pictures may be sent, and the plan has zoom).</summary>
        private void RememberForZoom(string frameId, BitmapSource image) {
            if (image is null || !DataOn(DataFeatures.Frames) || !DataOn(DataFeatures.Thumbnails) || !planFeatures.Has(NightManager.Core.Plans.PlanFeatures.Zoom)) {
                lock (zoomGate) zoomFrame = null;
                return;
            }
            try {
                if (!image.IsFrozen) {
                    // The local link froze a copy of this very frame a moment ago: use that one, never a second copy.
                    BitmapSource shared;
                    lock (localFramesGate) shared = localFrames.FirstOrDefault(f => f.Id == frameId).Image;
                    if (shared is not null) {
                        image = shared;
                    } else {
                        if (!image.CanFreeze) return;
                        image = image.Clone();
                        image.Freeze();
                    }
                }
                lock (zoomGate) zoomFrame = new ZoomFrame(frameId, image);
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"Zoom: sub not kept: {ex.Message}");
            }
        }

        /// <summary>
        /// The zoomTiles command: cut what was asked for, queue the answer (the grid and each picture's size) and the
        /// pictures; the server answers with one upload link per picture and the sync engine sends them, once each.
        /// </summary>
        private Task<string> SendZoomTiles(RemoteCommand command) {
            if (sync is null) throw new InvalidOperationException("The Night Manager isn't connected yet.");
            if (!DataOn(DataFeatures.Thumbnails) || !DataOn(DataFeatures.Frames)) throw new InvalidOperationException("Sub pictures are switched off for this observatory.");
            var request = ZoomRequest.Parse(command);
            // Off the thread the command arrived on: cutting and encoding never waits on, or holds up, NINA.
            return Task.Run(() => request.Latest ? ZoomLatest(command.Id, request) : ZoomBest(command.Id, request));
        }

        private string ZoomLatest(string requestId, ZoomRequest request) {
            ZoomFrame frame;
            lock (zoomGate) frame = zoomFrame;
            if (frame is null) throw new InvalidOperationException("NINA has no sub in memory to zoom into yet. It works on the newest sub taken since NINA started.");
            ZoomStretch curve;
            lock (frame) curve = frame.Curve ??= ZoomEncoder.Curve(frame.Image, frame.Id);
            return QueueZoom(requestId, request, frame.Image, curve, frame.Id, null);
        }

        /// <summary>
        /// A night's best sub: tiles of the 2048 px copy kept on this PC (round 1: the original file is not read
        /// again, so the answer's width and height are the kept copy's, and it is already stretched).
        /// </summary>
        private string ZoomBest(string requestId, ZoomRequest request) {
            if (BestSubs?.Find(request.Night) is not { } found) {
                throw new InvalidOperationException("This PC has no full-size picture of that night (they're kept 14 days, by an up-to-date plugin).");
            }
            var image = ZoomEncoder.Decode(File.ReadAllBytes(found.Path));
            var frameId = found.Meta?.FrameId ?? found.Night;
            return QueueZoom(requestId, request, image, ZoomStretch.None($"best|{found.Night}|{frameId}"), frameId, found.Night);
        }

        private string QueueZoom(string requestId, ZoomRequest request, BitmapSource image, ZoomStretch curve, string frameId, string night) {
            var grid = new ZoomGrid(image.PixelWidth, image.PixelHeight);
            var pictures = new List<ZoomPicture>();
            if (request.Overview) {
                if (ZoomEncoder.Overview(image, curve) is { } overview) {
                    pictures.Add(new ZoomPicture(CloudZoom.OverviewKey, 0, 0, 0, overview.Width, overview.Height, overview.Jpeg));
                }
            } else {
                var tiles = request.Resolve(grid);
                if (tiles.Count == 0) throw new InvalidOperationException("Those tiles are outside the picture.");
                foreach (var (level, col, row, rect) in tiles) {
                    if (ZoomEncoder.Tile(image, rect, curve) is { } jpeg) {
                        pictures.Add(new ZoomPicture(CloudZoom.TileKey(level, col, row), level, col, row, rect.Width, rect.Height, jpeg));
                    }
                }
            }
            if (pictures.Count == 0) throw new InvalidOperationException("That part of the sub couldn't be made small enough to send.");
            var (item, blob) = ZoomPack.Build(SyncEngine.NewId(), DateTimeOffset.UtcNow, requestId, frameId, night, grid, curve.Id, pictures);
            sync.Enqueue(item, blob);
            return $"Sending {pictures.Count} zoom picture{(pictures.Count == 1 ? "" : "s")} ({blob.Length / 1024} KB).";
        }
    }
}
