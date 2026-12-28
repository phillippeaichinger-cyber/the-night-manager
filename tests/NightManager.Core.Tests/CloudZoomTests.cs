using NightManager.Core.Analysis;
using NightManager.Core.Commands;
using NightManager.Core.Contracts;
using NightManager.Core.Json;
using NightManager.Core.LocalLink;
using System.Text.Json;

namespace NightManager.Core.Tests;

/// <summary>Cloud zoom's arithmetic and contract (docs/CLOUD-ZOOM.md): the grid, the one curve per frame, the request, the answer.</summary>
public class CloudZoomTests {
    private static RemoteCommand Command(string payload) => new() {
        Id = "req1", Type = CommandTypes.ZoomTiles, IssuedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
        Payload = payload is null ? null : JsonDocument.Parse(payload).RootElement,
    };

    /// <summary>A synthetic linear sub, 16-bit mono: a faint sky with a gradient across the whole frame, noise, and a few stars.</summary>
    private static ushort[] Frame(int width, int height) {
        var random = new Random(7);
        var pixels = new ushort[width * height];
        for (var y = 0; y < height; y++) {
            for (var x = 0; x < width; x++) {
                var sky = 900 + 500.0 * x / width + 300.0 * y / height;
                pixels[y * width + x] = (ushort)Math.Clamp(sky + random.Next(-40, 41), 0, 65535);
            }
        }
        for (var s = 0; s < 400; s++) pixels[random.Next(pixels.Length)] = (ushort)random.Next(8000, 60000);
        return pixels;
    }

    private static ushort[] Crop(ushort[] frame, int width, PixelRect rect) {
        var part = new ushort[rect.Width * rect.Height];
        for (var y = 0; y < rect.Height; y++) Array.Copy(frame, (rect.Y + y) * width + rect.X, part, y * rect.Width, rect.Width);
        return part;
    }

    // ---------- the grid ----------

    [Test]
    public void Grid_cuts_512_px_tiles_with_smaller_ones_at_the_right_and_bottom_edges() {
        var grid = new ZoomGrid(6248, 4176);
        Assert.That((grid.Columns, grid.Rows, grid.Levels, grid.TileSize), Is.EqualTo((13, 9, 1, 512)));
        Assert.That(grid.Rect(0, 0, 0), Is.EqualTo(new PixelRect(0, 0, 512, 512)));
        Assert.That(grid.Rect(0, 3, 2), Is.EqualTo(new PixelRect(1536, 1024, 512, 512)));
        // 6248 = 12 × 512 + 104; 4176 = 8 × 512 + 80.
        Assert.That(grid.Rect(0, 12, 8), Is.EqualTo(new PixelRect(6144, 4096, 104, 80)));
        Assert.That(grid.Rect(0, 12, 0), Is.EqualTo(new PixelRect(6144, 0, 104, 512)));
    }

    [Test]
    public void Grid_has_no_tile_outside_the_frame_or_at_a_level_it_does_not_cut() {
        var grid = new ZoomGrid(6248, 4176);
        Assert.That(grid.Rect(0, 13, 0), Is.Null);
        Assert.That(grid.Rect(0, 0, 9), Is.Null);
        Assert.That(grid.Rect(0, -1, 0), Is.Null);
        Assert.That(grid.Rect(1, 0, 0), Is.Null);
        Assert.That(new ZoomGrid(0, 0).Columns, Is.Zero);
        // A frame that is an exact number of tiles has no thin last column.
        Assert.That(new ZoomGrid(1024, 512).Columns, Is.EqualTo(2));
        Assert.That(new ZoomGrid(1024, 512).Rect(0, 1, 0), Is.EqualTo(new PixelRect(512, 0, 512, 512)));
    }

    [Test]
    public void Every_tile_together_covers_the_frame_exactly_once() {
        var grid = new ZoomGrid(1300, 700);
        long area = 0;
        for (var row = 0; row < grid.Rows; row++) for (var col = 0; col < grid.Columns; col++) { var r = grid.Rect(0, col, row)!.Value; area += (long)r.Width * r.Height; Assert.That(r.X + r.Width, Is.LessThanOrEqualTo(1300)); Assert.That(r.Y + r.Height, Is.LessThanOrEqualTo(700)); }
        Assert.That(area, Is.EqualTo(1300L * 700));
    }

