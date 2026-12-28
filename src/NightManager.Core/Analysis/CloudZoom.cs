using NightManager.Core.Contracts;
using NightManager.Core.LocalLink;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NightManager.Core.Analysis;

/// <summary>
/// Cloud zoom (docs/CLOUD-ZOOM.md, contract version 1): a phone asks for parts of the newest sub at native
/// resolution; this PC cuts 512 px tiles, all with ONE stretch curve per frame so they join without seams, and
/// uploads them through the server's links. Everything here is plain arithmetic (no pictures, no NINA), so it is
/// tested on any OS; the JPEG encoding lives in the plugin (ZoomEncoder).
/// </summary>
public static class CloudZoom {
    public const int Version = 1;
    public const int TileSize = 512;
    /// <summary>The server's upload link for a tile refuses anything larger.</summary>
    public const int MaxTileBytes = 256 * 1024;
    public const int MaxOverviewBytes = 512 * 1024;
    /// <summary>The overview's long edge.</summary>
    public const int OverviewEdge = 1600;
    public const int MaxTiles = 16;
    public const int JpegQuality = 80;
    /// <summary>A picture still over its cap at this quality is left out (never sent oversized).</summary>
    public const int MinJpegQuality = 40;
    public const string OverviewKey = "overview";

    /// <summary>A picture's name within a request: "level-col-row".</summary>
    public static string TileKey(int level, int col, int row) => $"{level}-{col}-{row}";

    /// <summary>What the server names a picture's upload link: the item's id, '#', the picture's key.</summary>
    public static string UploadId(string itemId, string key) => $"{itemId}#{key}";

    /// <summary>Splits an upload link's itemId: (item, key), or (the whole id, null) for an ordinary one-picture item.</summary>
    public static (string ItemId, string? Key) SplitUploadId(string uploadItemId) {
        var at = uploadItemId.IndexOf('#');
        return at < 0 ? (uploadItemId, null) : (uploadItemId[..at], uploadItemId[(at + 1)..]);
    }

    /// <summary>The overview's size: the frame scaled down (never up) so its long edge is at most 1600 px.</summary>
    public static (int Width, int Height) OverviewSize(int width, int height) {
        if (width <= 0 || height <= 0) return (0, 0);
        var scale = Math.Min(1.0, (double)OverviewEdge / Math.Max(width, height));
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }
}

/// <summary>A frame cut into 512 px tiles: column 0 is the left edge, row 0 the top; the last column and row are smaller.</summary>
public readonly record struct ZoomGrid(int Width, int Height, int TileSize = CloudZoom.TileSize) {
    public int Columns => Width <= 0 ? 0 : (Width + TileSize - 1) / TileSize;
    public int Rows => Height <= 0 ? 0 : (Height + TileSize - 1) / TileSize;
    /// <summary>Round 1 cuts native resolution only.</summary>
    public int Levels => 1;

    /// <summary>The tile's rectangle in the frame's own pixels; null outside the frame or at a level this grid has not.</summary>
    public PixelRect? Rect(int level, int col, int row) {
        if (level != 0 || col < 0 || row < 0 || col >= Columns || row >= Rows) return null;
        int x = col * TileSize, y = row * TileSize;
        return new PixelRect(x, y, Math.Min(TileSize, Width - x), Math.Min(TileSize, Height - y));
    }

    /// <summary>
    /// "Check stars": the tiles under nine points (the centre, the four corners, the middle of each edge), each once,
    /// row by row. A frame of fewer than three tiles across or down gives fewer.
    /// </summary>
    public IReadOnlyList<(int Col, int Row)> Stars() {
        if (Columns == 0 || Rows == 0) return [];
        int[] cols = [0, (Columns - 1) / 2, Columns - 1], rows = [0, (Rows - 1) / 2, Rows - 1];
        var seen = new HashSet<(int, int)>();
        var list = new List<(int, int)>();
        foreach (var row in rows) foreach (var col in cols) if (seen.Add((col, row))) list.Add((col, row));
        return list;
    }
}

/// <summary>What a zoomTiles command asks for (its payload, docs/CLOUD-ZOOM.md §3).</summary>
public sealed record ZoomRequest {
    /// <summary>True: the newest sub. False: the best sub of <see cref="Night"/>.</summary>
    public required bool Latest { get; init; }
    public string? Night { get; init; }
    public int Level { get; init; }
    public bool Overview { get; init; }
    public bool Stars { get; init; }
    /// <summary>The tiles asked for by name (empty for the overview and the star set).</summary>
    public IReadOnlyList<(int Col, int Row)> Tiles { get; init; } = [];

