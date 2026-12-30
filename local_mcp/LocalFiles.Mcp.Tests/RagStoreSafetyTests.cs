using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RagServer;

namespace LocalFiles.Mcp.Tests
{
    /// <summary>Knowledge base safety: a damaged or locked index file never loses sections or unmasks text.</summary>
    [TestClass]
    public class RagStoreSafetyTests
    {
        private string _root, _shared, _personal;
        private RagStore _store;

        [TestInitialize]
        public void Init()
        {
            _root = Path.Combine(Path.GetTempPath(), "rag_safe_" + Guid.NewGuid().ToString("N"));
            _shared = Path.Combine(_root, "shared");
            _personal = Path.Combine(_root, "personal");
            Directory.CreateDirectory(_shared);
            Directory.CreateDirectory(_personal);
            _store = new RagStore(_shared, _personal);
            RagFiles.ReadRetryMs = 200;
        }

        [TestCleanup]
        public void Cleanup()
        {
            RagFiles.ReadRetryMs = 2000;
            try { Directory.Delete(_root, true); } catch { }
        }

        private static JsonElement Json(object o) =>
            JsonDocument.Parse(JsonSerializer.Serialize(o, RagStore.CompactJson)).RootElement;

        private string AddSection(string title, string scope = "shared", RagStore store = null) =>
            Json((store ?? _store).RunOp(Json(new { op = "add_section", title, scope }), null)).GetProperty("section").GetString();

        private string Registry => Path.Combine(_shared, "registry.json");
        private int Folders => Directory.GetDirectories(_shared, "s*").Length;
        private List<string> Titles => _store.LoadRegistry("shared").Select(s => s.Title).ToList();

        [TestMethod]
        public void Start_KeepsEverySection_WhenRegistryIsLockedDamagedOrMissing()
        {
            AddSection("A");
            AddSection("B");
            using (new FileStream(Registry, FileMode.Open, FileAccess.Read, FileShare.None))
                new RagStore(_shared, _personal).CleanTrash();
            Assert.AreEqual(2, Folders, "locked");

            string good = File.ReadAllText(Registry);
            foreach (string bad in new[] { good.Substring(0, good.Length - 15), "", "null", "{}", "[]", "{\"sections\":[]}" })
            {
                File.WriteAllText(Registry, bad);
                new RagStore(_shared, _personal).CleanTrash();
                Assert.AreEqual(2, Folders, "registry: " + bad);
            }
            File.Delete(Registry);
            new RagStore(_shared, _personal).CleanTrash();
            Assert.AreEqual(2, Folders, "missing");
        }

        [TestMethod]
        public void DeletingASection_NeverDeletesTheRoot()
        {
            string a = AddSection("A"), b = AddSection("B");
            string good = File.ReadAllText(Registry), dirA = Path.GetFileName(_store.SectionDir(a));
            foreach (string bad in new[] { "..", ".", "_trash", "rag_db/.." })
            {
                File.WriteAllText(Registry, good.Replace("\"rag_db/" + dirA + "\"", "\"" + bad + "\""));
                Assert.AreNotEqual(good, File.ReadAllText(Registry));
                Assert.ThrowsExactly<RagDataException>(() => _store.RunOp(Json(new { op = "delete_section", section = a }), null), bad);
                Assert.AreEqual(2, Folders, bad);
            }
            File.WriteAllText(Registry, good.Replace("\"rag_db/" + dirA + "\"", "\"\""));   // blank: the id is the folder
            _store.RunOp(Json(new { op = "delete_section", section = a }), null);
            Assert.AreEqual(1, Folders);
            Assert.IsNotNull(_store.FindSection(b));
            foreach (string bad in new[] { _shared, _root, Path.Combine(_shared, "_trash"), Path.Combine(_shared, "x", "y") })
                Assert.ThrowsExactly<InvalidOperationException>(() => _store.RemoveSectionFolder(_shared, bad), bad);
        }