    [Test]
    public void Stars_are_the_centre_the_four_corners_and_the_middle_of_each_edge() {
        var stars = new ZoomGrid(6248, 4176).Stars();
        Assert.That(stars, Is.EqualTo(new[] { (0, 0), (6, 0), (12, 0), (0, 4), (6, 4), (12, 4), (0, 8), (6, 8), (12, 8) }));
        // A small frame has fewer different tiles; none is named twice.
        Assert.That(new ZoomGrid(1000, 400).Stars(), Is.EqualTo(new[] { (0, 0), (1, 0) }));
        Assert.That(new ZoomGrid(300, 300).Stars(), Is.EqualTo(new[] { (0, 0) }));
        Assert.That(new ZoomGrid(0, 0).Stars(), Is.Empty);
    }

    [Test]
    public void The_overview_is_1600_px_on_its_long_edge_and_never_enlarged() {
        Assert.That(CloudZoom.OverviewSize(6248, 4176), Is.EqualTo((1600, 1069)));
        Assert.That(CloudZoom.OverviewSize(4176, 6248), Is.EqualTo((1069, 1600)));
        Assert.That(CloudZoom.OverviewSize(1200, 800), Is.EqualTo((1200, 800)));
        Assert.That(CloudZoom.OverviewSize(0, 10), Is.EqualTo((0, 0)));
    }

    // ---------- one curve per frame ----------

    [Test]
    public void One_curve_for_the_whole_frame_joins_neighbouring_tiles_without_a_seam() {
        const int width = 1536, height = 1024;
        var frame = Frame(width, height);
        var grid = new ZoomGrid(width, height);
        var curve = ZoomStretch.FromSample(frame, 1, "f1");
        Assert.That(curve.Stretched, Is.True);

        // The same sensor value comes out the same in every tile: that is what "no seam" means.
        var whole = curve.Apply(frame);
        for (var row = 0; row < grid.Rows; row++) {
            for (var col = 0; col < grid.Columns; col++) {
                var rect = grid.Rect(0, col, row)!.Value;
                var tile = curve.Apply(Crop(frame, width, rect));
                for (var y = 0; y < rect.Height; y += 37) for (var x = 0; x < rect.Width; x += 41) {
                    Assert.That(tile[y * rect.Width + x], Is.EqualTo(whole[(rect.Y + y) * width + rect.X + x]));
                }
            }
        }

        // Across the join of two tiles the sky's brightness carries on: the columns either side differ by noise only.
        double Mean(byte[] tile, PixelRect rect, int x) { double sum = 0; for (var y = 0; y < rect.Height; y++) sum += tile[y * rect.Width + x]; return sum / rect.Height; }
        var left = grid.Rect(0, 0, 0)!.Value; var right = grid.Rect(0, 1, 0)!.Value;
        var shared = Math.Abs(Mean(curve.Apply(Crop(frame, width, left)), left, 511) - Mean(curve.Apply(Crop(frame, width, right)), right, 0));
        Assert.That(shared, Is.LessThan(1.0));

        // The fault this replaces: each crop stretched by its own statistics (as the thumbnail stretch would) jumps at the join.
        var own = Math.Abs(Mean(ThumbnailStretch.To8Bit(Crop(frame, width, left), 1), left, 511) - Mean(ThumbnailStretch.To8Bit(Crop(frame, width, right), 1), right, 0));
        Assert.That(own, Is.GreaterThan(shared + 5));
    }

