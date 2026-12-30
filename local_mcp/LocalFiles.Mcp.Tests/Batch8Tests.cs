using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RagServer;

namespace LocalFiles.Mcp.Tests
{
    /// <summary>Checklist D6 (backup and restore of the knowledge base) and D1 (Office files as attachments).</summary>
    [TestClass]
    public class Batch8Tests
    {
        private string _root, _shared, _personal, _zip;
        private RagStore _store;

        [TestInitialize]
        public void Init()
        {
            _root = Path.Combine(Path.GetTempPath(), "rag_b8_" + Guid.NewGuid().ToString("N"));
            _shared = Path.Combine(_root, "shared");
            _personal = Path.Combine(_root, "personal");
            _zip = Path.Combine(_root, "out", "kb.zip");
            Directory.CreateDirectory(_shared);
            Directory.CreateDirectory(_personal);
            Directory.CreateDirectory(Path.GetDirectoryName(_zip));
            _store = new RagStore(_shared, _personal);
            RagFiles.ReadRetryMs = 200;
        }

        [TestCleanup]
        public void Cleanup()
        {
            RagFiles.ReadRetryMs = 2000;
            try { Directory.Delete(_root, true); } catch { }
        }

        private static JsonElement Json(object o) => JsonDocument.Parse(JsonSerializer.Serialize(o, RagStore.CompactJson)).RootElement;
        private JsonElement Op(object o) => Json(_store.RunOp(Json(o), null));
        private string Section(string title, string scope) => Op(new { op = "add_section", title, scope }).GetProperty("section").GetString();

        // A document without the embedding models: the files as StoreDoc leaves them.
        private void Doc(string sid, string id, string text)
        {
            string dir = _store.SectionDir(sid);
            File.WriteAllText(Path.Combine(dir, "docs", id + ".md"), text);
            var docs = RagStore.LoadDocsForEdit(dir);
            docs.Add(new DocEntry { Id = id, Title = "T-" + id, Sha256 = RagStore.Sha256Utf8(text) });
            File.WriteAllText(Path.Combine(dir, "docs.json"), JsonSerializer.Serialize(new { docs }, RagStore.PrettyJson));
            var chunks = _store.LoadChunksFromDisk(dir);
            chunks.Add(new RagChunk { Id = id + "_0", Text = text, Metadata = new ChunkMeta { DocId = id } });
            _store.WriteChunksToDisk(dir, chunks);
            RagStore.SaveVectorsBin(dir, chunks, new float[chunks.Count * OnnxRagModels.EmbeddingDim]);
        }

        private List<string> DocIds(string sid) => RagStore.LoadDocsForEdit(_store.SectionDir(sid)).Select(d => d.Id).ToList();
        private JsonElement Backup() => Json(RagBackup.Create(_store, _zip));
        private JsonElement Restore(params string[] ids) => Json(RagBackup.Restore(_store, _zip, ids));
        private Dictionary<string, JsonElement> Info() =>
            Json(RagBackup.Info(_store, _zip)).GetProperty("sections").EnumerateArray().ToDictionary(s => s.GetProperty("id").GetString());

        [TestMethod]
        public void Backup_ComesBackOnAnEmptyPc()
        {
            string p = Section("個人の資料", "personal"), s = Section("共有の資料", "shared");
            Doc(p, "d1", "一つ目"); Doc(s, "d2", "二つ目"); Doc(s, "d3", "三つ目");
            Op(new { op = "redact", section = s, text = "二つ目" });
            var made = Backup();
            Assert.AreEqual("1/1/3/1", $"{made.GetProperty("personal")}/{made.GetProperty("shared")}/{made.GetProperty("docs")}/{made.GetProperty("hidden")}");

            _shared = Path.Combine(_root, "new", "shared");
            _personal = Path.Combine(_root, "new", "personal");
            _store = new RagStore(_shared, _personal);
            Assert.IsTrue(Info().Values.All(x => x.GetProperty("state").GetString() == "new"));
            var r = Restore(p, s);
            Assert.AreEqual(2, r.GetProperty("restored").GetInt32());
            Assert.AreEqual(0, r.GetProperty("safety").GetArrayLength(), "nothing was replaced");
            CollectionAssert.AreEqual(new[] { "d1" }, DocIds(p));
            CollectionAssert.AreEqual(new[] { "d2", "d3" }, DocIds(s));
            Assert.AreEqual("共有の資料", _store.FindSection(s).Title);
            CollectionAssert.AreEqual(new[] { "二つ目" }, _store.LoadRedactions("shared")[s]);
            var chunks = _store.LoadChunksFromDisk(_store.SectionDir(s));
            Assert.IsTrue(RagStore.TryLoadVectorsBin(_store.SectionDir(s), chunks, out _), "the search index came along");
            Assert.IsFalse(File.Exists(Path.Combine(_store.SectionDir(s), RagStore.DeletedMark)));
            Assert.IsTrue(Info().Values.All(x => x.GetProperty("state").GetString() == "same"));
            Doc(s, "d4", "あとから");
            CollectionAssert.AreEqual(new[] { "d2", "d3", "d4" }, DocIds(s), "documents can be added afterwards");
        }