        [TestMethod]
        public void HiddenText_AcrossHeadingAndText_IsMaskedInBoth()
        {
            var red = new Dictionary<string, List<string>> { ["s1"] = new List<string> { "田中太郎の住所\n中野原市青葉町1234番地" } };
            var m = RagSearch.MaskHit("s1", red, "名簿", "第1章 > 田中太郎の住所", "中野原市青葉町1234番地です。");
            Assert.AreEqual("第1章 > ■■■■■■■", m.Heading);
            Assert.AreEqual("名簿", m.Title);
            Assert.IsTrue(m.Text.EndsWith("です。") && !m.Text.Contains("青葉"), m.Text);
            m = RagSearch.MaskHit("s1", red, "田中太郎の住所", "田中太郎の住所", "別の段落");   // the rest is in another chunk
            Assert.AreEqual("■■■■■■■ ■■■■■■■ 別の段落", m.Title + " " + m.Heading + " " + m.Text);
            m = RagSearch.MaskHit("s1", red, "一覧", "", "関係ない文");
            Assert.AreEqual("一覧||関係ない文", m.Title + "|" + m.Heading + "|" + m.Text);
        }

        [TestMethod]
        public void Changes_AreRefused_WhenRegistryIsDamagedOrMissing()
        {
            string id = AddSection("A");
            AddSection("B");
            string good = File.ReadAllText(Registry);
            string bad = good.Substring(0, good.Length - 15);
            File.WriteAllText(Registry, bad);
            Assert.ThrowsExactly<RagDataException>(() => AddSection("C"));
            Assert.ThrowsExactly<RagDataException>(() => _store.RunOp(Json(new { op = "rename_section", section = id, title = "X" }), null));
            Assert.ThrowsExactly<RagDataException>(() => _store.RunOp(Json(new { op = "delete_section", section = id }), null));
            Assert.AreEqual(bad, File.ReadAllText(Registry), "the damaged file must stay as it is");

            File.Delete(Registry);
            Assert.ThrowsExactly<RagDataException>(() => AddSection("C"));
            Assert.IsFalse(File.Exists(Registry));

            AddSection("Mine", "personal"); // not affected by the shared folder
            File.WriteAllText(Registry, good);
            AddSection("C");
            CollectionAssert.AreEqual(new[] { "A", "B", "C" }, Titles);
            Assert.IsTrue(File.Exists(Registry + ".bak"));
        }

        [TestMethod]
        public void Search_IsRefused_WhenRedactionsAreDamagedOrLocked()
        {
            string id = AddSection("A");
            string mine = AddSection("Mine", "personal");
            _store.RunOp(Json(new { op = "redact", section = id, text = "Secret-1" }), null);
            string path = Path.Combine(_shared, "redactions.json");
            var shared = Json(new object[] { new { corpus = id, all = true } });
            var personal = Json(new object[] { new { corpus = mine, all = true } });
            RagSearch.RagContext(_store, null, new[] { "x" }, shared); // healthy: no exception

            string good = File.ReadAllText(path);
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.ThrowsExactly<RagDataException>(() => RagSearch.RagContext(_store, null, new[] { "x" }, shared));
            foreach (string bad in new[] { good.Substring(0, good.Length - 4), "", "null" })
            {
                File.WriteAllText(path, bad);
                Assert.ThrowsExactly<RagDataException>(() => RagSearch.RagContext(_store, null, new[] { "x" }, shared), bad);
                Assert.ThrowsExactly<RagDataException>(() => _store.RunOp(Json(new { op = "redact", section = id, text = "Secret-2" }), null));
                Assert.AreEqual(bad, File.ReadAllText(path));
            }
            RagSearch.RagContext(_store, null, new[] { "x" }, personal); // personal sections stay usable
        }

        [TestMethod]
        public void DeleteDoc_IsRefused_WhenDocsListIsDamagedOrMissing()
        {
            string id = AddSection("A");
            string dir = _store.SectionDir(id), chunks = Path.Combine(dir, "chunks.jsonl"), docs = Path.Combine(dir, "docs.json");
            File.WriteAllText(chunks, "{\"id\":\"d1#0\",\"text\":\"t\",\"embed_text\":\"t\",\"metadata\":{\"doc_id\":\"d1\"}}\n");
            string before = File.ReadAllText(chunks);
            File.WriteAllText(docs, "{\"docs\":[{");
            Assert.ThrowsExactly<RagDataException>(() => _store.RunOp(Json(new { op = "delete_doc", section = id, doc = "d1" }), null));
            File.Delete(docs);
            Assert.ThrowsExactly<RagDataException>(() => _store.RunOp(Json(new { op = "delete_doc", section = id, doc = "d1" }), null));
            Assert.AreEqual(before, File.ReadAllText(chunks));
        }