    [Test]
    public void The_curve_matches_the_thumbnail_stretch_of_the_whole_frame_and_has_one_id_per_frame() {
        var frame = Frame(800, 600);
        var curve = ZoomStretch.FromSample(frame, 1, "f1");
        Assert.That(curve.Apply(frame), Is.EqualTo(ThumbnailStretch.To8Bit(frame, 1)));
        Assert.That(ZoomStretch.FromSample(frame, 1, "f1").Id, Is.EqualTo(curve.Id));
        Assert.That(ZoomStretch.FromSample(frame, 1, "f2").Id, Is.Not.EqualTo(curve.Id));
        Assert.That(curve.Id, Has.Length.InRange(1, 64));
        // Monotonic: a brighter pixel is never shown darker.
        for (var v = 1; v < 65536; v += 97) Assert.That(curve[(ushort)v], Is.GreaterThanOrEqualTo(curve[(ushort)(v - 1)]));
    }

    [Test]
    public void A_frame_NINA_already_stretched_is_only_scaled_to_8_bits() {
        var bright = new ushort[10_000];
        for (var i = 0; i < bright.Length; i++) bright[i] = (ushort)(20_000 + i);
        var curve = ZoomStretch.FromSample(bright, 1, "f1");
        Assert.That(curve.Stretched, Is.False);
        Assert.That(curve[0x1234], Is.EqualTo(0x12));
        var none = ZoomStretch.None("best|2026-12-22|f9");
        Assert.That((none[0xff00], none[0x0100], none.Stretched), Is.EqualTo(((byte)0xff, (byte)0x01, false)));
        // Colour: three channels through the same table.
        var colour = ZoomStretch.FromSample([100, 200, 300, 110, 210, 310], 3, "c1");
        Assert.That(colour.Apply([100, 200, 300]), Has.Length.EqualTo(3));
    }

    // ---------- the request ----------

    [Test]
    public void Reads_the_command_payload_tiles_as_objects_or_pairs_each_once() {
        var request = ZoomRequest.Parse(Command("""{"v":1,"frame":"latest","level":0,"tileSize":512,"tiles":[{"col":3,"row":2},{"col":4,"row":2},{"col":3,"row":2}]}"""));
        Assert.That((request.Latest, request.Night, request.Level, request.Overview, request.Stars), Is.EqualTo((true, (string)null, 0, false, false)));
        Assert.That(request.Tiles, Is.EqualTo(new[] { (3, 2), (4, 2) }));
        Assert.That(ZoomRequest.Parse(Command("""{"frame":"latest","tiles":[[1,0],[2,0]]}""")).Tiles, Is.EqualTo(new[] { (1, 0), (2, 0) }));
        var best = ZoomRequest.Parse(Command("""{"v":1,"frame":"best:2026-12-22","tiles":"stars"}"""));
        Assert.That((best.Latest, best.Night, best.Stars), Is.EqualTo((false, "2026-12-22", true)));
        Assert.That(ZoomRequest.Parse(Command("""{"v":1,"frame":"latest","tiles":"overview"}""")).Overview, Is.True);
        // Never more than 16, whatever arrives.
        var many = string.Join(",", Enumerable.Range(0, 40).Select(i => $"{{\"col\":{i},\"row\":0}}"));
        Assert.That(ZoomRequest.Parse(Command($$"""{"frame":"latest","tiles":[{{many}}]}""")).Tiles, Has.Count.EqualTo(16));
    }

    [Test]
    public void Refuses_a_request_it_cannot_read_with_words_for_the_phone() {
        foreach (var bad in new[] { null, """{"frame":"latest"}""", """{"frame":"latest","tiles":[]}""", """{"frame":"latest","tiles":"all"}""", """{"frame":"oldest","tiles":"stars"}""",
            """{"frame":"best:tonight","tiles":"stars"}""", """{"frame":"latest","tiles":[{"col":"a","row":1}]}""", """{"v":2,"frame":"latest","tiles":"stars"}""" }) {
            var error = Assert.Throws<InvalidOperationException>(() => ZoomRequest.Parse(Command(bad)), bad ?? "no payload");
            Assert.That(error!.Message, Is.Not.Empty);
        }
        Assert.That(Assert.Throws<InvalidOperationException>(() => ZoomRequest.Parse(Command("""{"v":2,"frame":"latest","tiles":"stars"}""")))!.Message, Does.Contain("newer"));
    }

