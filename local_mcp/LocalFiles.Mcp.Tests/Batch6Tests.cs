using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using LocalFiles.Mcp;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RagServer;
using S = DocumentFormat.OpenXml.Spreadsheet;

namespace LocalFiles.Mcp.Tests
{
    /// <summary>Checklist F3–F6 (batch 6): knowledge base import and 墨消し, name / content index, analysis, pipelines.</summary>
    [TestClass]
    public class Batch6Tests
    {
        private string _root;

        [TestInitialize]
        public void Init()
        {
            _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "_lfm_b6_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_root);
        }

        [TestCleanup]
        public void Cleanup() { try { Directory.Delete(_root, true); } catch { } }

        private string P(string rel)
        {
            string p = Path.Combine(_root, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p));
            return p;
        }

        private string Text(string rel, string text, Encoding enc = null)
        {
            string p = P(rel);
            File.WriteAllText(p, text, enc ?? new UTF8Encoding(false));
            return p;
        }

        private string Dir(string rel) { string p = Path.Combine(_root, rel); Directory.CreateDirectory(p); return p; }

        private static JsonElement Json(object o) => JsonDocument.Parse(JsonSerializer.Serialize(o)).RootElement;

        private static Encoding Sjis
        {
            get { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); return Encoding.GetEncoding(932); }
        }

        private LocalIndexService Index(LocalMcpConfig cfg, LocalPathGuard guard) => new LocalIndexService(P(@"_db\idx.db"), cfg, guard);

        private LocalContentIndexService Content(LocalMcpConfig cfg, LocalPathGuard guard, LocalIndexService index) =>
            new LocalContentIndexService(P(@"_db\c.db"), cfg, guard, index, forceInProcessExtractor: true);

        private static List<string> FileNames(LocalIndexService index, string root) =>
            index.SearchLocal(new LocalSearchQuery { Roots = new List<string> { root }, Kind = "files", Limit = 100 }).Items.Select(i => i.Name).ToList();

        private static async Task<bool> Until(Func<bool> done, int ms)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { if (done()) return true; await Task.Delay(200); }
            return done();
        }

        private static SqliteConnection OpenDb(string db)
        {
            var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
            c.Open();
            return c;
        }

        private static void Sql(SqliteConnection c, string sql)
        {
            using (var cmd = c.CreateCommand()) { cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
        }

        // ---- F4: name index

        [TestMethod]
        public async Task N1_FolderMovedIntoAWatchedPlace_ItsFilesAreFound()
        {
            string watched = Dir("watched"), outside = Dir("outside");
            Text(@"watched\old.txt", "x");
            Text(@"outside\案件A\図面\平面図.txt", "x");
            Text(@"outside\案件A\見積.txt", "x");
            var cfg = new LocalMcpConfig();
            using (var index = Index(cfg, new LocalPathGuard(cfg)))
            {
                await index.ScanRootsAsync(new[] { watched }, CancellationToken.None);
                index.StartWatchers(new[] { watched });
                Directory.Move(Path.Combine(outside, "案件A"), Path.Combine(watched, "案件A"));
                Assert.IsTrue(await Until(() => FileNames(index, watched).Count == 3, 15000), string.Join(",", FileNames(index, watched)));
            }
        }

        [TestMethod]
        public async Task N1_CopiedFolder_ItsFilesAreFoundAtOnce()
        {
            string root = Dir("r");
            Text(@"r\src\a.txt", "x");
            var cfg = new LocalMcpConfig();
            using (var index = Index(cfg, new LocalPathGuard(cfg)))
            {
                await index.ScanRootsAsync(new[] { root }, CancellationToken.None);
                Text(@"r\copy\sub\b.txt", "x");
                index.SyncAffectedPaths(new[] { Path.Combine(root, "copy") });
                CollectionAssert.AreEquivalent(new[] { "a.txt", "b.txt" }, FileNames(index, root));
            }
        }

        [TestMethod]
        public async Task N2_PartialRescanInsideAProject_KeepsProjectFlag()
        {
            string root = Dir("r");
            Text(@"r\proj\package.json", "{}");
            Text(@"r\proj\src\main.txt", "x");
            Text(@"r\proj\src\deep\more.txt", "x");
            Text(@"r\loose.txt", "x");
            var cfg = new LocalMcpConfig();
            using (var index = Index(cfg, new LocalPathGuard(cfg)))
            {
                await index.ScanRootsAsync(new[] { root }, CancellationToken.None);
                CollectionAssert.AreEqual(new[] { "loose.txt" }, FileNames(index, root));
                await index.ScanRootsAsync(new[] { Path.Combine(root, @"proj\src") }, CancellationToken.None);
                CollectionAssert.AreEqual(new[] { "loose.txt" }, FileNames(index, root));
            }
        }

        [TestMethod]
        public async Task N9_CollapsedFolderGroup_ShowsTheRealSpelling()
        {
            string root = Dir("r");
            for (int i = 0; i < 101; i++) Directory.CreateDirectory(Path.Combine(root, "MixedCase", "Sub" + i));
            var cfg = new LocalMcpConfig();
            using (var index = Index(cfg, new LocalPathGuard(cfg)))
            {
                await index.ScanRootsAsync(new[] { root }, CancellationToken.None);
                var r = index.SearchLocal(new LocalSearchQuery { Roots = new List<string> { root }, Kind = "folders", NameContains = "Sub" });
                Assert.AreEqual(Path.Combine(root, "MixedCase"), r.Items.Single().FullPath);
            }
        }

        [TestMethod]
        public async Task N11_CI1_UnpluggedDrive_IsNotListed_AndNotGivenUp()
        {
            string root = Dir("r");
            Text(@"r\a.txt", "青葉の図面");
            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            using (var index = Index(cfg, guard))
            using (var content = Content(cfg, guard, index))
            {
                await index.ScanRootsAsync(new[] { root }, CancellationToken.None);
                Assert.AreEqual(1, index.SearchLocal(new LocalSearchQuery { Kind = "files", NameContains = "a" }).TotalCount);

                // The same rows now belong to a USB drive that is not plugged in.
                const string gone = @"\\?\Volume{00000000-0000-0000-0000-00000000dead}\";
                using (var c = OpenDb(P(@"_db\idx.db")))
                    Sql(c, $"PRAGMA foreign_keys=OFF; UPDATE entries SET volume_guid='{gone}'; UPDATE volumes SET volume_guid='{gone}', mount_path='Q:\\';");
                await Task.Delay(2200);   // the list of connected drives is kept for 2 s
                Assert.AreEqual(0, index.SearchLocal(new LocalSearchQuery { Kind = "files", NameContains = "a" }).TotalCount, "an unplugged drive's files cannot be opened");
                Assert.AreEqual(0, index.SearchLocal(new LocalSearchQuery { Kind = "folders" }).TotalCount);
                Assert.AreEqual(1, index.ListContentCandidates(new HashSet<string> { "TXT" }).Count, "still known, so its text is not purged");
                var st = await content.RefreshIncrementalAsync(CancellationToken.None);
                Assert.AreEqual(0, st.PendingDocs, "nothing to do until the drive is back");
                Assert.AreEqual(0, st.SkippedCorrupt, "no permanent skip");
            }
        }

        [TestMethod]
        public async Task CI1_FileMissingForAMoment_IsReadLater()
        {
            string root = Dir("r"), f = Text(@"r\a.txt", "青葉の図面"), away = Path.Combine(_root, "away.txt");
            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            using (var index = Index(cfg, guard))
            using (var content = Content(cfg, guard, index))
            {
                await index.ScanRootsAsync(new[] { root }, CancellationToken.None);
                File.Move(f, away);
                await content.RefreshIncrementalAsync(CancellationToken.None);
                File.Move(away, f);
                await content.RefreshIncrementalAsync(CancellationToken.None);
                Assert.AreEqual(1, content.SearchContent("青葉").TotalCount);
            }
        }

        [TestMethod]
        public async Task N16_WatcherSurvivesABusyDatabase()
        {
            string root = Dir("r");
            var cfg = new LocalMcpConfig();
            using (var index = Index(cfg, new LocalPathGuard(cfg)))
            {
                await index.ScanRootsAsync(new[] { root }, CancellationToken.None);
                index.StartWatchers(new[] { root });
                using (var c = OpenDb(P(@"_db\idx.db")))
                {
                    Sql(c, "BEGIN IMMEDIATE;");
                    Text(@"r\first.txt", "x");
                    await Task.Delay(40000);   // longer than the 30 s the database waits for a lock
                    Sql(c, "ROLLBACK;");
                }
                Text(@"r\second.txt", "x");
                Assert.IsTrue(await Until(() => FileNames(index, root).Count == 2, 15000), string.Join(",", FileNames(index, root)));
            }
        }

        // ---- F4: content index

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

        [TestMethod]
        public async Task CI2_SecondHardlink_IsNotPendingForever()
        {
            string root = Dir("r"), f = Text(@"r\a.txt", "青葉の図面");
            Assert.IsTrue(CreateHardLinkW(Path.Combine(root, "b.txt"), f, IntPtr.Zero));
            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            using (var index = Index(cfg, guard))
            using (var content = Content(cfg, guard, index))
            {
                await index.ScanRootsAsync(new[] { root }, CancellationToken.None);
                var st = await content.RefreshIncrementalAsync(CancellationToken.None);
                Assert.AreEqual(1, st.IndexedDocs);
                Assert.AreEqual(0, st.PendingDocs);
            }
        }

        private static void Docx(string path, string body, string header = null, string styles = null)
        {
            const string ns = "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"";
            const string rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            const string ct = "application/vnd.openxmlformats-officedocument.wordprocessingml.";
            if (File.Exists(path)) File.Delete(path);
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                void Add(string name, string xml)
                {
                    using (var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false))) w.Write("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" + xml);
                }
                Add("[Content_Types].xml", "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/>"
                    + $"<Override PartName=\"/word/document.xml\" ContentType=\"{ct}document.main+xml\"/>"
                    + (styles != null ? $"<Override PartName=\"/word/styles.xml\" ContentType=\"{ct}styles+xml\"/>" : "")
                    + (header != null ? $"<Override PartName=\"/word/header1.xml\" ContentType=\"{ct}header+xml\"/>" : "") + "</Types>");
                Add("_rels/.rels", $"<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"{rel}/officeDocument\" Target=\"word/document.xml\"/></Relationships>");
                Add("word/_rels/document.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">"
                    + (styles != null ? $"<Relationship Id=\"rId1\" Type=\"{rel}/styles\" Target=\"styles.xml\"/>" : "")
                    + (header != null ? $"<Relationship Id=\"rId2\" Type=\"{rel}/header\" Target=\"header1.xml\"/>" : "") + "</Relationships>");
                Add("word/document.xml", $"<w:document {ns}><w:body>{body}</w:body></w:document>");
                if (styles != null) Add("word/styles.xml", $"<w:styles {ns}>{styles}</w:styles>");
                if (header != null) Add("word/header1.xml", $"<w:hdr {ns}><w:p><w:r><w:t>{header}</w:t></w:r></w:p></w:hdr>");
            }
        }

        private static string Para(string t) => $"<w:p><w:r><w:t>{t}</w:t></w:r></w:p>";

        [TestMethod]
        public async Task CI3_FileThatGotAPassword_LosesItsOldText()
        {
            string root = Dir("r"), f = P(@"r\a.docx");
            Docx(f, Para("青葉の図面"));
            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            using (var index = Index(cfg, guard))
            using (var content = Content(cfg, guard, index))
            {
                await index.ScanRootsAsync(new[] { root }, CancellationToken.None);
                await content.RefreshIncrementalAsync(CancellationToken.None);
                Assert.AreEqual(1, content.SearchContent("青葉").TotalCount);
                File.WriteAllBytes(f, new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.Concat(new byte[2000]).ToArray());
                await index.ScanRootsAsync(new[] { root }, CancellationToken.None);
                var st = await content.RefreshIncrementalAsync(CancellationToken.None);
                Assert.AreEqual(1, st.SkippedEncrypted);
                Assert.AreEqual(0, content.SearchContent("青葉").TotalCount, "the file has a password now");
            }
        }

        [TestMethod]
        public async Task CI4_HeaderText_AndEscapedDxfText_AreFound_ByBothSearches()
        {
            string root = Dir("r");
            Docx(P(@"r\a.docx"), Para("本文"), header: "工事名 青葉マンション");
            Text(@"r\b.dxf", "0\r\nSECTION\r\n2\r\nENTITIES\r\n0\r\nTEXT\r\n8\r\n0\r\n1\r\n\\U+9752\\U+8449配置図\r\n0\r\nMTEXT\r\n8\r\n0\r\n1\r\n{\\fMS Gothic|b0;中央}駅前\r\n0\r\nENDSEC\r\n0\r\nEOF\r\n");
            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            using (var index = Index(cfg, guard))
            using (var content = Content(cfg, guard, index))
            {
                await index.ScanRootsAsync(new[] { root }, CancellationToken.None);
                await content.RefreshIncrementalAsync(CancellationToken.None);
                CollectionAssert.AreEquivalent(new[] { "a.docx", "b.dxf" }, content.SearchContent("青葉").Items.Select(i => i.Name).ToList());
                Assert.AreEqual(1, content.SearchContent("中央駅前").TotalCount);
                using (var engine = new PipelineEngine(guard, index, new LocalAnalysisService(cfg, guard, index),
                    new PipelineCheckpointStore(P(@"_store\x"), guard.PrivatePaths), new PipelinePresetStore(P(@"_store\p.json")),
                    new SandboxedExtractClient(forceInProcess: true), ownsExtractor: true, content: content))
                    CollectionAssert.AreEquivalent(new[] { "a.docx", "b.dxf" }, Names(Run(engine, new { roots = new[] { root }, require_any = new[] { "青葉" } })));
            }
        }

        // ---- F5: analysis

        [TestMethod]
        public async Task D1_DatedDocuments_AreAskedAbout_NotCalledOld()
        {
            string root = Dir("r");
            void F(string name, int size, int daysAgo) => File.SetLastWriteTimeUtc(Text(@"r\" + name, new string('x', size)), DateTime.UtcNow.AddDays(-daysAgo));
            F("議事録_20261203.txt", 10, 20); F("議事録_20261210.txt", 20, 13); F("議事録_20261217.txt", 30, 6);
            F("定例R6.12.3.txt", 11, 20); F("定例R6.12.10.txt", 21, 13);
            F("図面_backup_20261210.txt", 12, 20); F("図面.txt", 22, 13);
            F("見積_v1.txt", 13, 20); F("見積_v2.txt", 23, 13);
            F("写し_20261203.txt", 14, 20); F("写し_20261210.txt", 14, 13);
            F("計画_v1_20261203.txt", 15, 20); F("計画_v2_20261210.txt", 25, 13);
            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            using (var index = Index(cfg, guard))
            {
                await index.ScanRootsAsync(new[] { root }, CancellationToken.None);
                var r = Json(new LocalAnalysisService(cfg, guard, index).FindVersions(new List<string> { root }));
                var roles = r.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("name").GetString(), i => i.GetProperty("role").GetString());
                Assert.AreEqual("check", roles["議事録_20261203.txt"]);
                Assert.AreEqual("check", roles["議事録_20261210.txt"]);
                Assert.AreEqual("keep", roles["議事録_20261217.txt"]);
                Assert.AreEqual("check", roles["定例R6.12.3.txt"]);
                Assert.AreEqual("older", roles["図面_backup_20261210.txt"]);
                Assert.AreEqual("older", roles["見積_v1.txt"]);
                Assert.AreEqual("older", roles["写し_20261203.txt"], "same size = copy");
                Assert.AreEqual("older", roles["計画_v1_20261203.txt"]);
            }
        }

        [TestMethod]
        public void D2_VersionWords_AreNotFoundInsideOtherWords()
        {
            foreach (string s in new[] { "dev1", "conv2", "Threshold", "gold", "bold", "scaffold", "semifinal", "photocopy" })
            {
                Assert.AreEqual(TextFolding.FoldForSearch(s), LocalAnalysisService.VersionBase(s), s);
                Assert.IsFalse(LocalAnalysisService.HasExplicitVersionMarker(s), s);
            }
            foreach (var (s, b) in new[] { ("report_v2", "report"), ("reportV2", "report"), ("設計v2", "設計"), ("report_old", "report"), ("ReportFinal", "Report"),
                ("見積old", "見積"), ("report-final2", "report"), ("spec rev.3", "spec"), ("report2v3", "report2"), ("図面旧", "図面") })
            {
                Assert.AreEqual(TextFolding.FoldForSearch(b), LocalAnalysisService.VersionBase(s), s);
                Assert.IsTrue(LocalAnalysisService.HasExplicitVersionMarker(s), s);
            }
        }

        [TestMethod]
        public void D3_Grep_ReadsShiftJisAndUtf16()
        {
            string root = Dir("r");
            Text(@"r\sjis.txt", "一行目\r\n青葉の図面\r\n", Sjis);
            Text(@"r\utf8.txt", "青葉の図面\r\n");
            Text(@"r\u16.txt", "path to 青葉 folder and more plain text here\r\n", new UnicodeEncoding(false, false));
            File.WriteAllBytes(P(@"r\bin.txt"), new byte[] { 1, 0, 0, 0, 5, 0, 0, 0, 1, 2, 3 });
            var cfg = new LocalMcpConfig();
            var r = Json(new LocalAnalysisService(cfg, new LocalPathGuard(cfg), null).GrepLocalFiles(new List<string> { root }, "青葉", types: new List<string> { "txt" }));
            CollectionAssert.AreEquivalent(new[] { "sjis.txt", "u16.txt", "utf8.txt" }, r.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()).ToList());
        }

        [TestMethod]
        public void D5_Cleanup_ListsOnce_AndCountsEverything()
        {
            string root = Dir("r");
            for (int i = 0; i < 120; i++) Directory.CreateDirectory(Path.Combine(root, "in", "empty" + i));
            for (int i = 0; i < 60; i++) File.SetLastWriteTimeUtc(Text($@"r\in\l{i}.log", "x"), DateTime.UtcNow.AddDays(-90));
            var cfg = new LocalMcpConfig();
            var r = Json(new LocalAnalysisService(cfg, new LocalPathGuard(cfg), null).FindCleanupCandidates(new List<string> { root, Path.Combine(root, "in") }));
            Assert.AreEqual(100, r.GetProperty("empty_folders").EnumerateArray().Select(x => x.GetString()).Distinct().Count());
            Assert.AreEqual(120, r.GetProperty("empty_folders_total").GetInt32());
            Assert.AreEqual(60, r.GetProperty("old_temp_files_total").GetInt32());
        }

        [TestMethod]
        public void D6_Compare_SaysWhatItCouldNotRead()
        {
            Text(@"a\x.txt", "same");
            string b = Text(@"b\x.txt", "same");
            var cfg = new LocalMcpConfig();
            var svc = new LocalAnalysisService(cfg, new LocalPathGuard(cfg), null);
            using (new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var r = Json(svc.CompareFolders(Path.Combine(_root, "a"), Path.Combine(_root, "b"), compareHash: true));
                Assert.AreEqual("unreadable", r.GetProperty("different")[0].GetProperty("reason").GetString());
            }
            // A folder without read permission.
            Text(@"a\locked\y.txt", "y"); Text(@"b\locked\y.txt", "y");
            var di = new DirectoryInfo(Path.Combine(_root, @"a\locked"));
            var rule = new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User,
                System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny);
            var acl = di.GetAccessControl();
            acl.AddAccessRule(rule); di.SetAccessControl(acl);
            try
            {
                var r = Json(svc.CompareFolders(Path.Combine(_root, "a"), Path.Combine(_root, "b")));
                Assert.AreEqual(1, r.GetProperty("unreadable_dirs_count").GetInt32());
                Assert.AreEqual("locked", r.GetProperty("unreadable_dirs")[0].GetString());
                Assert.AreEqual(0, r.GetProperty("only_in_b_count").GetInt32(), "not \"missing\", only unread");
            }
            finally { acl.RemoveAccessRule(rule); di.SetAccessControl(acl); }
        }

        [TestMethod]
        public void D7_DiskUsage_FolderRowsIncludeSubfolders()
        {
            string root = Dir("r");
            Text(@"r\top.txt", new string('x', 5)); Text(@"r\a\f.txt", new string('x', 10)); Text(@"r\a\b\g.txt", new string('x', 100)); Text(@"r\a\b\c\d\h.txt", new string('x', 1000));
            var cfg = new LocalMcpConfig();
            var r = Json(new LocalAnalysisService(cfg, new LocalPathGuard(cfg), null).AnalyzeDiskUsage(root, depth: 2));
            var rows = r.GetProperty("folders").EnumerateArray().ToDictionary(x => x.GetProperty("folder").GetString().Substring(root.Length), x => (x.GetProperty("logical_bytes").GetInt64(), x.GetProperty("file_count").GetInt64()));
            Assert.AreEqual((1110L, 3L), rows[@"\a"]);
            Assert.AreEqual((1100L, 2L), rows[@"\a\b"]);
            Assert.AreEqual(2, rows.Count);
            Assert.AreEqual(1115, r.GetProperty("total_logical_bytes").GetInt64());
        }

        // ---- F6: pipelines

        private PipelineEngine Engine(LocalMcpConfig cfg = null)
        {
            cfg = cfg ?? new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            return new PipelineEngine(guard, null, new LocalAnalysisService(cfg, guard, null),
                new PipelineCheckpointStore(P(@"_store\x"), guard.PrivatePaths), new PipelinePresetStore(P(@"_store\p.json")),
                new SandboxedExtractClient(forceInProcess: true), ownsExtractor: true);
        }

        private static JsonElement Run(PipelineEngine e, object args) => Json(e.Handle(Json(args), false, null, CancellationToken.None));

        private static List<string> Names(JsonElement r) => r.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()).ToList();

        private static object[] Stage(object s) => new[] { s };

        [TestMethod]
        public void P1_Dedup_KeepsTheCopyThatPassesTheStages()
        {
            string root = Dir("in");
            Text(@"in\old\a.txt", "same content"); Text(@"in\current\report.txt", "same content");
            Text(@"in\b\x.txt", "other content!"); Text(@"in\b\2026-12 見積.txt", "other content!");
            using (var e = Engine())
            {
                CollectionAssert.Contains(Names(Run(e, new { roots = new[] { root }, stages = Stage(new { name = "p", path_exclude_any = new[] { "\\old\\" } }) })), "report.txt");
                CollectionAssert.AreEqual(new[] { "2026-12 見積.txt" }, Names(Run(e, new { roots = new[] { root }, stages = Stage(new { name = "n", filename_regex = "見積" }) })));
                CollectionAssert.Contains(Names(Run(e, new { roots = new[] { root }, stages = Stage(new { name = "n", exclude_filename_any = new[] { "x." } }) })), "2026-12 見積.txt");
                CollectionAssert.AreEqual(new[] { "2026-12 見積.txt" }, Names(Run(e, new { roots = new[] { root }, require_any = new[] { "見積" } })), "keyword in the name");
            }
        }

        [TestMethod]
        public void P2_Refine_WithFactsTheRunDidNotRead_AsksForANewRun()
        {
            string root = Dir("in");
            Text(@"in\a.txt", "青葉の図面"); Text(@"in\b.txt", "別の文書です");
            using (var e = Engine())
            {
                JsonElement Refine(string run, object stage) => Run(e, new { action = "refine", run_id = run, stages = Stage(stage) });
                string id = Run(e, new { roots = new[] { root }, stages = Stage(new { name = "s", min_size_bytes = 1 }) }).GetProperty("run_id").GetString();
                Assert.ThrowsExactly<ArgumentException>(() => Refine(id, new { name = "t", require_any = new[] { "青葉" } }));
                Assert.ThrowsExactly<ArgumentException>(() => Refine(id, new { name = "i", image_min_width_px = 100 }));
                Assert.ThrowsExactly<ArgumentException>(() => Run(e, new { action = "refine", run_id = id, classify_buckets = Stage(new { name = "x", match_any = new[] { "青葉" } }) }));
                Assert.AreEqual(1, Names(Refine(id, new { name = "n", filename_regex = "^a" })).Count, "name rules still refine");

                // Text was read; PDF page size and image size were not.
                id = Run(e, new { roots = new[] { root }, require_any = new[] { "青葉", "文書" } }).GetProperty("run_id").GetString();
                Assert.AreEqual(1, Names(Refine(id, new { name = "t", require_any = new[] { "青葉" } })).Count);
                Assert.ThrowsExactly<ArgumentException>(() => Refine(id, new { name = "p", pdf_min_width_pt = 500 }));
                Assert.ThrowsExactly<ArgumentException>(() => Refine(id, new { name = "i", image_orientation = "landscape" }));
            }
        }

        [TestMethod]
        public void P3_TypesInTheCall_ReplaceThePresetsTypes()
        {
            string root = Dir("in");
            File.WriteAllBytes(P(@"in\a.jpg"), new byte[200 * 1024]);
            File.WriteAllBytes(P(@"in\b.png"), new byte[200 * 1024 + 1]);
            using (var e = Engine())
            {
                Assert.AreEqual(1, Run(e, new { preset = "photos_clean", roots = new[] { root }, types = new[] { "png" } }).GetProperty("source_files_total").GetInt32());
                Assert.AreEqual(1, Run(e, new { preset = "photos_clean", roots = new[] { root }, types = new[] { "png", "jpg" }, spec = new { source = new { types = new[] { "jpg" } } } }).GetProperty("source_files_total").GetInt32());
            }
        }

        [TestMethod]
        public void P4_EveryTextTypeIsReadForKeywords()
        {
            string root = Dir("in");
            var exts = new[] { "markdown", "conf", "scss", "rb", "php", "bash", "gradle", "targets", "slnx", "jsonl", "srt", "vtt", "iss", "txt" };
            int n = 0;
            foreach (string x in exts) Text($@"in\f{n++}.{x}", "青葉 " + x);
            using (var e = Engine())
                CollectionAssert.AreEquivalent(exts, Names(Run(e, new { roots = new[] { root }, require_any = new[] { "青葉" } })).Select(f => Path.GetExtension(f).Substring(1)).ToList());
        }

        private static byte[] Tiff(int w, int h, bool le, int padTo)
        {
            var b = new byte[padTo + 64];
            int ifd = padTo;   // IFD behind the picture data, as most programs write it
            void W16(int o, int v) { b[o] = (byte)(le ? v : v >> 8); b[o + 1] = (byte)(le ? v >> 8 : v); }
            void W32(int o, int v) { if (le) { W16(o, v & 0xFFFF); W16(o + 2, v >> 16); } else { W16(o, v >> 16); W16(o + 2, v & 0xFFFF); } }
            b[0] = b[1] = (byte)(le ? 'I' : 'M');
            W16(2, 42); W32(4, ifd);
            W16(ifd, 2);
            W16(ifd + 2, 256); W16(ifd + 4, 4); W32(ifd + 6, 1); W32(ifd + 10, w);
            W16(ifd + 14, 257); W16(ifd + 16, 3); W32(ifd + 18, 1); W16(ifd + 22, h);
            return b;
        }

        private static byte[] Heic(int w, int h, int rot, int padTo)
        {
            var ms = new MemoryStream();
            void U32(int v) { ms.WriteByte((byte)(v >> 24)); ms.WriteByte((byte)(v >> 16)); ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)v); }
            void T(string s) { foreach (char c in s) ms.WriteByte((byte)c); }
            U32(24); T("ftypheic"); U32(0); T("mif1heic");
            // meta > iprp > ipco > ispe (thumbnail), ispe (picture), irot
            int ipco = 8 + 20 + 20 + 9, iprp = 8 + ipco, meta = 12 + iprp;
            U32(meta); T("meta"); U32(0);
            U32(iprp); T("iprp");
            U32(ipco); T("ipco");
            U32(20); T("ispe"); U32(0); U32(320); U32(240);
            U32(20); T("ispe"); U32(0); U32(w); U32(h);
            U32(9); T("irot"); ms.WriteByte((byte)rot);
            while (ms.Length < padTo) ms.WriteByte(1);
            return ms.ToArray();
        }

        [TestMethod]
        public void P5_PhotosPreset_KeepsHeicAndTiff_AndNamesUnknownSizes()
        {
            string root = Dir("in");
            File.WriteAllBytes(P(@"in\le.tif"), Tiff(4000, 3000, true, 400 * 1024));
            File.WriteAllBytes(P(@"in\be.tiff"), Tiff(4000, 3000, false, 300 * 1024));
            File.WriteAllBytes(P(@"in\land.heic"), Heic(4032, 3024, 0, 200 * 1024));
            File.WriteAllBytes(P(@"in\port.heic"), Heic(4032, 3024, 3, 210 * 1024));
            File.WriteAllBytes(P(@"in\broken.heic"), new byte[220 * 1024]);
            // JPEG with 320 KB of profile data before the size, and a fill byte in front of the marker
            var j = new List<byte> { 0xFF, 0xD8 };
            for (int i = 0; i < 5; i++) { j.AddRange(new byte[] { 0xFF, 0xE2, 0xFF, 0xFF }); j.AddRange(new byte[65533]); }
            j.AddRange(new byte[] { 0xFF, 0xFF, 0xC0, 0, 11, 8, 0x0B, 0xB8, 0x0F, 0xA0, 1, 1, 0x11, 0 });
            j.AddRange(new byte[50]);
            File.WriteAllBytes(P(@"in\late.jpg"), j.ToArray());
            using (var e = Engine())
            {
                var r = Run(e, new { preset = "photos_clean", roots = new[] { root } });
                CollectionAssert.AreEquivalent(new[] { "le.tif", "be.tiff", "land.heic", "late.jpg" }, Names(r));
                var dropped = r.GetProperty("sample_dropped").EnumerateArray().ToDictionary(d => d.GetProperty("name").GetString(), d => d.GetProperty("drop_reason").GetString());
                Assert.AreEqual("image_size_unknown", dropped["broken.heic"]);
                Assert.AreEqual("image_orientation", dropped["port.heic"]);
            }
        }

        [TestMethod]
        public void P6_DamagedPresetFile_IsNotOverwritten()
        {
            string f = Text(@"_store\p.json", "[{\"name\":\"mine\"},{\"name\":\"other\"");
            var store = new PipelinePresetStore(f);
            Assert.AreEqual(2, store.All().Count, "only the built-in filters");
            store.SaveUser(new PipelineSpec { Name = "new" });
            Assert.IsNotNull(store.Get("new"));
            string kept = Directory.GetFiles(Path.GetDirectoryName(f)).Single(x => x != f);
            StringAssert.Contains(File.ReadAllText(kept), "mine");

            using (new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Throws<IOException>(() => store.SaveUser(new PipelineSpec { Name = "third" }));
            Assert.IsNotNull(store.Get("new"), "a file in use is never replaced");
        }

        [TestMethod]
        public async Task P7_AWrongDate_IsAnError_NotNoFilter()
        {
            string root = Dir("in");
            Text(@"in\a.txt", "x");
            using (var e = Engine())
            {
                Assert.ThrowsExactly<ArgumentException>(() => Run(e, new { roots = new[] { root }, spec = new { source = new { from_date = "先月" } } }));
                Assert.AreEqual(1, Names(Run(e, new { roots = new[] { root }, spec = new { source = new { from_date = "2020-01" } } })).Count);
            }
            var cfg = new LocalMcpConfig();
            using (var index = Index(cfg, new LocalPathGuard(cfg)))
            {
                await index.ScanRootsAsync(new[] { root }, CancellationToken.None);
                Assert.ThrowsExactly<ArgumentException>(() => index.SearchLocal(new LocalSearchQuery { Roots = new List<string> { root }, FromDate = "2026-13-45" }));
            }
        }

        [TestMethod]
        public void P8_ReportDestination_MayUseEnvironmentVariables()
        {
            string root = Dir("in");
            Text(@"in\a.txt", "x"); Text(@"in\b.txt", "yy");
            string dest = "%USERPROFILE%" + Dir("out").Substring(Environment.GetEnvironmentVariable("USERPROFILE").Length);
            var cfg = new LocalMcpConfig();
            using (var e = Engine(cfg))
            {
                string id = Run(e, new { roots = new[] { root } }).GetProperty("run_id").GetString();
                var planner = new LocalOperationPlanner(cfg, new LocalPathGuard(cfg), null);
                foreach (string mode in new[] { "report_only", "split_batches", "organize_files" })
                {
                    var plan = e.PlanOutput(Json(new { run_id = id, output_mode = mode, split_batches = 2, destination_dir = dest }), planner);
                    Assert.IsTrue(plan.Items.Count > 0 && plan.Items.All(i => i.Status == "ok" && i.Destination.StartsWith(_root, StringComparison.OrdinalIgnoreCase)),
                        mode + ": " + string.Join(" | ", plan.Items.Select(i => i.Status + " " + i.Destination + " " + i.Reason)));
                }
            }
        }

        // ---- F3: knowledge base import

        private static string Md(string path) => (string)RagExtract.ExtractFile(path)["markdown"];

        private string Xlsx(string rel)
        {
            string path = P(rel);
            using (var doc = SpreadsheetDocument.Create(path, SpreadsheetDocumentType.Workbook))
            {
                var wb = doc.AddWorkbookPart();
                wb.Workbook = new S.Workbook();
                var st = wb.AddNewPart<WorkbookStylesPart>();
                st.Stylesheet = new S.Stylesheet(
                    new S.Fonts(new S.Font()), new S.Fills(new S.Fill()), new S.Borders(new S.Border()), new S.CellStyleFormats(new S.CellFormat()),
                    new S.CellFormats(new S.CellFormat(), new S.CellFormat { NumberFormatId = 14, ApplyNumberFormat = true }, new S.CellFormat { NumberFormatId = 3, ApplyNumberFormat = true }));
                var ss = wb.AddNewPart<SharedStringTablePart>();
                ss.SharedStringTable = new S.SharedStringTable(new S.SharedStringItem(new S.Text("青葉"),
                    new S.PhoneticRun(new S.Text("アオバ")) { BaseTextStartIndex = 0, EndingBaseIndex = 2 }));
                var ws = wb.AddNewPart<WorksheetPart>();
                S.Cell N(string r, string v, uint style = 0) => new S.Cell { CellReference = r, CellValue = new S.CellValue(v), StyleIndex = style };
                S.Cell T(string r, string v) => new S.Cell { CellReference = r, DataType = S.CellValues.InlineString, InlineString = new S.InlineString(new S.Text(v)) };
                ws.Worksheet = new S.Worksheet(new S.SheetData(
                    new S.Row(T("A1", "項目"), T("B1", "数量"), T("C1", "金額"), T("D1", "日付"), T("E1", "済")) { RowIndex = 1 },
                    new S.Row(new S.Cell { CellReference = "A2", DataType = S.CellValues.SharedString, CellValue = new S.CellValue("0") }, N("C2", "12345.67"), N("D2", "46377", 1),
                        new S.Cell { CellReference = "E2", DataType = S.CellValues.Boolean, CellValue = new S.CellValue("1") }) { RowIndex = 2 },
                    new S.Row(T("A3", "年度"), N("B3", "2026"), N("C3", "1500000", 2)) { RowIndex = 3 }));
                wb.Workbook.AppendChild(new S.Sheets()).Append(new S.Sheet { Id = wb.GetIdOfPart(ws), SheetId = 1, Name = "内訳" });
            }
            return path;
        }

        [TestMethod]
        public void X1_Excel_KeepsColumns_Amounts_Dates()
        {
            string md = Md(Xlsx("a.xlsx"));
            StringAssert.Contains(md, "| 青葉 | | 12345.67 | 2026-12-21 | TRUE |", md);
            StringAssert.Contains(md, "| 年度 | 2026 | 1,500,000 | | |", md);
        }

        [TestMethod]
        public void X2_Word_ReadsWhatTheReaderSees()
        {
            string f = P("a.docx");
            Docx(f,
                "<w:p><w:pPr><w:pStyle w:val=\"1\"/></w:pPr><w:r><w:t>工事概要</w:t></w:r></w:p>"
                + "<w:p><w:r><w:t>単価</w:t></w:r><w:r><w:tab/></w:r><w:r><w:t>100円</w:t></w:r><w:del><w:r><w:delText>旧200円</w:delText></w:r></w:del>"
                + "<w:r><w:fldChar w:fldCharType=\"begin\"/></w:r><w:r><w:instrText>PAGEREF _Toc1</w:instrText></w:r><w:r><w:fldChar w:fldCharType=\"separate\"/></w:r><w:r><w:t>7</w:t></w:r><w:r><w:fldChar w:fldCharType=\"end\"/></w:r></w:p>"
                + "<w:sdt><w:sdtContent>" + Para("担当 田中") + "</w:sdtContent></w:sdt>",
                styles: "<w:style w:type=\"paragraph\" w:styleId=\"1\"><w:name w:val=\"heading 1\"/></w:style>");
            string md = Md(f);
            StringAssert.Contains(md, "# 工事概要");
            StringAssert.Contains(md, "単価 100円");
            StringAssert.Contains(md, "担当 田中");
            Assert.IsFalse(md.Contains("PAGEREF") || md.Contains("旧200円"), md);
        }

        [TestMethod]
        public void X3_FilesOpenInOffice_CanBeRead()
        {
            string x = Xlsx("a.xlsx"), d = P("a.docx"), t = Text("a.txt", "本文");
            Docx(d, Para("本文"));
            foreach (string f in new[] { x, d, t })
                using (new FileStream(f, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
                {
                    Assert.IsTrue(Md(f).Length > 0, f);
                    Assert.IsNotNull(RagStore.Sha256File(f));
                }
        }

        [TestMethod]
        public void X3b_Utf16Text_IsReadable()
        {
            StringAssert.Contains(Md(Text("a.txt", "青葉の図面", Encoding.Unicode)), "青葉の図面");
            StringAssert.Contains(Md(Text("b.csv", "青葉,図面", Encoding.BigEndianUnicode)), "青葉,図面");
        }

        // ---- F3: 墨消し

        private static string Mask(string text, params string[] red) =>
            RagStore.MaskText("s1", text, new Dictionary<string, List<string>> { ["s1"] = red.ToList() });

        [TestMethod]
        public void R8_Mask_FindsTheTextAsItLooksOnScreen()
        {
            foreach (string s in new[]
            {
                "担当は**田中**太郎です。", "担当は[田中太郎](https://example.com/a)です。", "担当は[田中](https://example.com/a)太郎です。", "担当は田中\n太郎です。", "担当は田中 太郎です。",
                "| 担当 | 田中 | 太郎 |", "- 田中\n- 太郎", "# 田中太郎", "担当は`田中太郎`", "田中\n\n<!-- p.3 -->\n太郎",
            })
            {
                string m = Mask(s, "田中太郎");
                Assert.IsFalse(m.Contains("田中") || m.Contains("太郎"), s + " -> " + m);
            }
            Assert.AreEqual("担当は■■■■です。", Mask("担当は田中太郎です。", "田中太郎"));
            Assert.AreEqual("A 田中花子 B", Mask("A 田中花子 B", "田中太郎"));
            Assert.AreEqual("変わらない **本文** [x](y)", Mask("変わらない **本文** [x](y)", "田中太郎"));
            // Selected across a table row in the rendered view.
            string cell = Mask("| 氏名 | 田中太郎 |\n|---|---|\n| 電話 | 012-123-4567 |", "田中太郎\n電話\n012-123-4567");
            Assert.IsFalse(cell.Contains("田中") || cell.Contains("4567"), cell);
        }

        [TestMethod]
        public void X4_PastedDocument_IsNotReportedAsMissingFile()
        {
            string shared = Path.Combine(Dir("rag4"), "shared"), personal = Path.Combine(Dir("rag4"), "personal");
            Directory.CreateDirectory(shared);
            Directory.CreateDirectory(personal);
            var store = new RagStore(shared, personal);
            JsonElement J(object o) => JsonDocument.Parse(JsonSerializer.Serialize(o)).RootElement;
            string sid = J(store.RunOp(J(new { op = "add_section", title = "A", scope = "shared" }), null)).GetProperty("section").GetString();
            string gone = Path.Combine(shared, "gone.pdf");
            File.WriteAllText(Path.Combine(store.SectionDir(sid), "docs.json"), JsonSerializer.Serialize(new
            {
                docs = new[] { new { id = "d1", title = "t", source = "Pasted text" }, new { id = "d2", title = "t", source = "貼り付けテキスト" }, new { id = "d3", title = "t", source = gone } }
            }));
            var docs = J(RagExtract.CheckUpdates(store, sid)).GetProperty("docs").EnumerateArray().Select(d => d.GetProperty("status").GetString()).ToList();
            CollectionAssert.AreEqual(new[] { "manual", "manual", "missing" }, docs);
        }

        [TestMethod]
        public void X5_SiteLinks_SaysWhyTheFirstPageCannotBeOpened()
        {
            var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            probe.Start();
            int port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            string root = $"http://localhost:{port}/";
            using (var web = new System.Net.HttpListener())
            {
                web.Prefixes.Add(root);
                web.Start();
                var serve = System.Threading.Tasks.Task.Run(() =>
                {
                    while (web.IsListening)
                    {
                        System.Net.HttpListenerContext c;
                        try { c = web.GetContext(); } catch { return; }
                        bool ok = c.Request.Url.AbsolutePath == "/ok/";
                        c.Response.StatusCode = ok ? 200 : 404;
                        c.Response.ContentType = "text/html; charset=utf-8";
                        var b = Encoding.UTF8.GetBytes(ok ? "<html><body><a href='a.html'>A</a><a href='missing.html'>B</a></body></html>" : "none");
                        c.Response.OutputStream.Write(b, 0, b.Length);
                        c.Response.Close();
                    }
                });
                var ex = Assert.Throws<Exception>(() => RagExtract.SiteLinks(root + "nothing/"));
                StringAssert.Contains(ex.Message, "404");
                string found = JsonSerializer.Serialize(RagExtract.SiteLinks(root + "ok/", depth: 2));
                StringAssert.Contains(found, "a.html");   // a broken page further down does not stop the search
                web.Stop();
            }
            Assert.Throws<Exception>(() => RagExtract.SiteLinks(root + "ok/"));
        }

        // 2026-12-23: a list of kanji under /collections/ links to /kanji/…; only the 3 links in /collections/ came back.
        [TestMethod]
        public void SiteLinks_ListsTheRestOfTheSite_WithFolderAndHeading()
        {
            var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            probe.Start();
            int port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            string root = $"http://localhost:{port}/";
            const string page = "<html><body><header><a href='/top'>Top</a></header><nav><h3>Menu</h3><a href='/study/x'>Study</a><a href='/lists/menu'>In menu</a></nav>"
                + "<h2>N5 (2 kanji)</h2><a href='/kanji/%E4%BA%BA'>人</a><a href='/kanji/%E4%B8%80#top'>一</a><a href='/kanji/%E4%BA%BA'>again</a>"
                + "<h2>N4</h2><a href='/kanji/x?a=1&amp;b=2'>x</a><a href='other'>Other list</a><a href='/login'>Log in</a><a href='/pic.png'>p</a>"
                + "<a href='/secret/a'>s</a><a href='https://example.com/a'>e</a><a href='mailto:a@example.com'>m</a></body></html>";
            using (var web = new System.Net.HttpListener())
            {
                web.Prefixes.Add(root);
                web.Start();
                var paths = new System.Collections.Concurrent.ConcurrentQueue<string>();
                var serve = System.Threading.Tasks.Task.Run(() =>
                {
                    while (web.IsListening)
                    {
                        System.Net.HttpListenerContext c;
                        try { c = web.GetContext(); } catch { return; }
                        paths.Enqueue(c.Request.Url.AbsolutePath);
                        bool robots = c.Request.Url.AbsolutePath == "/robots.txt";
                        c.Response.ContentType = robots ? "text/plain" : "text/html; charset=utf-8";
                        var b = Encoding.UTF8.GetBytes(robots ? "User-agent: *\nDisallow: /secret/" : page);
                        c.Response.OutputStream.Write(b, 0, b.Length);
                        c.Response.Close();
                    }
                });
                using (var d = JsonDocument.Parse(JsonSerializer.Serialize(RagExtract.SiteLinks(root + "lists/kanji", depth: 2))))
                {
                    var rows = d.RootElement.GetProperty("links").EnumerateArray().Select(x => string.Join("|",
                        x.GetProperty("url").GetString().Substring(root.Length - 1), x.GetProperty("title").GetString(), x.GetProperty("heading").GetString(),
                        x.GetProperty("group").GetString().Substring(root.Length - 8), x.GetProperty("in_folder").GetBoolean())).ToList();
                    CollectionAssert.AreEqual(new[] {
                        "/lists/menu|In menu||/lists/|True", "/lists/other|Other list|N4|/lists/|True",
                        "/kanji/%E4%BA%BA|人|N5 (2 kanji)|/kanji/|False", "/kanji/%E4%B8%80|一|N5 (2 kanji)|/kanji/|False", "/kanji/x?a=1&b=2|x|N4|/kanji/|False" },
                        rows, string.Join("\n", rows));
                    var left = d.RootElement.GetProperty("left_out");
                    Assert.AreEqual("1 2 1", $"{left.GetProperty("other_sites").GetInt32()} {left.GetProperty("not_pages").GetInt32()} {left.GetProperty("robots").GetInt32()}");
                    Assert.IsFalse(d.RootElement.GetProperty("limited").GetBoolean());
                }
                Assert.IsFalse(paths.Any(p => p.StartsWith("/kanji/")), "pages outside the folder are listed, not opened");
                using (var d = JsonDocument.Parse(JsonSerializer.Serialize(RagExtract.SiteLinks(root + "lists/kanji", 1, 1))))
                {
                    Assert.IsTrue(d.RootElement.GetProperty("limited").GetBoolean());
                    Assert.AreEqual(4, d.RootElement.GetProperty("links").GetArrayLength(), "the limit of the folder does not hide the rest");
                }
                web.Stop();
            }
        }

        [TestMethod]
        public void Repeats_DropWholeBlocks_NeverLabelsTablesOrNearlyEmptyPages()
        {
            string Page(string n, string more = "") => "<html><head><title>T</title></head><body><div id='top'><div>Quick</div><div>Kanji</div><div>Names</div><div>Grammar</div><div>Site</div>"
                + $"<div>Words of the site, all of them</div></div><h2>Notes</h2><div class='v'><div>Strokes:</div><div>{n}</div><div>Grade:</div><div>{n}</div></div>"
                + $"<table><tr><th>A long column title that is on every page</th></tr><tr><td>value {n}</td></tr></table>"
                + $"<p>The sign {n} is written like this. <span>See the rules of the site for more about it.</span></p>{more}"
                + "<div>Help: this explanation is the same everywhere on this site.</div></body></html>";
            var pages = new[] { Page("one"), Page("two"), Page("three") };
            var common = RagRepeats.Common(pages);
            string md = RagRepeats.Markdown(Page("four", "<div>Only here: a remark of some length.</div>"), common);
            foreach (string kept in new[] { "## Notes", "Strokes:", "Grade:", "four", "A long column title", "See the rules of the site", "Only here" }) StringAssert.Contains(md, kept);
            foreach (string gone in new[] { "Quick", "Grammar", "Words of the site", "Help: this" }) Assert.IsFalse(md.Contains(gone), gone + "\n" + md);

            Assert.AreEqual(0, RagRepeats.Common(new[] { Page("one"), Page("two"), Page("two") }).Count, "the same page twice is one page");
            Assert.AreEqual(0, RagRepeats.Common(pages.Take(2)).Count);
            Assert.IsNull(RagRepeats.Markdown("<html><body><div>Help: this explanation is the same everywhere on this site.</div><p>x</p></body></html>", common), "nearly empty: kept whole");

            var known = Enumerable.Range(0, 100).Select(i => $"https://a.example/k/{i}").Concat(new[] { "https://a.example/other/1", "https://b.example/k/1", "C:\\x.pdf", "貼り付け", "" }).ToList();
            var picked = RagRepeats.PickSamples("https://a.example/k/5", known);
            Assert.AreEqual(5, picked.Distinct().Count());
            Assert.IsTrue(picked.All(p => p.StartsWith("https://a.example/k/")), string.Join(" ", picked));
            Assert.AreEqual(5, RagRepeats.PickSamples("https://a.example/other/1", known).Count, "one page in its folder: the rest of the site");
            Assert.AreEqual(0, RagRepeats.PickSamples("https://b.example/k/1", known).Count);
        }

        // An update reads one page: it is compared with the pages its section has, and "changed?" still looks at the whole page.
        [TestMethod]
        public void Repeats_OnePageReadAgain_IsComparedWithItsSection()
        {
            var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            probe.Start();
            int port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            string root = $"http://localhost:{port}/", dir = Dir("rag7");
            string shared = Path.Combine(dir, "shared"), personal = Path.Combine(dir, "personal");
            Directory.CreateDirectory(shared);
            Directory.CreateDirectory(personal);
            var store = new RagStore(shared, personal);
            JsonElement J(object o) => JsonDocument.Parse(JsonSerializer.Serialize(o)).RootElement;
            string sid = J(store.RunOp(J(new { op = "add_section", title = "A", scope = "shared" }), null)).GetProperty("section").GetString();
            using (var web = new System.Net.HttpListener())
            {
                web.Prefixes.Add(root);
                web.Start();
                var serve = System.Threading.Tasks.Task.Run(() =>
                {
                    while (web.IsListening)
                    {
                        System.Net.HttpListenerContext c;
                        try { c = web.GetContext(); } catch { return; }
                        string path = c.Request.Url.AbsolutePath;
                        c.Response.StatusCode = path == "/w/gone" ? 404 : 200;
                        c.Response.ContentType = "text/html; charset=utf-8";
                        var b = Encoding.UTF8.GetBytes($"<html><body><div>This menu text is on every page of the whole site.</div><p>Page {path} has a text of its own that is long enough.</p></body></html>");
                        c.Response.OutputStream.Write(b, 0, b.Length);
                        c.Response.Close();
                    }
                });
                string whole = RagExtract.ExtractUrl(root + "w/1", store)["raw_sha256"] as string;
                File.WriteAllText(Path.Combine(store.SectionDir(sid), "docs.json"), JsonSerializer.Serialize(new
                {
                    docs = new[] { "1", "2", "3", "gone" }.Select(n => new { id = "d" + n, title = n, source = root + "w/" + n, source_type = "url", raw_sha256 = whole })
                }));
                string file = Path.Combine(dir, "rep.json");
                Assert.AreEqual(3, J(RagRepeats.Learn(root + "w/1", RagRepeats.Sources(store, sid), file)).GetProperty("samples").GetInt32());
                var got = RagExtract.ExtractUrl(root + "w/1", store, RagRepeats.Load(file));
                StringAssert.StartsWith((string)got["markdown"], "Page /w/1 has");
                Assert.IsTrue((int)got["left_out_chars"] > 30);
                Assert.AreEqual(whole, got["raw_sha256"]);
                Assert.AreEqual("same", J(RagExtract.CheckUpdates(store, sid, "d1")).GetProperty("docs")[0].GetProperty("status").GetString());
                web.Stop();
            }
            Assert.AreEqual(0, RagRepeats.Sources(store, "nothing").Count);
            Assert.IsNull(RagRepeats.Load(Path.Combine(dir, "missing.json")));
        }

        private static string RepoFile(string rel)
        {
            for (var d = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, rel))) return Path.Combine(d.FullName, rel);
            throw new FileNotFoundException(rel);
        }

        /// <summary>The same cases run in C++ (RagMaskTest): preview and search hide the same characters.</summary>
        [TestMethod]
        public void R8_Mask_SharedCases()
        {
            int n = 0;
            foreach (var c in JsonDocument.Parse(File.ReadAllText(RepoFile(@"tests\fixtures\ragmask\cases.json"))).RootElement.EnumerateArray())
            {
                n++;
                var red = new Dictionary<string, List<string>> { ["s1"] = c.GetProperty("redactions").EnumerateArray().Select(x => x.GetString()).ToList() };
                Assert.AreEqual(c.GetProperty("want").GetString(), RagStore.MaskText("s1", c.GetProperty("text").GetString(), red, c.GetProperty("piece").GetBoolean()));
            }
            Assert.IsTrue(n > 10);
        }

        [TestMethod]
        public void R8_Mask_HidesPartsAtTheEdgeOfAPiece()
        {
            string secret = "東京都中野原市青葉町1234番地の田中太郎";
            string m = Mask("住所は東京都中野原市青葉町12", secret);
            Assert.IsFalse(m.Contains("青葉町"), m);
            m = Mask("34番地の田中太郎に連絡", secret);
            Assert.IsFalse(m.Contains("田中"), m);
            Assert.IsTrue(m.EndsWith("に連絡"), m);
            Assert.IsFalse(Mask("中野原市青葉町", secret).Contains("青葉"), "a piece inside the hidden text");
        }
    }
}