        [TestMethod]
        public void DeletedSection_WithAnOpenFile_IsRemovedAtNextStart()
        {
            string id = AddSection("A");
            AddSection("B");
            string dir = _store.SectionDir(id);
            using (new FileStream(Path.Combine(dir, "chunks.jsonl"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.IsFalse(Json(_store.RunOp(Json(new { op = "delete_section", section = id }), null)).GetProperty("removed").GetBoolean());
                new RagStore(_shared, _personal).CleanTrash(); // still open: tried again later
                Assert.IsTrue(Directory.Exists(dir));
            }
            new RagStore(_shared, _personal).CleanTrash();
            Assert.IsFalse(Directory.Exists(dir));
            CollectionAssert.AreEqual(new[] { "B" }, Titles);
            Assert.AreEqual(1, Folders);
        }

        [TestMethod]
        public void TwoWriters_KeepEachOthersSections()
        {
            Task.WaitAll(Enumerable.Range(0, 2).Select(n => Task.Run(() =>
            {
                var store = new RagStore(_shared, _personal);
                for (int i = 0; i < 15; i++) AddSection($"PC{n}-{i}", "shared", store);
            })).ToArray());
            Assert.AreEqual(30, Titles.Distinct().Count());
            Assert.AreEqual(30, Folders);
        }

        [TestMethod]
        public void ListInUse_IsNotDamaged()
        {
            string id = AddSection("A");
            List<SectionEntry> Read(out bool damaged) =>
                RagBackup.ReadOrRepair(Registry, () => _store.LoadRegistryForEdit("shared"), t => RagStore.ParseRegistry(t, "shared"), out damaged);
            using (new FileStream(Registry, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.ThrowsExactly<RagDataException>(() => Read(out _));
            Assert.AreEqual(id, Read(out bool no).Single().Id);
            Assert.IsFalse(no);
            File.WriteAllText(Registry, "{\"sections\":[");
            Read(out bool yes);
            Assert.IsTrue(yes);
        }

        [TestMethod]
        public void NewSection_HasNoMarkLeft_AndAHalfMadeOneBlocksNothing()
        {
            string a = AddSection("A");
            Assert.AreEqual(0, Directory.GetFiles(_store.SectionDir(a), "_deleted*").Length);
            string half = Path.Combine(_shared, "s_halfmade");
            Directory.CreateDirectory(Path.Combine(half, "docs"));
            File.WriteAllText(Path.Combine(half, "_deleted"), "");
            AddSection("B");
            CollectionAssert.AreEquivalent(new[] { "A", "B" }, Titles);
        }

        [TestMethod]
        public void LongTable_IsSplitByRows_WithItsHead()
        {
            string head = "| 名前 | 番号 |\n|---|---|";
            var rows = Enumerable.Range(0, 200).Select(i => $"| 部品{i:000}の名前 | {i:0000} |").ToList();
            var chunks = RagStore.ChunkMarkdown("# 表\n\n" + head + "\n" + string.Join("\n", rows), "d1", "表").Select(c => c.Text).ToList();
            Assert.IsTrue(chunks.Count > 2, chunks.Count + " chunks");
            foreach (string c in chunks)
            {
                Assert.IsTrue(c.Contains(head), c);
                Assert.IsTrue(c.Length <= RagStore.MaxChars + 100, c.Length.ToString());
            }
            foreach (string r in rows) Assert.IsTrue(chunks.Any(c => c.Split('\n').Contains(r)), r);
        }

        [TestMethod]
        public void HalfCharacters_AreNeitherMadeNorFatal()
        {
            string text = "x" + string.Concat(Enumerable.Repeat("𠮷", 1500));
            foreach (RagChunk c in RagStore.ChunkMarkdown(text, "d1", "t"))
                Assert.IsFalse(char.IsLowSurrogate(c.Text[0]) || char.IsHighSurrogate(c.Text[c.Text.Length - 1]));
            Assert.AreEqual("A\uFFFDB𠮷", RagFiles.Nfkc("Ａ\uD842B𠮷"));
        }

        [TestMethod]
        public void ARenamedDocument_IsFoundByItsNewName()
        {
            string sid = AddSection("A"), dir = _store.SectionDir(sid);
            File.WriteAllText(Path.Combine(dir, "docs.json"), JsonSerializer.Serialize(new { docs = new[] { new { id = "d1", title = "Old" }, new { id = "d2", title = "Other" } } }));
            var chunks = RagStore.ChunkMarkdown("intro\n\n# Head\n\nbody", "d1", "Old").Concat(RagStore.ChunkMarkdown("x", "d2", "Other")).ToList();
            _store.WriteChunksToDisk(dir, chunks);
            _store.RunOp(Json(new { op = "rename_doc", section = sid, doc = "d1", title = "New name" }), null);
            Assert.AreEqual("New name\nintro|New name > Head\nbody|Other\nx", string.Join("|", _store.LoadChunksFromDisk(dir).Select(c => c.EmbedText)));
            Assert.AreEqual("New name", _store.LoadDocs(dir)[0].Title);
        }

        [TestMethod]
        public void Vectors_OfAnotherModel_AreNotUsed_AndASharedFileCanBeReplacedMeanwhile()
        {
            string dir = Path.Combine(_shared, "v");
            var chunks = RagStore.ChunkMarkdown("one", "d", "t");
            RagStore.SaveVectorsBin(dir, chunks, new float[OnnxRagModels.EmbeddingDim]);
            Assert.IsTrue(RagStore.TryLoadVectorsBin(dir, chunks, out _));
            string file = Path.Combine(dir, "vectors.bin");
            byte[] b = File.ReadAllBytes(file);
            int at = System.Text.Encoding.ASCII.GetString(b).IndexOf("small", StringComparison.Ordinal);
            b[at] = (byte)'x';
            File.WriteAllBytes(file, b);
            Assert.IsFalse(RagStore.TryLoadVectorsBin(dir, chunks, out _));
        }

        [TestMethod]
        public void CodeBlocks_StayWhole()
        {
            string code = "```sh\n# not a heading\nls\n```";
            var c = RagStore.ChunkMarkdown("# Real\n\n" + code + "\n\n## Next\n\ntext", "d", "t");
            CollectionAssert.AreEqual(new[] { "Real", "Real > Next" }, c.Select(x => x.Metadata.Heading).ToList());
            Assert.AreEqual(code, c[0].Text);
            // Never closed: the rest of the document keeps its headings.
            CollectionAssert.AreEqual(new[] { "A", "B" }, RagStore.ChunkMarkdown("# A\n\n```\nx\n# B\n\ny", "d", "t").Select(x => x.Metadata.Heading).ToList());

            string four = "````\n```\nＡ   inner\n```\n````";
            Assert.AreEqual("A b\n" + four + "\nA b", RagExtract.CleanMarkdown("Ａ   b\n" + four + "\nＡ   b"));
            Assert.AreEqual("A `Ａ` b ```c  c``` d", RagExtract.CleanMarkdown("Ａ `Ａ` b ```c  c```  d").Replace("`A`", "`Ａ`"));
        }

        [TestMethod]
        public void NestedLists_AndParagraphs_KeepTheirLines()
        {
            string md = RagExtract.HtmlToMarkdown("<body><ul><li>Fruit<ul><li>Apple</li><li>Pear</li></ul></li><li><p>One</p><p>Two</p></li></ul><table><tr><td><p>a</p><p>b</p></td><td>c</td></tr></table></body>").Markdown;
            StringAssert.Contains(md, "- Fruit\n- Apple\n- Pear\n- One\nTwo");
            Assert.IsFalse(md.Contains("ab"), md);
        }

        [TestMethod]
        public void Robots_SeveralNamesAboveTheSameRules()
        {
            Assert.AreEqual("/a,/b", string.Join(",", RagExtract.RobotsDisallow("User-agent: *\nUser-agent: otherbot\nDisallow: /a\nDisallow: /b\n\nUser-agent: otherbot\nDisallow: /c\nUser-agent:\nDisallow: /d")));
            Assert.AreEqual("", string.Join(",", RagExtract.RobotsDisallow("User-agent: otherbot\nDisallow: /\nUser-agent: *\nDisallow:")));
        }

        [TestMethod]
        public void Cells_WithoutANumber_AreEmpty_NotFatal()
        {
            Assert.AreEqual("", RagExtract.FormatCell(double.NaN, "#,##0"));
            Assert.AreEqual("", RagExtract.FormatCell(double.PositiveInfinity, "0%"));
            Assert.AreEqual("1,234.5", RagExtract.FormatCell(1234.5, "#,##0.0"));
        }

        [TestMethod]
        public void SiteLinks_CountFromWhereThePageReallyIs()
        {
            int port;
            var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); probe.Start(); port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
            string root = $"http://localhost:{port}/";
            using (var web = new System.Net.HttpListener())
            {
                web.Prefixes.Add(root);
                web.Start();
                Task.Run(() =>
                {
                    while (web.IsListening)
                    {
                        System.Net.HttpListenerContext c;
                        try { c = web.GetContext(); } catch { return; }
                        string p = c.Request.Url.AbsolutePath;
                        if (p == "/kanji") c.Response.Redirect("/kanji/");
                        else if (p == "/kanji/")
                        {
                            c.Response.ContentType = "text/html";   // the characters are only named in the page
                            byte[] b = System.Text.Encoding.GetEncoding(932).GetBytes("<html><head><meta charset=shift_jis></head><body><a href='one'>漢字</a> <a href='/kanji/'>self</a></body></html>");
                            c.Response.OutputStream.Write(b, 0, b.Length);
                        }
                        else c.Response.StatusCode = 404;
                        c.Response.Close();
                    }
                });
                string found = JsonSerializer.Serialize(RagExtract.SiteLinks(root + "kanji"), RagStore.CompactJson);
                StringAssert.Contains(found, root + "kanji/one");
                StringAssert.Contains(found, "漢字");
                StringAssert.Contains(found, "\"in_folder\":true");
                Assert.IsFalse(found.Contains("self"), found);
            }
        }

        [TestMethod]
        public void SummarizeThat_IsNotSummarizeTheDocuments()
        {
            foreach (string q in new[] { "summarize the documents", "資料を要約して", "全体をまとめて" }) Assert.IsTrue(RagSearch.IsBroadOverviewQuery(q) && RagSearch.NamesDocumentsRx.IsMatch(q), q);
            foreach (string q in new[] { "summarize", "要約して" }) Assert.IsTrue(RagSearch.IsBroadOverviewQuery(q) && !RagSearch.NamesDocumentsRx.IsMatch(q), q);
        }

        [TestMethod]
        public void AFileThatUnpacksToTooMuch_IsRefused()
        {
            string book = Path.Combine(_root, "big.xlsx");
            using (var zip = System.IO.Compression.ZipFile.Open(book, System.IO.Compression.ZipArchiveMode.Create))
            using (var to = zip.CreateEntry("xl/sharedStrings.xml").Open()) to.Write(new byte[200000], 0, 200000);
            long max = RagExtract.MaxOfficeText;
            try
            {
                RagExtract.MaxOfficeText = 100000;
                var ex = Assert.Throws<ArgumentException>(() => RagExtract.ExtractFile(book));
                Assert.IsTrue(ex.Message.Contains("大きすぎて") || ex.Message.Contains("unpacks"), ex.Message);
            }
            finally { RagExtract.MaxOfficeText = max; }

            using (var from = new MemoryStream(new byte[1000])) Assert.Throws<InvalidDataException>(() => RagBackup.CopyHashed(from, new MemoryStream(), 999));
            using (var from = new MemoryStream(new byte[1000])) Assert.AreEqual(RagBackup.CopyHashed(new MemoryStream(new byte[1000]), Stream.Null), RagBackup.CopyHashed(from, new MemoryStream(), 1000));
        }

        [TestMethod]
        public void ABackupMadeUnderAnEarlierName_CanStillBeRead()
        {
            string sid = AddSection("A"), file = Path.Combine(_root, "b.zip");
            RagBackup.Create(_store, file);
            using (var zip = System.IO.Compression.ZipFile.Open(file, System.IO.Compression.ZipArchiveMode.Update))
            {
                var entry = zip.GetEntry(RagBackup.ManifestName);
                string text;
                using (var r = new StreamReader(entry.Open())) text = r.ReadToEnd();
                entry.Delete();
                using (var w = new StreamWriter(zip.CreateEntry("oldname_knowledge.json").Open())) w.Write(text);
            }
            StringAssert.Contains(JsonSerializer.Serialize(RagBackup.Info(_store, file)), sid);
        }
    }
}