    /// <summary>Reads the command. Throws InvalidOperationException with words for the phone when it makes no sense.</summary>
    public static ZoomRequest Parse(RemoteCommand command) {
        if (command.Payload is not { ValueKind: JsonValueKind.Object } payload) throw new InvalidOperationException("The zoom request came without its details.");
        if (payload.TryGetProperty("v", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var version) && version > CloudZoom.Version) {
            throw new InvalidOperationException("This zoom request needs a newer Night Manager plugin. Update the plugin in NINA.");
        }
        var frame = payload.TryGetProperty("frame", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() ?? "" : "";
        string? night = null;
        if (frame != "latest") {
            night = frame.StartsWith("best:", StringComparison.Ordinal) ? frame[5..] : null;
            if (night is null || !BestSubRule.IsNightKey(night)) throw new InvalidOperationException("That isn't a sub this PC can zoom into.");
        }
        var level = payload.TryGetProperty("level", out var l) && l.ValueKind == JsonValueKind.Number && l.TryGetInt32(out var lv) ? lv : 0;
        if (!payload.TryGetProperty("tiles", out var tiles)) throw new InvalidOperationException("The zoom request names no tiles.");
        if (tiles.ValueKind == JsonValueKind.String) {
            return tiles.GetString() switch {
                "overview" => new ZoomRequest { Latest = night is null, Night = night, Overview = true },
                "stars" => new ZoomRequest { Latest = night is null, Night = night, Level = level, Stars = true },
                _ => throw new InvalidOperationException("The zoom request names no tiles."),
            };
        }
        if (tiles.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("The zoom request names no tiles.");
        var list = new List<(int, int)>();
        foreach (var tile in tiles.EnumerateArray()) {
            // { col, row } as the server stores them; [col, row] is read too.
            int col, row;
            if (tile.ValueKind == JsonValueKind.Object && tile.TryGetProperty("col", out var c) && tile.TryGetProperty("row", out var r)
                && c.ValueKind == JsonValueKind.Number && r.ValueKind == JsonValueKind.Number && c.TryGetInt32(out col) && r.TryGetInt32(out row)) {
            } else if (tile.ValueKind == JsonValueKind.Array && tile.GetArrayLength() == 2 && tile[0].ValueKind == JsonValueKind.Number && tile[1].ValueKind == JsonValueKind.Number
                && tile[0].TryGetInt32(out col) && tile[1].TryGetInt32(out row)) {
            } else {
                continue;
            }
            if (!list.Contains((col, row)) && list.Count < CloudZoom.MaxTiles) list.Add((col, row));
        }
        if (list.Count == 0) throw new InvalidOperationException("The zoom request names no tiles.");
        return new ZoomRequest { Latest = night is null, Night = night, Level = level, Tiles = list };
    }

    /// <summary>The tiles to cut from a frame of this grid, in order: those asked for that exist (the rest are skipped).</summary>
    public IReadOnlyList<(int Level, int Col, int Row, PixelRect Rect)> Resolve(ZoomGrid grid) {
        if (Overview) return [];
        var wanted = Stars ? grid.Stars() : Tiles;
        var list = new List<(int, int, int, PixelRect)>();
        foreach (var (col, row) in wanted) {
            if (grid.Rect(Level, col, row) is { } rect && list.Count < CloudZoom.MaxTiles) list.Add((Level, col, row, rect));
        }
        return list;
    }
}

/// <summary>
/// One frame's stretch: a 65 536-entry table from 16-bit to 8-bit, worked out once from a sample of the WHOLE frame
/// and then used for every tile and the overview. The same screen stretch as the thumbnail (ThumbnailStretch): a frame
/// NINA already stretched is only scaled to 8 bits, a linear one gets the midtones transfer.
/// </summary>
public sealed class ZoomStretch {
    private readonly byte[] lut;

    /// <summary>Names the curve: tiles with the same id join without seams. Up to 64 characters.</summary>
    public string Id { get; }
    public bool Stretched { get; }

    private ZoomStretch(byte[] lut, string id, bool stretched) {
        this.lut = lut;
        Id = id;
        Stretched = stretched;
    }

    /// <summary>From a sample of the whole frame's 16-bit pixels (interleaved, 1 or 3 channels).</summary>
    public static ZoomStretch FromSample(ushort[] sample, int channels, string frameId, double targetBackground = 0.2, double shadowsClipping = -2.8) {
        ArgumentNullException.ThrowIfNull(sample);
        var table = new byte[65536];
        var (median, mad) = sample.Length == 0 ? (1.0, 0.0) : ThumbnailStretch.MedianAndMad(sample, channels);
        var stretched = median < ThumbnailStretch.LinearMedian;
        if (!stretched) {
            for (var v = 0; v < table.Length; v++) table[v] = (byte)(v >> 8);
        } else {
            var c0 = Math.Clamp(median + shadowsClipping * 1.4826 * mad, 0, 1);
            var x = c0 < 1 ? (median - c0) / (1 - c0) : 0;
            var m = x <= 0 ? 0.5 : ThumbnailStretch.Mtf(targetBackground, x);
            for (var v = 0; v < table.Length; v++) {
                var normalized = v / 65535.0;
                var clipped = normalized <= c0 ? 0 : (normalized - c0) / (1 - c0);
                table[v] = (byte)Math.Round(Math.Clamp(ThumbnailStretch.Mtf(m, clipped), 0, 1) * 255);
            }
        }
        return new ZoomStretch(table, IdFor(frameId, $"{median:R}|{mad:R}|{stretched}"), stretched);
    }

    /// <summary>For a picture that is already 8-bit and stretched (the kept best sub): nothing is changed.</summary>
    public static ZoomStretch None(string frameId) {
        var table = new byte[65536];
        for (var v = 0; v < table.Length; v++) table[v] = (byte)(v >> 8);
        return new ZoomStretch(table, IdFor(frameId, "kept"), false);
    }

    /// <summary>16-bit pixels of any part of the frame → 8-bit, by this frame's one curve.</summary>
    public byte[] Apply(ReadOnlySpan<ushort> pixels) {
        var output = new byte[pixels.Length];
        for (var i = 0; i < pixels.Length; i++) output[i] = lut[pixels[i]];
        return output;
    }

    public byte this[ushort value] => lut[value];

    private static string IdFor(string frameId, string curve) =>
        "s" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{frameId}|{curve}")))[..23].ToLowerInvariant();
}

/// <summary>One picture of a zoom answer, encoded.</summary>
public sealed record ZoomPicture(string Key, int Level, int Col, int Row, int Width, int Height, byte[] Jpeg);

/// <summary>
/// A zoom answer's pictures travel through the outbox as one side-car file: the JPEGs end to end, in the item's own
/// order (the overview first when there is one, then the tiles as listed). Each is found again by the sizes the item
/// declares, which are also exactly what the server's upload links accept.
/// </summary>
public static class ZoomPack {
    /// <summary>The item for these pictures, and their bytes end to end. Pictures over their cap are left out.</summary>
    public static (ZoomTilesItem Item, byte[] Blob) Build(string itemId, DateTimeOffset now, string requestId, string? frameId, string? night, ZoomGrid grid, string stretchId, IReadOnlyList<ZoomPicture> pictures) {
        var overview = pictures.FirstOrDefault(p => p.Key == CloudZoom.OverviewKey && p.Jpeg.Length is > 0 and <= CloudZoom.MaxOverviewBytes);
        var tiles = pictures.Where(p => p.Key != CloudZoom.OverviewKey && p.Jpeg.Length is > 0 and <= CloudZoom.MaxTileBytes).Take(CloudZoom.MaxTiles).ToList();
        using var blob = new MemoryStream();
        if (overview is not null) blob.Write(overview.Jpeg);
        foreach (var tile in tiles) blob.Write(tile.Jpeg);
        var item = new ZoomTilesItem {
            Id = itemId, Timestamp = now, V = CloudZoom.Version, RequestId = requestId, FrameId = frameId, Night = night,
            Width = grid.Width, Height = grid.Height, TileSize = grid.TileSize, Levels = grid.Levels, StretchId = stretchId,
            Overview = overview is null ? null : new ZoomOverviewInfo { Width = overview.Width, Height = overview.Height, Bytes = overview.Jpeg.Length },
            Tiles = tiles.Select(t => new ZoomTileInfo { Level = t.Level, Col = t.Col, Row = t.Row, Bytes = t.Jpeg.Length }).ToList(),
        };
        return (item, blob.ToArray());
    }

    /// <summary>Where a picture sits in the side-car file; null for a key the item doesn't have.</summary>
    public static (long Offset, int Length)? Find(ZoomTilesItem item, string key) {
        long offset = 0;
        if (item.Overview is { } overview) {
            if (key == CloudZoom.OverviewKey) return (0, (int)overview.Bytes);
            offset = overview.Bytes;
        }
        foreach (var tile in item.Tiles) {
            if (CloudZoom.TileKey(tile.Level, tile.Col, tile.Row) == key) return (offset, (int)tile.Bytes);
            offset += tile.Bytes;
        }
        return null;
    }
}