    [Test]
    public void Cuts_only_tiles_that_exist_and_skips_the_rest() {
        var grid = new ZoomGrid(6248, 4176);
        var request = ZoomRequest.Parse(Command("""{"frame":"latest","tiles":[{"col":3,"row":2},{"col":13,"row":0},{"col":12,"row":8},{"col":0,"row":99}]}"""));
        var tiles = request.Resolve(grid);
        Assert.That(tiles.Select(t => (t.Col, t.Row)), Is.EqualTo(new[] { (3, 2), (12, 8) }));
        Assert.That(tiles[1].Rect, Is.EqualTo(new PixelRect(6144, 4096, 104, 80)));
        // A level this plugin doesn't cut: nothing, rather than the wrong picture.
        Assert.That(ZoomRequest.Parse(Command("""{"frame":"latest","level":2,"tiles":[{"col":0,"row":0}]}""")).Resolve(grid), Is.Empty);
        Assert.That(ZoomRequest.Parse(Command("""{"frame":"latest","tiles":"stars"}""")).Resolve(grid), Has.Count.EqualTo(9));
        Assert.That(ZoomRequest.Parse(Command("""{"frame":"latest","tiles":"overview"}""")).Resolve(grid), Is.Empty);
        // The kept best sub (2048 × 1365): four columns, three rows; the star set is still nine different tiles.
        Assert.That(ZoomRequest.Parse(Command("""{"frame":"best:2026-12-22","tiles":"stars"}""")).Resolve(new ZoomGrid(2048, 1365)), Has.Count.EqualTo(9));
    }

    [Test]
    public void The_command_is_known_and_needs_no_tick_in_NINA() {
        Assert.That(CommandTypes.All, Does.Contain("zoomTiles"));
        Assert.That(CommandProcessor.AlwaysAllowed, Does.Contain(CommandTypes.ZoomTiles));
    }

    // ---------- the answer ----------

    private static ZoomPicture Picture(string key, int level, int col, int row, int bytes, byte fill) =>
        new(key, level, col, row, 512, 512, Enumerable.Repeat(fill, bytes).ToArray());

    [Test]
    public void The_answer_names_the_grid_and_each_picture_with_its_exact_size() {
        var grid = new ZoomGrid(6248, 4176);
        var pictures = new[] { Picture("0-3-2", 0, 3, 2, 61_000, 1), Picture(CloudZoom.OverviewKey, 0, 0, 0, 300_000, 9) with { Width = 1600, Height = 1069 }, Picture("0-4-2", 0, 4, 2, 59_500, 2) };
        var (item, blob) = ZoomPack.Build("item1", new DateTimeOffset(2026, 12, 23, 18, 20, 5, TimeSpan.Zero), "req1", "f1", null, grid, "s-f1", pictures);
        Assert.That(blob, Has.Length.EqualTo(300_000 + 61_000 + 59_500));

        var json = JsonDocument.Parse(NmJson.Serialize<IngestItem>(item)).RootElement;
        Assert.That(json.GetProperty("type").GetString(), Is.EqualTo("zoomTiles"));
        Assert.That((json.GetProperty("v").GetInt32(), json.GetProperty("requestId").GetString(), json.GetProperty("frameId").GetString()), Is.EqualTo((1, "req1", "f1")));
        Assert.That((json.GetProperty("width").GetInt32(), json.GetProperty("height").GetInt32(), json.GetProperty("tileSize").GetInt32(), json.GetProperty("levels").GetInt32(), json.GetProperty("stretchId").GetString()),
            Is.EqualTo((6248, 4176, 512, 1, "s-f1")));
        var overview = json.GetProperty("overview");
        Assert.That((overview.GetProperty("width").GetInt32(), overview.GetProperty("height").GetInt32(), overview.GetProperty("bytes").GetInt64()), Is.EqualTo((1600, 1069, 300_000L)));
        var tiles = json.GetProperty("tiles").EnumerateArray().Select(t => (t.GetProperty("level").GetInt32(), t.GetProperty("col").GetInt32(), t.GetProperty("row").GetInt32(), t.GetProperty("bytes").GetInt64())).ToList();
        Assert.That(tiles, Is.EqualTo(new[] { (0, 3, 2, 61_000L), (0, 4, 2, 59_500L) }));
    }