        [TestMethod]
        public void Restore_ReplacesOnlyTheChosenSection_KeepsACopy_AndNeverShowsHiddenText()
        {
            string a = Section("A", "personal"), b = Section("B", "personal");
            Doc(a, "d1", "一つ目 秘密X 秘密Y"); Doc(b, "e1", "B");
            Op(new { op = "redact", section = a, text = "秘密X" });
            Backup();
            Op(new { op = "unredact", section = a, texts = new[] { "秘密X" } });
            Op(new { op = "redact", section = a, text = "秘密Y" });
            Op(new { op = "delete_doc", section = a, doc = "d1" });
            Doc(a, "d9", "今だけ");
            Doc(b, "e2", "B2");
            var info = Info()[a];
            Assert.AreEqual("replace/1", $"{info.GetProperty("state").GetString()}/{info.GetProperty("only_now")}");
            string oldDir = _store.SectionDir(a);

            var r = Restore(a);
            CollectionAssert.AreEqual(new[] { "d1" }, DocIds(a));
            CollectionAssert.AreEqual(new[] { "e1", "e2" }, DocIds(b), "not chosen: not touched");
            CollectionAssert.AreEquivalent(new[] { "秘密X", "秘密Y" }, _store.LoadRedactions("personal")[a], "hidden then or now");
            Assert.IsFalse(Directory.Exists(oldDir));

            string safety = r.GetProperty("safety")[0].GetString();
            Json(RagBackup.Restore(_store, safety, new[] { a }));
            CollectionAssert.AreEqual(new[] { "d9" }, DocIds(a), "the copy made before brings back what was there");
            new RagStore(_shared, _personal).CleanTrash();
            CollectionAssert.AreEqual(new[] { "d9" }, DocIds(a));
            Assert.AreEqual(2, Directory.GetDirectories(_personal, "p*").Length, "no folder is left behind");
        }

