using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LocalFiles.Mcp;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using UglyToad.PdfPig;

namespace LocalFiles.Mcp.Tests
{
    /// <summary>Readable PDFs that were marked as damaged for good: dense CAD pages, one bad page, a reader that stopped, slow files.</summary>
    [TestClass]
    public class PdfReadingTests
    {
        private const string CrashEnv = "LFM_TEST_PDF_CRASH";
        private string _root, _files;

        [TestInitialize]
        public void Init()
        {
            _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "_lfm_pdf_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            _files = Path.Combine(_root, "r");
            Directory.CreateDirectory(_files);
        }

        [TestCleanup]
        public void Cleanup()
        {
            Environment.SetEnvironmentVariable(CrashEnv, null);
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(_root, true); } catch { }
        }

        private static string Say(string text) => $"BT /F1 12 Tf 50 750 Td ({text}) Tj ET\n";

        /// <summary>One page per content; a content that starts with '!' gets a filter that does not exist, so that page cannot be read.</summary>
        private string Pdf(string name, params string[] contents)
        {
            string path = Path.Combine(_files, name);
            using (var fs = File.Create(path))
            {
                var offsets = new List<long>();
                void W(string s) { var b = Encoding.ASCII.GetBytes(s); fs.Write(b, 0, b.Length); }
                void Obj(string body) { offsets.Add(fs.Position); W($"{offsets.Count} 0 obj\n{body}\nendobj\n"); }
                W("%PDF-1.4\n");
                Obj("<< /Type /Catalog /Pages 2 0 R >>");
                Obj($"<< /Type /Pages /Kids [{string.Join(" ", contents.Select((c, i) => $"{4 + i * 2} 0 R"))}] /Count {contents.Length} >>");
                Obj("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
                for (int i = 0; i < contents.Length; i++)
                {
                    bool bad = contents[i].StartsWith("!");
                    string c = bad ? contents[i].Substring(1) : contents[i];
                    Obj($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 3 0 R >> >> /Contents {5 + i * 2} 0 R >>");
                    Obj($"<< /Length {c.Length} {(bad ? "/Filter /NoSuchFilter " : "")}>>\nstream\n{c}\nendstream");
                }
                long xref = fs.Position;
                W($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n" + string.Concat(offsets.Select(o => $"{o:D10} 00000 n \n")));
                W($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
            }
            return path;
        }

        private static ExtractResponse Read(SandboxedExtractClient client, string path)
        {
            var r = client.Extract(new ExtractRequest { Path = path, Ext = "PDF" }, 60_000, out bool timedOut);
            Assert.IsFalse(timedOut);
            return r;
        }

        private async Task WithIndex(Func<LocalIndexService, LocalContentIndexService, Task> body)
        {
            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            Directory.CreateDirectory(Path.Combine(_root, "_db"));
            using (var index = new LocalIndexService(Path.Combine(_root, @"_db\idx.db"), cfg, guard))
            using (var content = new LocalContentIndexService(Path.Combine(_root, @"_db\c.db"), cfg, guard, index))   // the real, separate reader
            {
                await index.ScanRootsAsync(new[] { _files }, CancellationToken.None);
                await body(index, content);
            }
        }

        private List<string> Sql(string sql)
        {
            var rows = new List<string>();
            using (var c = new SqliteConnection("Data Source=" + Path.Combine(_root, @"_db\c.db")))
            {
                c.Open();
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = sql;
                    using (var r = cmd.ExecuteReader()) while (r.Read()) rows.Add(r.GetValue(0) + "|" + r.GetValue(1));
                }
            }
            return rows;
        }

        /// <summary>A page like the densest CAD drawings: 1.2 million lines.</summary>
        private string DensePdf()
        {
            var lines = new StringBuilder(Say("Dense"));
            var rnd = new Random(1);
            for (int i = 0; i < 1_200_000; i++)
                lines.Append(rnd.Next(1190)).Append(' ').Append(rnd.Next(842)).Append(" m ").Append(rnd.Next(1190)).Append(' ').Append(rnd.Next(842)).Append(" l S\n");
            return Pdf("dense.pdf", Say("First"), lines.ToString(), Say("Last"));
        }

        [TestMethod]
        public void ReaderOutOfMemory_ClosesAtOnce_WithoutAWindow()
        {
            // The page check of the pipelines needs the lines, so this page does not fit. .NET can answer that with an
            // "Assert Failure" window in front of the user, and the reader then hangs until the time limit.
            string f = DensePdf(), small = Pdf("small.pdf", Say("Small"));
            using (var client = new SandboxedExtractClient())
            {
                for (int i = 0; i < 3; i++)
                {
                    var r = client.Extract(new ExtractRequest { Path = f, Ext = "PDF", Mode = "pdf_inspect" }, 45_000, out bool timedOut);
                    Assert.IsFalse(timedOut, "hangs, probably with a window open");
                    Assert.AreEqual("crashed", r.Status, r.Error);
                }
                Assert.AreEqual("Small", Read(client, small).Text, "the next file is read");
            }
        }

        [TestMethod]
        public void DenseDrawingPage_FitsInTheReader()
        {
            string f = DensePdf();
            using (var client = new SandboxedExtractClient())
            {
                var r = Read(client, f);
                Assert.AreEqual("ok", r.Status, r.Error);
                Assert.AreEqual("First\nDense\nLast", r.Text);
                Assert.IsFalse(r.Truncated);
            }
        }

        [TestMethod]
        public void OneBadPage_DoesNotLoseTheOthers()
        {
            var r = ExtractWorker.ExtractFile(new ExtractRequest { Path = Pdf("a.pdf", Say("First"), "!" + Say("Bad"), Say("Last")), Ext = "PDF" });
            Assert.AreEqual("ok", r.Status, r.Error);
            Assert.AreEqual("First\nLast", r.Text);
            Assert.IsTrue(r.Truncated, "a filter must not rely on this text being complete");

            Assert.AreEqual("corrupt", ExtractWorker.ExtractFile(new ExtractRequest { Path = Pdf("b.pdf", "!" + Say("Bad")), Ext = "PDF" }).Status);
        }

        [TestMethod]
        public void PageText_IsTheSameAsPdfPigs()
        {
            string f = Pdf("a.pdf", "q 2 0 0 2 0 0 cm\n" + Say("Beam B1\\) plan") + "10 10 50 50 re W n\n" + Say("S=1/100") + "Q\nBT /F1 9 Tf 1 0 0 1 9 9 Tm [(G) -300 (12)] TJ T* (x) ' ET\n");
            using (var a = PdfDocument.Open(f))
            using (var b = PdfDocument.Open(f))
            {
                b.AddPageFactory<PdfTextPage, PdfTextPageFactory>();
                string expected = a.GetPage(1).Text;
                StringAssert.Contains(expected, "Beam B1) plan");
                Assert.AreEqual(expected, b.GetPage<PdfTextPage>(1).Text);
            }
        }

        [TestMethod]
        public void ReaderThatStops_GetsASecondChance()
        {
            Environment.SetEnvironmentVariable(CrashEnv, "used");
            string a = Pdf("a.pdf", Say("Alpha")), b = Pdf("_crash_test_.pdf", Say("Bravo"));
            using (var client = new SandboxedExtractClient())
            {
                Assert.AreEqual("Alpha", Read(client, a).Text);
                var r = Read(client, b);
                Assert.AreEqual("ok", r.Status, r.Error);
                Assert.AreEqual("Bravo", r.Text);
            }
        }

        [TestMethod]
        public async Task FileThatStopsTheReader_IsTriedThreeTimes_AndReadLaterWhenItChanges()
        {
            string bad = Pdf("_crash_test_.pdf", Say("Bravo"));
            Pdf("a.pdf", Say("Alpha"));
            await WithIndex(async (index, content) =>
            {
                Environment.SetEnvironmentVariable(CrashEnv, "always");
                for (int run = 1; run <= 5; run++)
                {
                    await content.RefreshIncrementalAsync(CancellationToken.None);
                    CollectionAssert.AreEqual(new[] { "crashed|" + Math.Min(run, 3) }, Sql("SELECT reason, retry_count FROM skip_tombstones"), "run " + run);
                }
                Assert.AreEqual(1, content.SearchContent("Alpha").TotalCount, "the other file is not affected");
                Assert.AreEqual(0, content.GetStatus().PendingDocs, "not waiting forever");

                Environment.SetEnvironmentVariable(CrashEnv, null);
                File.SetLastWriteTimeUtc(bad, DateTime.UtcNow.AddMinutes(1));
                await index.ScanRootsAsync(new[] { _files }, CancellationToken.None);
                await content.RefreshIncrementalAsync(CancellationToken.None);
                Assert.AreEqual(1, content.SearchContent("Bravo").TotalCount);
            });
        }

        [TestMethod]
        public void SlowFile_KeepsThePagesReadInTime_OnTheSecondTry()
        {
            string f = Pdf("a.pdf", Enumerable.Range(1, 300).Select(i => Say("Page" + i) + string.Concat(Enumerable.Repeat("1 1 m 2 2 l S\n", 2000))).ToArray());
            var all = ExtractWorker.ExtractFile(new ExtractRequest { Path = f, Ext = "PDF" });
            Assert.AreEqual(300, all.PagesRead);
            Assert.IsFalse(all.Truncated);

            var some = ExtractWorker.ExtractFile(new ExtractRequest { Path = f, Ext = "PDF", StopAfterMs = 1 });
            Assert.AreEqual("ok", some.Status, some.Error);
            Assert.IsTrue(some.PagesRead < 300 && some.Truncated, "stopped at page " + some.PagesRead);
            StringAssert.StartsWith(some.Text, "Page1");

            var row = new ContentCandidateRow { FullPath = f, Ext = "PDF" };
            Assert.AreEqual(0, LocalContentIndexService.RequestFor(row, false).StopAfterMs);
            Assert.IsTrue(LocalContentIndexService.RequestFor(row, true).StopAfterMs > 0);
        }

        [TestMethod]
        public async Task FilesMarkedAsDamagedByOlderVersions_AreReadOnceMore()
        {
            Pdf("a.pdf", Say("Alpha"));
            Pdf("b.pdf", "!" + Say("Bravo"));
            await WithIndex(async (index, content) => await content.RefreshIncrementalAsync(CancellationToken.None));
            // As an older version left it: the readable file is "corrupt", another one needs a password.
            using (var c = new SqliteConnection("Data Source=" + Path.Combine(_root, @"_db\c.db")))
            {
                c.Open();
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = @"
INSERT INTO skip_tombstones(volume_guid, rel_path_key, size_bytes, modified_utc, reason, retry_count, updated_utc)
SELECT volume_guid, rel_path_key, size_bytes, modified_utc, 'corrupt', 2, 0 FROM doc_map;
INSERT INTO skip_tombstones(volume_guid, rel_path_key, size_bytes, modified_utc, reason, retry_count, updated_utc) VALUES ('v', 'x.pdf', 1, 1, 'encrypted', 2, 0);
DELETE FROM doc_map; DELETE FROM body_trigram; DELETE FROM body_bigram;
UPDATE meta SET value = '2' WHERE key = 'extract_rev';";
                    cmd.ExecuteNonQuery();
                }
            }
            SqliteConnection.ClearAllPools();
            await WithIndex(async (index, content) =>
            {
                CollectionAssert.AreEqual(new[] { "encrypted|2" }, Sql("SELECT reason, retry_count FROM skip_tombstones"));
                await content.RefreshIncrementalAsync(CancellationToken.None);
                Assert.AreEqual(1, content.SearchContent("Alpha").TotalCount);
                CollectionAssert.Contains(Sql("SELECT reason, retry_count FROM skip_tombstones"), "corrupt|2", "really unreadable: not tried again");
                Assert.AreEqual("3|", Sql("SELECT value, '' FROM meta WHERE key = 'extract_rev'").Single(), "only once");
            });
        }
    }
}