    [Test]
    public void Upload_links_are_matched_by_item_id_and_picture_key_as_the_server_names_them() {
        Assert.That(CloudZoom.TileKey(0, 3, 2), Is.EqualTo("0-3-2"));
        Assert.That(CloudZoom.UploadId("item1", CloudZoom.TileKey(0, 3, 2)), Is.EqualTo("item1#0-3-2"));
        Assert.That(CloudZoom.UploadId("item1", CloudZoom.OverviewKey), Is.EqualTo("item1#overview"));
        Assert.That(CloudZoom.SplitUploadId("item1#0-3-2"), Is.EqualTo(("item1", "0-3-2")));
        Assert.That(CloudZoom.SplitUploadId("item1#overview"), Is.EqualTo(("item1", "overview")));
        Assert.That(CloudZoom.SplitUploadId("1a2b3c"), Is.EqualTo(("1a2b3c", (string)null)));
    }

    [Test]
    public void Each_picture_is_found_again_in_the_side_car_file_by_its_key() {
        var pictures = new[] { Picture(CloudZoom.OverviewKey, 0, 0, 0, 1000, 9), Picture("0-3-2", 0, 3, 2, 300, 1), Picture("0-4-2", 0, 4, 2, 200, 2) };
        var (item, blob) = ZoomPack.Build("item1", DateTimeOffset.UtcNow, "req1", "f1", null, new ZoomGrid(6248, 4176), "s", pictures);
        Assert.That(ZoomPack.Find(item, "overview"), Is.EqualTo((0L, 1000)));
        Assert.That(ZoomPack.Find(item, "0-3-2"), Is.EqualTo((1000L, 300)));
        Assert.That(ZoomPack.Find(item, "0-4-2"), Is.EqualTo((1300L, 200)));
        Assert.That(ZoomPack.Find(item, "0-9-9"), Is.Null);
        Assert.That(blob.AsSpan(1000, 300).ToArray().All(b => b == 1) && blob.AsSpan(1300, 200).ToArray().All(b => b == 2), Is.True);
        // Without an overview the tiles start at the beginning.
        var (tilesOnly, _) = ZoomPack.Build("item2", DateTimeOffset.UtcNow, "req1", "f1", null, new ZoomGrid(6248, 4176), "s", pictures.Skip(1).ToList());
        Assert.That(ZoomPack.Find(tilesOnly, "0-3-2"), Is.EqualTo((0L, 300)));
        Assert.That(ZoomPack.Find(tilesOnly, "overview"), Is.Null);
    }

    [Test]
    public void A_picture_over_its_cap_is_left_out_never_sent_oversized() {
        var pictures = new[] { Picture("0-0-0", 0, 0, 0, CloudZoom.MaxTileBytes, 1), Picture("0-1-0", 0, 1, 0, CloudZoom.MaxTileBytes + 1, 2), Picture(CloudZoom.OverviewKey, 0, 0, 0, CloudZoom.MaxOverviewBytes + 1, 9) };
        var (item, blob) = ZoomPack.Build("item1", DateTimeOffset.UtcNow, "req1", "f1", null, new ZoomGrid(2000, 2000), "s", pictures);
        Assert.That(item.Overview, Is.Null);
        Assert.That(item.Tiles.Select(t => (t.Col, t.Bytes)), Is.EqualTo(new[] { (0, (long)CloudZoom.MaxTileBytes) }));
        Assert.That(blob, Has.Length.EqualTo(CloudZoom.MaxTileBytes));
        Assert.That((CloudZoom.MaxTileBytes, CloudZoom.MaxOverviewBytes, CloudZoom.TileSize, CloudZoom.MaxTiles, CloudZoom.OverviewEdge), Is.EqualTo((256 * 1024, 512 * 1024, 512, 16, 1600)));
    }
}
