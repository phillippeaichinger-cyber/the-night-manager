using NightManager.Core.Analysis;
using NightManager.Core.LocalLink;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NightManager.Plugin.Runtime {
    /// <summary>
    /// Cloud zoom's pictures (docs/CLOUD-ZOOM.md): tiles cut at native resolution and the 1600 px overview, every one
    /// through the frame's single stretch curve (Core ZoomStretch), so neighbouring tiles join without a seam. Only
    /// the pixels of the tile in hand are ever copied: the frame itself is never duplicated here. WPF's own JPEG
    /// encoder, no native library. The local link's encoder (ThumbnailEncoder) is not used or changed.
    /// </summary>
    internal static class ZoomEncoder {
        /// <summary>Rows read for the frame's statistics, and the most values kept from them.</summary>
        private const int SampleRows = 240;
        private const int SampleValues = 240_000;

        private static bool IsMono(BitmapSource image) =>
            image.Format == PixelFormats.Gray8 || image.Format == PixelFormats.Gray16 || image.Format == PixelFormats.Gray32Float || image.Format.Masks.Count == 1;

        /// <summary>
        /// The frame's one curve, from evenly spaced rows across the WHOLE frame (about a megabyte is read, whatever
        /// the sensor's size).
        /// </summary>
        public static ZoomStretch Curve(BitmapSource frame, string frameId) {
            var mono = IsMono(frame);
            var channels = mono ? 1 : 3;
            int width = frame.PixelWidth, height = frame.PixelHeight;
            var wide = new FormatConvertedBitmap(frame, mono ? PixelFormats.Gray16 : PixelFormats.Rgb48, null, 0);
            var rows = Math.Min(height, SampleRows);
            var step = Math.Max(1, width * rows / (SampleValues / channels));
            var perRow = (width + step - 1) / step;
            var sample = new ushort[rows * perRow * channels];
            var line = new ushort[width * channels];
            var n = 0;
            for (var r = 0; r < rows; r++) {
                var y = rows == 1 ? 0 : (int)((long)r * (height - 1) / (rows - 1));
                wide.CopyPixels(new Int32Rect(0, y, width, 1), line, width * channels * 2, 0);
                for (var x = 0; x < width; x += step) {
                    for (var c = 0; c < channels; c++) sample[n++] = line[x * channels + c];
                }
            }
            return ZoomStretch.FromSample(n == sample.Length ? sample : sample[..n], channels, frameId);
        }

        /// <summary>One tile: cropped, put through the frame's curve, JPEG at quality 80 (lower while it is over the cap). Null if it can't be kept under the cap.</summary>
        public static byte[] Tile(BitmapSource frame, PixelRect rect, ZoomStretch curve) =>
            Jpeg(Display(new CroppedBitmap(frame, new Int32Rect(rect.X, rect.Y, rect.Width, rect.Height)), curve), CloudZoom.MaxTileBytes);

        /// <summary>The whole frame at 1600 px on its long edge, through the same curve.</summary>
        public static (byte[] Jpeg, int Width, int Height)? Overview(BitmapSource frame, ZoomStretch curve) {
            var (w, h) = CloudZoom.OverviewSize(frame.PixelWidth, frame.PixelHeight);
            if (w == 0) return null;
            var scale = (double)w / frame.PixelWidth;
            BitmapSource small = scale < 1.0 ? new TransformedBitmap(frame, new ScaleTransform(scale, scale)) : frame;
            var display = Display(small, curve);
            return Jpeg(display, CloudZoom.MaxOverviewBytes) is { } jpeg ? (jpeg, display.PixelWidth, display.PixelHeight) : null;
        }

        /// <summary>A kept JPEG (the full-size best sub), decoded once for cutting tiles. Already stretched: no curve applies.</summary>
        public static BitmapSource Decode(byte[] jpeg) {
            using var stream = new MemoryStream(jpeg);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            frame.Freeze();
            return frame;
        }

        /// <summary>8-bit gray or BGR for the JPEG encoder, by the frame's curve.</summary>
        private static BitmapSource Display(BitmapSource part, ZoomStretch curve) {
            var mono = IsMono(part);
            var channels = mono ? 1 : 3;
            var wide = new FormatConvertedBitmap(part, mono ? PixelFormats.Gray16 : PixelFormats.Rgb48, null, 0);
            int width = wide.PixelWidth, height = wide.PixelHeight;
            var pixels = new ushort[width * height * channels];
            wide.CopyPixels(pixels, width * channels * 2, 0);
            var display = curve.Apply(pixels);
            if (!mono) {
                // Rgb48 → Bgr24 (what the JPEG encoder takes).
                for (var i = 0; i < display.Length; i += 3) (display[i], display[i + 2]) = (display[i + 2], display[i]);
            }
            var result = BitmapSource.Create(width, height, 96, 96, mono ? PixelFormats.Gray8 : PixelFormats.Bgr24, null, display, width * channels);
            result.Freeze();
            return result;
        }

        private static byte[] Jpeg(BitmapSource image, int maxBytes) {
            for (var quality = CloudZoom.JpegQuality; quality >= CloudZoom.MinJpegQuality; quality -= 10) {
                var encoder = new JpegBitmapEncoder { QualityLevel = quality };
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var stream = new MemoryStream();
                encoder.Save(stream);
                if (stream.Length <= maxBytes) return stream.ToArray();
            }
            return null;
        }
    }
}
