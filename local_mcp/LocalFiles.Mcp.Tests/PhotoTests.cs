using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalFiles.Mcp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LocalFiles.Mcp.Tests
{
    /// <summary>Photos by date and photos that look alike.</summary>
    [TestClass]
    public class PhotoTests
    {
        private string _root;
        private LocalAnalysisService _analysis;

        [TestInitialize]
        public void Start()
        {
            _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "_lfm_photo_" + Guid.NewGuid().ToString("N").Substring(0, 10));
            Directory.CreateDirectory(_root);
            var cfg = new LocalMcpConfig();
            _analysis = new LocalAnalysisService(cfg, new LocalPathGuard(cfg), null) { NeverOrganizeOverride = _ => false };
        }

        [TestCleanup]
        public void End() { try { Directory.Delete(_root, true); } catch { } }

        /// <summary>A made-up landscape: soft shapes from a few sine waves, different for each seed. shift moves the camera (in 1/1000 of the width).</summary>
        private static BitmapSource Scene(int seed, int w, int h, int shift = 0, int brighter = 0)
        {
            var r = new Random(seed);
            var waves = Enumerable.Range(0, 7).Select(_ => (Fx: r.NextDouble() * 14 - 7, Fy: r.NextDouble() * 14 - 7, P: r.NextDouble() * 6.28, A: 15 + r.NextDouble() * 25)).ToArray();
            var px = new byte[w * h * 3];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    double u = (double)x / w + shift / 1000.0, v = (double)y / h, s = 128 + brighter;
                    foreach (var k in waves) s += k.A * Math.Sin(k.Fx * u + k.Fy * v + k.P);
                    byte b = (byte)Math.Max(0, Math.Min(255, s));
                    int o = (y * w + x) * 3;
                    px[o] = b; px[o + 1] = (byte)(b * 3 / 4); px[o + 2] = (byte)(255 - b);
                }
            return BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr24, null, px, w * 3);
        }

        /// <summary>White with grey "lines of text".</summary>
        private static BitmapSource Page(int seed, int w = 600, int h = 850)
        {
            var r = new Random(seed);
            var px = Enumerable.Repeat((byte)255, w * h).ToArray();
            for (int line = 60; line < h - 60; line += 18)
                for (int x = 60; x < w - 60;)
                {
                    int word = r.Next(10, 60);
                    for (int yy = 0; yy < 8; yy++) for (int xx = x; xx < Math.Min(w - 60, x + word); xx++) if ((xx + yy) % 3 != 0) px[(line + yy) * w + xx] = 30;
                    x += word + r.Next(5, 12);
                    if (r.Next(12) == 0) break;
                }
            return BitmapSource.Create(w, h, 96, 96, PixelFormats.Gray8, null, px, w);
        }

        private string Jpeg(string name, BitmapSource img, string taken = null, int quality = 90, ushort orientation = 0)
        {
            string path = Path.Combine(_root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var meta = new BitmapMetadata("jpg");
            if (taken != null) meta.SetQuery("/app1/ifd/exif/{ushort=36867}", taken);
            if (orientation != 0) meta.SetQuery("/app1/ifd/{ushort=274}", orientation);
            var enc = new JpegBitmapEncoder { QualityLevel = quality };
            enc.Frames.Add(BitmapFrame.Create(img, null, meta, null));
            using (var fs = File.Create(path)) enc.Save(fs);
            return path;
        }

        private static JsonElement Json(object o) => JsonDocument.Parse(JsonSerializer.Serialize(o)).RootElement;

        [TestMethod]
        public void DateInName_FindsRealDatesOnly()
        {
            var now = new DateTime(2026, 12, 30);
            string D(string n) => LocalAnalysisService.DateInName(n, now)?.ToString("yyyy-MM-dd");
            Assert.AreEqual("2026-03-12", D("IMG_20260312_101010.jpg"));
            Assert.AreEqual("2026-03-12", D("Screenshot 2026-03-12 at 10.10.jpg"));
            Assert.AreEqual("2026-03-12", D("20260312101010.jpg"));
            Assert.AreEqual("2019-01-02", D("WhatsApp Image 2019-01-02 at 7.jpeg"));
            Assert.IsNull(D("IMG_4021.jpg"));
            Assert.IsNull(D("order 202603121.jpg"), "nine digits are a number");
            Assert.IsNull(D("20260230.jpg"), "30 February");
            Assert.IsNull(D("20991231.jpg"), "in the future");
            Assert.IsNull(D("2026-0312.jpg"), "mixed");
        }

        [TestMethod]
        public void PhotosByDate_UsesCameraThenNameThenFile_AndKeepsPairsTogether()
        {
            var img = Scene(1, 160, 120);
            string cam = Jpeg("in\\IMG_1.jpg", img, "2024:03:12 10:00:00");
            string film = Path.Combine(_root, "in", "IMG_1.MOV"), edit = Path.Combine(_root, "in", "IMG_1.AAE"), alone = Path.Combine(_root, "in", "X.AAE"), text = Path.Combine(_root, "in", "notes.txt");
            foreach (string f in new[] { film, edit, alone, text }) File.WriteAllText(f, "x");
            string named = Jpeg("in\\IMG_20230704_120000.jpg", img);
            string wrong = Jpeg("in\\broken clock.jpg", img, "0000:00:00 00:00:00");
            File.SetLastWriteTime(wrong, new DateTime(2022, 11, 5));
            string sub = Jpeg("in\\album\\s.jpg", img, "2024:03:13 10:00:00");
            string dest = Path.Combine(_root, "Pictures");
            string there = Jpeg("Pictures\\2024\\2024-03\\done.jpg", img, "2024:03:20 10:00:00");

            var r = _analysis.PhotosByDate(Path.Combine(_root, "in"), false, dest, false, 5000, CancellationToken.None);
            Assert.AreEqual("2022-11,2023-07,2024-03", string.Join(",", r.Buckets.Select(b => b.Name)));
            Assert.AreEqual(Path.Combine(dest, "2024", "2024-03"), r.Buckets[2].DestinationDir);
            CollectionAssert.AreEquivalent(new[] { cam, film, edit }, r.Buckets[2].Sources, "the film and the edits of a photo go with it");
            Assert.AreEqual("3 1 1", $"{r.FromCamera} {r.FromName} {r.FromFile}");

            r = _analysis.PhotosByDate(Path.Combine(_root, "in"), true, dest, true, 5000, CancellationToken.None);
            Assert.AreEqual("2022,2023,2024", string.Join(",", r.Buckets.Select(b => b.Name)));
            Assert.IsTrue(r.Buckets[2].Sources.Contains(sub));

            r = _analysis.PhotosByDate(dest, true, dest, false, 5000, CancellationToken.None);
            Assert.AreEqual("0 1", $"{r.Files} {r.AlreadyThere}", there + " is in its place already");

            r = _analysis.PhotosByDate(Path.Combine(_root, "in"), false, dest, false, 2, CancellationToken.None);
            Assert.AreEqual("2 3", $"{r.Files} {r.NotShown}", "a very large folder is done in parts, oldest first");
        }

        [TestMethod]
        public void HeicDate_IsFound()
        {
            // The boxes of a HEIC photo as far as they are read, and its EXIF block (the one of a JPEG) after them.
            byte[] jpg = File.ReadAllBytes(Jpeg("a.jpg", Scene(1, 160, 120), "2021:08:09 01:02:03"));
            int at = Encoding.ASCII.GetString(jpg).IndexOf("Exif", StringComparison.Ordinal);
            byte[] Box(string type, byte[] body)
            {
                int n = body.Length + 8;
                return new[] { (byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n }.Concat(Encoding.ASCII.GetBytes(type)).Concat(body).ToArray();
            }
            byte[] ispe = Box("ispe", new byte[] { 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 200 });
            byte[] meta = Box("meta", new byte[4].Concat(Box("iinf", Encoding.ASCII.GetBytes("....Exif...."))).Concat(Box("iprp", Box("ipco", ispe))).ToArray());
            string path = Path.Combine(_root, "b.heic");
            File.WriteAllBytes(path, Box("ftyp", Encoding.ASCII.GetBytes("heic0000")).Concat(meta).Concat(Box("mdat", jpg.Skip(at).ToArray())).ToArray());
            Assert.AreEqual(new DateTime(2021, 8, 9, 1, 2, 3), LocalAnalysisService.DateTaken(path, DateTime.Now));
        }

        /// <summary>The smallest TIFF with a size, the EXIF directory and the date in it; mark = bytes 2 and 3 (raw files have their own).</summary>
        private static byte[] Tiff(string date, byte a = 42, byte b = 0, uint exifAt = 50)
        {
            var o = new List<byte> { (byte)'I', (byte)'I', a, b, 8, 0, 0, 0, 3, 0 };
            void Entry(ushort tag, ushort type, uint n, uint v) { o.AddRange(BitConverter.GetBytes(tag)); o.AddRange(BitConverter.GetBytes(type)); o.AddRange(BitConverter.GetBytes(n)); o.AddRange(BitConverter.GetBytes(v)); }
            Entry(256, 4, 1, 640); Entry(257, 4, 1, 480); Entry(0x8769, 4, 1, exifAt);
            o.AddRange(new byte[4]);                                  // 50
            o.AddRange(new byte[] { 1, 0 }); Entry(0x9003, 2, 20, 68); o.AddRange(new byte[4]);   // 68
            o.AddRange(Encoding.ASCII.GetBytes(date + "\0"));
            return o.ToArray();
        }

        [TestMethod]
        public void TiffAndRawDates_AreRead_AndMadeUpPositionsDoNoHarm()
        {
            foreach (var (name, a, b) in new[] { ("a.tif", (byte)42, (byte)0), ("a.orf", (byte)'R', (byte)'O'), ("a.rw2", (byte)0x55, (byte)0) })
            {
                string f = Path.Combine(_root, name);
                File.WriteAllBytes(f, Tiff("2020:02:03 04:05:06", a, b));
                Assert.AreEqual(new DateTime(2020, 2, 3, 4, 5, 6), LocalAnalysisService.DateTaken(f, DateTime.Now), name);
            }
            // A JPEG whose EXIF directory points far outside: the size of the picture is still found.
            byte[] bad = Tiff("2020:02:03 04:05:06", exifAt: 0x7FFFFFFF);
            byte[] app1 = Encoding.ASCII.GetBytes("Exif\0\0").Concat(bad).ToArray();
            byte[] jpg = File.ReadAllBytes(Jpeg("a.jpg", Scene(1, 160, 120)));
            var made = jpg.Take(2).Concat(new byte[] { 0xFF, 0xE1, (byte)((app1.Length + 2) >> 8), (byte)(app1.Length + 2) }).Concat(app1).Concat(jpg.Skip(2)).ToArray();
            var u = new PipelineUnit();
            ImagePipelineAdapter.ReadDimensions(new MemoryStream(made), u);
            Assert.AreEqual("160x120 True ", $"{u.Width}x{u.Height} {u.HasExif} {u.DateTaken}");
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern bool CreateHardLinkW(string link, string file, IntPtr none);

        [TestMethod]
        public void PhotosByDate_NeverSplitsAPhotoAndItsFilm_AndHardLinksAreOnePhoto()
        {
            string dir = Path.Combine(_root, "in"), dest = Path.Combine(_root, "Pictures");
            Jpeg("in\\1.jpg", Scene(1, 160, 120), "2020:01:01 10:00:00");
            Jpeg("in\\2.jpg", Scene(2, 160, 120));   // no date of the camera: the date of the file
            File.SetLastWriteTime(Path.Combine(dir, "2.jpg"), new DateTime(2021, 5, 1));
            foreach (string x in new[] { "2.MOV", "2.xmp" }) { File.WriteAllText(Path.Combine(dir, x), "x"); File.SetLastWriteTime(Path.Combine(dir, x), new DateTime(2023, 1, 1)); }

            var r = _analysis.PhotosByDate(dir, false, dest, false, 2, CancellationToken.None);
            Assert.AreEqual("1 3 1 0 0", $"{r.Files} {r.NotShown} {r.FromCamera} {r.FromName} {r.FromFile}", "the three files of photo 2 wait for the next plan together");
            r = _analysis.PhotosByDate(dir, false, dest, false, 10, CancellationToken.None);
            Assert.AreEqual("2020-01:1,2021-05:3", string.Join(",", r.Buckets.Select(b => b.Name + ":" + b.Sources.Count)), "edits made later stay with their photo");

            Assert.IsTrue(CreateHardLinkW(Path.Combine(dir, "link.jpg"), Path.Combine(dir, "1.jpg"), IntPtr.Zero));
            Assert.AreEqual(0, Json(_analysis.FindSimilarPhotos(new List<string> { dir })).GetProperty("group_count").GetInt32(), "two names of one file free nothing");
        }

        [TestMethod]
        public void SimilarPhotos_FindsSeriesAndCopies_NotOtherPictures()
        {
            string best = Jpeg("a\\IMG_1.jpg", Scene(5, 1200, 900));
            string small = Jpeg("b\\from chat.jpg", Scene(5, 400, 300), quality: 40);
            string next = Jpeg("a\\IMG_2.jpg", Scene(5, 1000, 750, shift: 8, brighter: 6));
            string turned = Jpeg("a\\turned.jpg", new TransformedBitmap(Scene(5, 800, 600), new RotateTransform(270)), orientation: 6);
            for (int i = 10; i < 40; i++) Jpeg($"other\\{i}.jpg", Scene(i, 400, 300));
            for (int i = 0; i < 12; i++) Jpeg($"pages\\{i}.jpg", Page(i));
            for (int i = 0; i < 3; i++) Jpeg($"plain\\{i}.jpg", BitmapSource.Create(200, 150, 96, 96, PixelFormats.Gray8, null, Enumerable.Repeat((byte)(60 * i + 40), 200 * 150).ToArray(), 200));
            File.WriteAllText(Path.Combine(_root, "broken.jpg"), new string('x', 500));

            var r = Json(_analysis.FindSimilarPhotos(new List<string> { _root }));
            var groups = r.GetProperty("groups").EnumerateArray().ToList();
            Assert.AreEqual(1, groups.Count, r.ToString());
            Assert.AreEqual(best, groups[0].GetProperty("recommended_keep").GetString(), "the one with the most pixels is kept");
            CollectionAssert.AreEquivalent(new[] { small, next, turned }, groups[0].GetProperty("duplicates").EnumerateArray().Select(x => x.GetString()).ToList());
            Assert.AreEqual(1, r.GetProperty("unreadable_files").GetInt32());
            Assert.IsTrue(r.GetProperty("complete").GetBoolean());
        }
    }
}