        [TestMethod]
        public void Restore_RepairsDamagedLists_ButStopsWhenTheyAreInUse()
        {
            string a = Section("A", "personal"), b = Section("B", "personal");
            Doc(a, "d1", "一つ目"); Doc(b, "e1", "二つ目");
            Op(new { op = "redact", section = a, text = "一つ目" });
            Backup();
            string reg = Path.Combine(_personal, "registry.json"), hide = Path.Combine(_personal, "redactions.json");
            using (new FileStream(reg, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.ThrowsExactly<RagDataException>(() => Restore(a));
            Assert.AreEqual(2, Directory.GetDirectories(_personal, "p*").Length);

            File.WriteAllText(reg, "{\"sections\":[{");
            File.Delete(reg + ".bak");
            File.WriteAllText(hide, "");
            Assert.AreEqual("damaged", Info()[a].GetProperty("state").GetString());
            var r = Restore(a);
            Assert.AreEqual(2, r.GetProperty("notes").GetArrayLength());
            Assert.AreEqual("A", _store.FindSection(a).Title);
            Assert.IsTrue(_store.FindSection(b).Title.EndsWith(b), "the other section is listed again, its name is lost");
            CollectionAssert.AreEqual(new[] { "e1" }, DocIds(b));
            CollectionAssert.AreEqual(new[] { "一つ目" }, _store.LoadRedactions("personal")[a]);
            using (var zip = ZipFile.OpenRead(r.GetProperty("safety")[0].GetString()))
                Assert.IsNotNull(zip.GetEntry("damaged/registry.json"), "the damaged file is kept");
        }

        [TestMethod]
        public void Repair_KeepsHiddenText_OfASectionThatWasRestoredBefore()
        {
            string a = Section("A", "personal"), b = Section("B", "personal");
            Doc(a, "d1", "一つ目"); Doc(b, "e1", "二つ目");
            Backup();
            Restore(b);   // its folder now has the time in its name
            Assert.AreNotEqual(b, Path.GetFileName(_store.SectionDir(b)));
            Op(new { op = "redact", section = b, text = "二つ目" });
            string reg = Path.Combine(_personal, "registry.json");
            File.WriteAllText(reg, "{\"sections\":[{");
            File.Delete(reg + ".bak");
            Restore(a);
            CollectionAssert.AreEqual(new[] { "e1" }, DocIds(b));
            CollectionAssert.AreEqual(new[] { "二つ目" }, _store.LoadRedactions("personal")[b]);
        }

        [TestMethod]
        public void DamagedOrForeignFiles_ChangeNothing()
        {
            string a = Section("A", "personal");
            Doc(a, "d1", new string('あ', 5000));
            Backup();
            Op(new { op = "delete_section", section = a });
            byte[] good = File.ReadAllBytes(_zip);
            string before = File.ReadAllText(Path.Combine(_personal, "registry.json"));

            void Refused(string what)
            {
                Assert.ThrowsExactly<RagDataException>(() => Restore(a), what);
                Assert.AreEqual(before, File.ReadAllText(Path.Combine(_personal, "registry.json")), what);
                Assert.AreEqual(0, Directory.GetDirectories(_personal, "p*").Length, what);
            }
            File.WriteAllBytes(_zip, good.Take(good.Length / 2).ToArray()); Refused("cut off");
            File.WriteAllText(_zip, "text"); Refused("not a zip");
            void Edit(string what, Action<ZipArchive> change)
            {
                File.WriteAllBytes(_zip, good);
                using (var zip = ZipFile.Open(_zip, ZipArchiveMode.Update)) change(zip);
                Refused(what);
            }
            string Read(ZipArchive z, string n) { using (var r = new StreamReader(z.GetEntry(n).Open(), Encoding.UTF8)) return r.ReadToEnd(); }
            void Write(ZipArchive z, string n, string t) { z.GetEntry(n)?.Delete(); using (var w = new StreamWriter(z.CreateEntry(n).Open(), new UTF8Encoding(false))) w.Write(t); }
            Edit("another zip", z => z.GetEntry(RagBackup.ManifestName).Delete());
            Edit("changed document", z => Write(z, $"personal/{a}/docs/d1.md", "別の内容"));
            Edit("missing document", z => z.GetEntry($"personal/{a}/docs/d1.md").Delete());
            Edit("path outside", z =>
            {
                Write(z, $"personal/{a}/../../evil.txt", "x");
                Write(z, RagBackup.ManifestName, Read(z, RagBackup.ManifestName).Replace("\"docs/d1.md\"", "\"../../evil.txt\""));
            });
            Edit("section id with a path", z => Write(z, RagBackup.ManifestName, Read(z, RagBackup.ManifestName).Replace($"\"id\": \"{a}\"", "\"id\": \"p\\\\..\\\\x\"")));
            Edit("newer format", z => Write(z, RagBackup.ManifestName, Read(z, RagBackup.ManifestName).Replace("\"format\": 1", "\"format\": 2")));
            Assert.IsFalse(File.Exists(Path.Combine(_root, "evil.txt")));

            File.WriteAllBytes(_zip, good);
            Restore(a);
            CollectionAssert.AreEqual(new[] { "d1" }, DocIds(a));
        }

        [TestMethod]
        public void Backup_IsRefusedForDamagedData_AndKeepsTheOldFile()
        {
            Assert.AreEqual(0, Backup().GetProperty("docs").GetInt32());
            Assert.IsFalse(File.Exists(_zip), "nothing to save: no file");
            string a = Section("A", "shared");
            Doc(a, "d1", "一");
            Backup();
            byte[] good = File.ReadAllBytes(_zip);
            File.WriteAllText(Path.Combine(_store.SectionDir(a), "docs.json"), "{");
            Assert.ThrowsExactly<RagDataException>(() => Backup());
            CollectionAssert.AreEqual(good, File.ReadAllBytes(_zip));
            Assert.AreEqual(1, Directory.GetFiles(Path.GetDirectoryName(_zip)).Length, "no half-written file");

            Directory.Delete(_shared, true);
            Assert.IsTrue(Backup().GetProperty("shared_missing").GetBoolean(), "a shared folder that is not there is said, not skipped silently");
            Assert.IsFalse(Directory.Exists(_shared));
        }

        [TestMethod]
        public void OfficeFilesThatCannotBeOpened_SayWhy()
        {
            string Error(string name, byte[] content)
            {
                string f = Path.Combine(_root, name);
                File.WriteAllBytes(f, content);
                return Assert.ThrowsExactly<ArgumentException>(() => RagExtract.ExtractFile(f), name).Message;
            }
            var ole = new byte[2048];
            new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.CopyTo(ole, 0);
            StringAssert.Contains(Error("a.docx", ole), "パスワード");
            StringAssert.Contains(Error("b.docx", Encoding.ASCII.GetBytes("hello")), "壊れている");
            StringAssert.Contains(Error("c.xlsx", Encoding.ASCII.GetBytes("hello")), "壊れている");
        }
    }
}
