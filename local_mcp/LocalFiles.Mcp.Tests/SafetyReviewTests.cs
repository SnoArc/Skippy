using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalFiles.Mcp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LocalFiles.Mcp.Tests
{
    /// <summary>What a plan promised still holds when it runs, and places below an allowed folder are checked one by one.</summary>
    [TestClass]
    public class SafetyReviewTests
    {
        private string _root, _hidden;
        private LocalMcpConfig _cfg;
        private LocalPathGuard _guard;

        [TestInitialize]
        public void Start()
        {
            _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "_lfm_safe_" + Guid.NewGuid().ToString("N").Substring(0, 10));
            _hidden = Dir("hidden");
            _cfg = new LocalMcpConfig { PrivatePaths = new List<string> { _hidden } };
            _guard = new LocalPathGuard(_cfg);
        }

        [TestCleanup]
        public void End()
        {
            foreach (string link in _links) try { Directory.Delete(link); } catch { }   // the link only, never what it points to
            try { Directory.Delete(_root, true); } catch { }
        }

        private readonly List<string> _links = new List<string>();
        private string P(string rel) => Path.Combine(_root, rel);
        private string Dir(string rel) { Directory.CreateDirectory(P(rel)); return P(rel); }
        private string Write(string rel, string text) { Directory.CreateDirectory(Path.GetDirectoryName(P(rel))); File.WriteAllText(P(rel), text); return P(rel); }

        private void Junction(string link, string target)
        {
            _links.Add(link);
            using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true }))
                p.WaitForExit();
            Assert.IsTrue(Directory.Exists(link), "junction");
        }

        private string Zip(string rel, params string[] entries)
        {
            using (var za = ZipFile.Open(P(rel), ZipArchiveMode.Create))
                foreach (string e in entries)
                    using (var w = new StreamWriter(za.CreateEntry(e).Open())) w.Write("x");
            return P(rel);
        }

        private static LocalPlan Take(LocalOperationPlanner planner, LocalPlan plan)
        {
            Assert.IsTrue(plan.CanExecute, string.Join("; ", plan.BlockedReasons.Concat(plan.Items.Select(i => i.Reason))));
            Assert.IsTrue(planner.TryTakePlan(plan.PlanId, plan.ConfirmToken, out var taken, out string err), err);
            return taken;
        }

        private LocalExecuteResult Run(LocalPlan plan) =>
            new LocalOperationExecutor(_cfg, _guard, null, P("audit.jsonl")).Execute(plan, null, CancellationToken.None);

        [TestMethod]
        public void PrivateFolders_AreNoDestination_AndDoNotTellWhatIsInThem()
        {
            string f = Write("in\\a.txt", "a"), taken = Write("hidden\\a.txt", "other");
            foreach (string to in new[] { taken, Path.Combine(_hidden, "new.txt"), _hidden })
            {
                Assert.IsFalse(_guard.CheckWriteDestinationAllowed(to, out _, out string why), to);
                StringAssert.Contains(why, "privatePaths");
            }
            string link = P("link");
            Junction(link, _hidden);
            Assert.IsFalse(_guard.CheckWriteDestinationAllowed(Path.Combine(link, "x.txt"), out _, out _), "through a link");
            using (var planner = new LocalOperationPlanner(_cfg, _guard, null))
            {
                var plan = planner.PlanMoveOrCopy("move", new[] { f }, _hidden, "rename");
                Assert.IsFalse(plan.CanExecute);
                Assert.IsFalse(JsonSerializer.Serialize(plan).Contains("a (1).txt"), "a second name would tell that the first is taken");
            }
        }

        [TestMethod]
        public void Grep_ForAnAiThatMaySeeNoText_IsNoGuessingGame()
        {
            Write("code\\a.py", "import os\nprint('walrus')\n");
            Write("code\\b.py", "password = 'walrus99'\n");
            var analysis = new LocalAnalysisService(_cfg, _guard, null);
            var roots = new List<string> { P("code") };
            Assert.ThrowsExactly<InvalidOperationException>(() => analysis.GrepLocalFiles(roots, "w[a-m].*", true, contentBlind: true));
            Assert.ThrowsExactly<InvalidOperationException>(() => analysis.GrepLocalFiles(roots, "wa", contentBlind: true));
            foreach (bool grouped in new[] { false, true })
            {
                string blind = JsonSerializer.Serialize(analysis.GrepLocalFiles(roots, "walrus", groupByProject: grouped, contentBlind: true));
                Assert.IsFalse(blind.Contains("b.py"), blind);
                StringAssert.Contains(blind, grouped ? "code" : "a.py");
                StringAssert.Contains(JsonSerializer.Serialize(analysis.GrepLocalFiles(roots, "wal.us", true, groupByProject: grouped)), "b.py");
            }
        }

        [TestMethod]
        public void PipelineCheckpoints_KeepNoSecrets_AndNoPreparedLists()
        {
            string dir = Dir("store");
            var store = new PipelineCheckpointStore(dir, new[] { _hidden });
            store.Save("pipe_1", new PipelineSpec(), new[]
            {
                new PipelineUnit { Name = "a.docx", Text = "Router, password: hunter22" },
                new PipelineUnit { Name = "b.docx", Text = "Water invoice" },
            }, null);
            Assert.IsTrue(store.TryLoad("pipe_1", out _, out var units, out var meta));
            Assert.AreEqual("|Water invoice", string.Join("|", units.Select(u => u.Text)));
            Assert.AreEqual(1L, meta["dropped_text_capped"]);
            Directory.CreateDirectory(Path.Combine(store.StagedDir, "x"));
            File.WriteAllText(Path.Combine(store.StagedDir, "x", "list_index.csv"), "path");
            new PipelineCheckpointStore(dir, new[] { _hidden, P("more") });
            Assert.IsFalse(Directory.Exists(store.StagedDir), "other private folders: prepared lists are removed too");
        }

        [TestMethod]
        public void WebPages_AreNotFollowedIntoTheOwnNetwork()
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
                Task.Run(() =>
                {
                    while (web.IsListening)
                    {
                        System.Net.HttpListenerContext c;
                        try { c = web.GetContext(); } catch { return; }
                        string at = c.Request.Url.AbsolutePath;
                        c.Response.ContentType = "text/html; charset=utf-8";
                        if (at == "/public" || at == "/moved") c.Response.Redirect(at == "/moved" ? "/public2" : "/router");
                        else if (at == "/loop") c.Response.Redirect("/loop");
                        else if (at == "/file") c.Response.Redirect("ftp://localhost/x");
                        else { var b = Encoding.UTF8.GetBytes("<html><body><p>Text of " + at + "</p></body></html>"); c.Response.OutputStream.Write(b, 0, b.Length); }
                        c.Response.Close();
                    }
                });
                try
                {
                    RagServer.WebRedirects.IsInternalForTest = u => u.AbsolutePath == "/router";
                    var ex = Assert.Throws<Exception>(() => RagServer.RagExtract.ExtractUrl(root + "public", null));
                    Assert.IsInstanceOfType(ex, typeof(System.Net.Http.HttpRequestException));
                    StringAssert.Contains((string)RagServer.RagExtract.ExtractUrl(root + "moved", null)["markdown"], "/public2");
                    StringAssert.Contains((string)RagServer.RagExtract.ExtractUrl(root + "router", null)["markdown"], "/router");   // asked for by the user
                    Assert.Throws<Exception>(() => RagServer.RagExtract.ExtractUrl(root + "loop", null));
                    Assert.Throws<Exception>(() => RagServer.RagExtract.ExtractUrl(root + "file", null));
                }
                finally { RagServer.WebRedirects.IsInternalForTest = null; web.Stop(); }
            }
            foreach (string s in new[] { "http://192.168.1.1/", "http://10.0.0.1/", "http://127.0.0.1/", "http://[::1]/", "http://[::ffff:10.0.0.1]/", "http://[fd00::1]/", "http://localhost./", "http://nas/", "http://printer.local/", "http://100.64.0.1/", "http://0.0.0.0/", "http://2130706433/" })
                Assert.IsTrue(RagServer.WebRedirects.IsInternal(new Uri(s)), s);
            foreach (string s in new[] { "http://8.8.8.8/", "http://172.32.0.1/", "http://[2001:4860:4860::8888]/" }) Assert.IsFalse(RagServer.WebRedirects.IsInternal(new Uri(s)), s);
        }

        private (PipelineEngine Engine, LocalOperationPlanner Planner) Engine()
        {
            return (new PipelineEngine(_guard, null, new LocalAnalysisService(_cfg, _guard, null), new PipelineCheckpointStore(P("_store"), _guard.PrivatePaths),
                new PipelinePresetStore(P("_presets.json")), new SandboxedExtractClient(forceInProcess: true), ownsExtractor: true), new LocalOperationPlanner(_cfg, _guard, null));
        }

        private static JsonElement Ask(PipelineEngine e, object args) =>
            JsonDocument.Parse(JsonSerializer.Serialize(e.Handle(JsonDocument.Parse(JsonSerializer.Serialize(args)).RootElement, false, null, CancellationToken.None))).RootElement;

        [TestMethod]
        public void Refine_UsesTheShortForms_OrSaysThatItCannot()
        {
            Write("in\\a.txt", "apple pear"); Write("in\\b.txt", "apple");
            var (engine, _) = Engine();
            using (engine)
            {
                var run = Ask(engine, new { action = "run", roots = new[] { P("in") }, stages = new[] { new { name = "k", require_any = new[] { "apple" } } } });
                Assert.AreEqual(2, run.GetProperty("kept_units").GetInt32());
                string id = run.GetProperty("run_id").GetString();
                Assert.AreEqual(1, Ask(engine, new { action = "refine", run_id = id, roots = new[] { P("in") + "\\" }, require_all = new[] { "pear" } }).GetProperty("kept_units").GetInt32());
                foreach (object other in new object[] { new { action = "refine", run_id = id, roots = new[] { P("other") } }, new { action = "refine", run_id = id, types = new[] { "PDF" } }, new { action = "refine", run_id = id, name_contains = "b" } })
                    Assert.ThrowsExactly<ArgumentException>(() => Ask(engine, other));
            }
        }

        [TestMethod]
        public void PipelineWalk_TakesNamesAndDatesAsTheIndexDoes()
        {
            foreach (string n in new[] { "Invoice 2026", "Order", "20240105_Report", "Invoice" }) Write("in\\" + n + ".txt", n);
            var (engine, _) = Engine();
            using (engine)
            {
                int Kept(object source) => Ask(engine, new { action = "run", roots = new[] { P("in") }, spec = new { metadata_only = true, source } }).GetProperty("kept_units").GetInt32();
                Assert.AreEqual(2, Kept(new { name_contains = "invoice 2026|order" }));
                Assert.AreEqual(1, Kept(new { date_field = "filename", from_date = "2024-01-01", to_date = "2024-01-31" }));
            }
        }

        [TestMethod]
        public void Workbook_EverySheetIsRead_AlsoAfterALongOne()
        {
            string f = P("long.xlsx");
            using (var doc = DocumentFormat.OpenXml.Packaging.SpreadsheetDocument.Create(f, DocumentFormat.OpenXml.SpreadsheetDocumentType.Workbook))
            {
                var wb = doc.AddWorkbookPart();
                wb.Workbook = new DocumentFormat.OpenXml.Spreadsheet.Workbook();
                var strings = wb.AddNewPart<DocumentFormat.OpenXml.Packaging.SharedStringTablePart>();
                strings.SharedStringTable = new DocumentFormat.OpenXml.Spreadsheet.SharedStringTable(new DocumentFormat.OpenXml.Spreadsheet.SharedStringItem(new DocumentFormat.OpenXml.Spreadsheet.Text("shared words")));
                var sheets = new DocumentFormat.OpenXml.Spreadsheet.Sheets();
                for (uint n = 1; n <= 2; n++)
                {
                    var data = new DocumentFormat.OpenXml.Spreadsheet.SheetData();
                    for (int r = 0; r < (n == 1 ? 700 : 1); r++)
                        data.Append(new DocumentFormat.OpenXml.Spreadsheet.Row(n == 1
                            ? new DocumentFormat.OpenXml.Spreadsheet.Cell { DataType = DocumentFormat.OpenXml.Spreadsheet.CellValues.InlineString, InlineString = new DocumentFormat.OpenXml.Spreadsheet.InlineString(new DocumentFormat.OpenXml.Spreadsheet.Text(new string('a', 1000))) }
                            : new DocumentFormat.OpenXml.Spreadsheet.Cell { DataType = DocumentFormat.OpenXml.Spreadsheet.CellValues.SharedString, CellValue = new DocumentFormat.OpenXml.Spreadsheet.CellValue("0"), CellFormula = new DocumentFormat.OpenXml.Spreadsheet.CellFormula("A1") }));
                    var part = wb.AddNewPart<DocumentFormat.OpenXml.Packaging.WorksheetPart>();
                    part.Worksheet = new DocumentFormat.OpenXml.Spreadsheet.Worksheet(data);
                    sheets.Append(new DocumentFormat.OpenXml.Spreadsheet.Sheet { Id = wb.GetIdOfPart(part), SheetId = n, Name = "S" + n });
                }
                wb.Workbook.Append(sheets);
                wb.Workbook.Save();
            }
            var units = new ExcelPipelineAdapter().Extract(new FileInfo(f), new PipelineSpec { Unit = "sheet" }, CancellationToken.None);
            Assert.AreEqual(2, units.Count, units[0].Error);
            Assert.IsTrue(units[0].HasText && !units[0].HasFormulas);
            Assert.AreEqual("shared words", units[1].Text.Trim());
            Assert.IsTrue(units[1].HasFormulas);
        }

        [TestMethod]
        public void HalfACharacterInAName_DoesNotStopAnything()
        {
            string half = "a\uD842b";
            Assert.AreEqual("a\uFFFDb", TextFolding.SafeNormalize(half, NormalizationForm.FormKC));
            Assert.AreEqual("𠮷が", TextFolding.SafeNormalize("𠮷か\u3099", NormalizationForm.FormC));
            Assert.IsTrue(TextFolding.FoldForSearch(half).Length == 3);
            Write("in\\" + half + ".txt", "word");
            var (engine, _) = Engine();
            using (engine)
                Assert.AreEqual(1, Ask(engine, new { action = "run", roots = new[] { P("in") }, stages = new[] { new { name = "k", require_any = new[] { "word" } } } }).GetProperty("kept_units").GetInt32());
        }

        [TestMethod]
        public void SearchInText_NeverTheWholePc_ForAFolderThatIsNotUnderstood()
        {
            using (var index = new LocalIndexService(P("i.db"), _cfg, _guard))
            using (var texts = new LocalContentIndexService(P("t.db"), _cfg, _guard, index))
                Assert.ThrowsExactly<ArgumentException>(() => texts.SearchContent("word", new List<string> { "C:\\a|b?" }));
        }

        [TestMethod]
        public void IndexPrefilter_LeavesOutWordsItCannotAnswer()
        {
            bool Pick(string word, bool strip = false) => PipelineEngine.TryPickStage05Keywords(new PipelineSpec
            { Normalize = new PipelineNormalize { StripWhitespace = strip }, Stages = new List<PipelineStage> { new PipelineStage { RequireAny = new List<string> { word } } } }, out _, out _);
            Assert.IsTrue(Pick("見積書") && Pick("工事") && Pick("invoice 2026") && Pick("A1"));
            Assert.IsFalse(Pick("山田 太郎") || Pick("C#") || Pick("#1") || Pick("見積書", strip: true) || Pick("a"));
        }

        [TestMethod]
        public void SecretCheck_IsQuick_AndTheQuickPassMissesNothing()
        {
            string x = new string('Q', 40), tok = "abcDEF0123456789abcDEF0123456789";
            foreach (string s in new[]
            {
                "-----BEGIN RSA PRIVATE KEY-----", "-----begin private key block-----", "AKIAABCDEFGHIJKLMNOP", "ASIAABCDEFGHIJKLMNOP", "sk-" + tok, "sk_live_" + tok, "rk_live_" + tok,
                "ghp_" + tok, "gho_" + tok, "ghu_" + tok, "ghs_" + tok, "ghr_" + tok, "github_pat_" + tok, "xoxb-" + tok, "xoxs-" + tok, "AIza" + tok, "password=1", "\"PASSWD\": \"x\"", "Passphrase : x", "DB_PASSWORD=x",
                "dbPassword=x", "pwd=x", "パスワード：abc", "client_secret=abcd", "api_key=abcd", "ApiKey: abcd", "secret_key=abcd", "access_token=abcd", "auth_token=abcd", "Bearer " + tok,
            })
                foreach (string t in new[] { s, " " + s, s + " " + x, x + "\n" + s + "\n" + x })
                {
                    Assert.IsTrue(SecretContentScanner.SlowMatchForTest(t), "no longer a pattern: " + t);
                    Assert.IsTrue(SecretContentScanner.ContainsSecret(t), t);
                }
            Assert.IsFalse(SecretContentScanner.ContainsSecret("a_b c-d passage basic apiary bear"));
            string longText = new string('x', 30000);
            SecretContentScanner.ContainsSecret(longText);
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 200; i++) SecretContentScanner.ContainsSecret(longText);
            Assert.IsTrue(sw.ElapsedMilliseconds < 1500, sw.ElapsedMilliseconds + " ms for 200 texts (was 11,000)");
        }

        private LocalOperationExecutor Executor => new LocalOperationExecutor(_cfg, _guard, null, P("audit.jsonl"));
        private string All(string rel) => string.Join(" ", Directory.GetFiles(P(rel), "*", SearchOption.AllDirectories)
            .Select(f => f.Substring(P(rel).Length + 1) + "=" + File.ReadAllText(f)).OrderBy(s => s, StringComparer.Ordinal));

        private string SwapFoldersAndRenameInside()
        {
            Write("w\\A\\x.txt", "of A"); Write("w\\A\\z.txt", "z"); Write("w\\B\\y.txt", "of B");
            using (var planner = new LocalOperationPlanner(_cfg, _guard, null))
            {
                var res = Run(Take(planner, planner.PlanRename(new[] { (P("w\\A\\x.txt"), "y.txt"), (P("w\\A"), "B"), (P("w\\B"), "A") })));
                Assert.AreEqual("A\\y.txt=of B B\\y.txt=of A B\\z.txt=z", All("w"), string.Join("; ", res.Errors));
                return res.OpId;
            }
        }

        [TestMethod]
        public void Undo_OfTwoSwappedFolders_WithARenameInside()
        {
            string op = SwapFoldersAndRenameInside();
            var undo = Executor.UndoOperation(op);
            Assert.AreEqual("A\\x.txt=of A A\\z.txt=z B\\y.txt=of B", All("w"), string.Join("; ", undo.Errors));
            Assert.IsTrue(undo.Ok);
        }

        [TestMethod]
        public void Undo_Stopped_LeavesNothingUnderATemporaryName_AndGoesOnLater()
        {
            string op = SwapFoldersAndRenameInside();
            for (int stopAt = 0; stopAt < 3; stopAt++)
            {
                var cts = new CancellationTokenSource();
                int seen = 0;
                Executor.UndoOperation(op, false, p => { if (seen++ == stopAt) cts.Cancel(); }, cts.Token);
                Assert.IsFalse(All("w").Contains("__lf_undo"), All("w"));
            }
            Executor.UndoOperation(op);
            Assert.AreEqual("A\\x.txt=of A A\\z.txt=z B\\y.txt=of B", All("w"));
        }

        [TestMethod]
        public void Undo_AfterACrashDuringASwap_FindsTheFileUnderItsTemporaryName()
        {
            Write("w\\a.txt", "1"); Write("w\\b.txt", "2");
            string op;
            using (var planner = new LocalOperationPlanner(_cfg, _guard, null))
                op = Run(Take(planner, planner.PlanRename(new[] { (P("w\\a.txt"), "b.txt"), (P("w\\b.txt"), "a.txt") }))).OpId;
            Assert.AreEqual("a.txt=2 b.txt=1", All("w"));
            // As the log and the folder look when the PC goes off right after the first step of the Undo.
            string tmp = P("w\\.__lf_undo_12345678.txt");
            var entry = Executor.FindAuditEntry(op);
            var item = entry.Items.First(i => i.Destination.EndsWith("a.txt"));
            item.TempPath = tmp;
            File.AppendAllText(P("audit.jsonl"), JsonSerializer.Serialize(new LocalAuditEntry { OpId = op, OperationType = "rename", State = "completed", RecordKind = "step", Step = item }) + "\n");
            File.Move(P("w\\a.txt"), tmp);
            var undo = Executor.UndoOperation(op);
            Assert.AreEqual("a.txt=1 b.txt=2", All("w"), string.Join("; ", undo.Errors));
        }

        [TestMethod]
        public void Undo_AfterAPartOfTheNewerOneFailed_KeepsTheOrder()
        {
            Write("w\\a.txt", "a"); Write("w\\b.txt", "b"); Dir("w\\one"); Dir("w\\two");
            string first, second;
            using (var planner = new LocalOperationPlanner(_cfg, _guard, null))
            {
                first = Run(Take(planner, planner.PlanMoveOrCopy("move", new[] { P("w\\a.txt"), P("w\\b.txt") }, P("w\\one"), "rename"))).OpId;
                second = Run(Take(planner, planner.PlanMoveOrCopy("move", new[] { P("w\\one\\a.txt"), P("w\\one\\b.txt") }, P("w\\two"), "rename"))).OpId;
            }
            Write("w\\one\\a.txt", "in the way");
            Assert.AreEqual(1, Executor.UndoOperation(second).Failed);
            var early = Executor.UndoOperation(first);
            Assert.IsFalse(early.Ok);
            StringAssert.Contains(string.Join(" ", early.Errors), second);
            Assert.AreEqual(second, Executor.ListOperations(null, 10).First(o => o.Entry.OpId == first).BlockedBy);

            File.Delete(P("w\\one\\a.txt"));
            Assert.AreEqual(second, Executor.UndoOperation(null).OpId, "without a number: the one that is not finished");
            Assert.IsTrue(Executor.UndoOperation(first).Ok);
            Assert.AreEqual("a.txt=a b.txt=b", All("w"));
        }

        [TestMethod]
        public void Undo_OfAnOlderOperation_IsNotHeldUpByAFileThatIsGone()
        {
            Write("w\\a.txt", "a"); Write("w\\b.txt", "b"); Dir("w\\one"); Dir("w\\two");
            string first, second;
            using (var planner = new LocalOperationPlanner(_cfg, _guard, null))
            {
                first = Run(Take(planner, planner.PlanMoveOrCopy("move", new[] { P("w\\a.txt"), P("w\\b.txt") }, P("w\\one"), "rename"))).OpId;
                second = Run(Take(planner, planner.PlanMoveOrCopy("move", new[] { P("w\\one\\a.txt"), P("w\\one\\b.txt") }, P("w\\two"), "rename"))).OpId;
            }
            File.Delete(P("w\\two\\a.txt"));
            Executor.UndoOperation(second);
            Assert.AreEqual(1, Executor.UndoOperation(first).Reversed);
            Assert.AreEqual("b.txt=b", All("w"));
        }

        [TestMethod]
        public void Extract_ChecksTheFolderOfEveryEntry()
        {
            using (var planner = new LocalOperationPlanner(_cfg, _guard, null))
            {
                string other = Dir("other");
                Dir(@"out\sub");
                Junction(P(@"out\link"), other);
                Assert.IsFalse(planner.PlanExtract(Zip("a.zip", "ok.txt", "hidden/new.txt"), _root).CanExecute, "private folder");
                Assert.IsFalse(planner.PlanExtract(Zip("b.zip", "hidden/"), _root).CanExecute, "private folder, no file");
                Assert.IsFalse(planner.PlanExtract(Zip("c.zip", "link/new.txt"), P("out")).CanExecute, "junction");
                Assert.IsFalse(planner.PlanExtract(Zip("d.zip", "AppData/Roaming/x.txt"), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).CanExecute, "protected folder");

                var res = Run(Take(planner, planner.PlanExtract(Zip("e.zip", "ok.txt", "sub/new.txt", "fresh/deep/x.txt"), P("out"))));
                Assert.IsTrue(res.Ok, string.Join("; ", res.Errors));
                Assert.IsTrue(File.Exists(P(@"out\sub\new.txt")) && File.Exists(P(@"out\fresh\deep\x.txt")));
            }
        }

        [TestMethod]
        public void Extract_ChecksAgainWhenItRuns()
        {
            using (var planner = new LocalOperationPlanner(_cfg, _guard, null))
            {
                Dir("out");
                var plan = Take(planner, planner.PlanExtract(Zip("a.zip", "first.txt", "sub/new.txt"), P("out")));
                Junction(P(@"out\sub"), _hidden);
                Assert.IsFalse(Run(plan).Ok);
                Assert.AreEqual(0, Directory.GetFiles(_hidden).Length);
                Assert.IsFalse(File.Exists(P(@"out\first.txt")), "rolled back");
            }
        }

        [TestMethod]
        public void CopyAndZip_CheckTheSourceAgainWhenTheyRun()
        {
            Write(@"hidden\secret.txt", "secret");
            using (var planner = new LocalOperationPlanner(_cfg, _guard, null))
            {
                Dir("dest");
                Write(@"src1\a.txt", "a"); Write(@"src2\a.txt", "a");
                var copy = Take(planner, planner.PlanMoveOrCopy("copy", new[] { P("src1") }, P("dest")));
                var zip = Take(planner, planner.PlanArchive(new[] { P("src2") }, P("z.zip")));
                foreach (string s in new[] { "src1", "src2" }) { Directory.Delete(P(s), true); Junction(P(s), _hidden); }
                Assert.IsFalse(Run(copy).Ok, "copy");
                Assert.IsFalse(Run(zip).Ok, "zip");
                Assert.AreEqual(0, Directory.GetFileSystemEntries(P("dest")).Length);
                Assert.IsFalse(File.Exists(P("z.zip")));
            }
        }

        [TestMethod]
        public void PartialHash_NeedsTheSizeThatWasListed()
        {
            string f = Write("a.bin", new string('x', 300000));
            Assert.IsNotNull(LocalAnalysisService.ComputePartialSha256(f, 300000));
            Assert.IsNull(LocalAnalysisService.ComputePartialSha256(f, 1000), "grown");
            Assert.IsNull(LocalAnalysisService.ComputePartialSha256(f, 400000), "shrunk");
        }

        [TestMethod]
        public void MetadataOnlyRun_NeverOpensAFile()
        {
            foreach (string n in new[] { "broken.xlsx", "broken.docx", "notes.txt", "plan.dxf", "photo.jpg" }) Write(@"in\" + n, "not what the name says: " + n);
            var opened = new List<string>();
            using (var engine = new PipelineEngine(_guard, null, new LocalAnalysisService(_cfg, _guard, null),
                new PipelineCheckpointStore(P("_store"), _guard.PrivatePaths), new PipelinePresetStore(P("_presets.json")), new SandboxedExtractClient(forceInProcess: true), ownsExtractor: true))
            {
                PipelineEngine.OnStage2OpenForTest = f => { lock (opened) if (f.StartsWith(_root)) opened.Add(f); };
                var args = JsonDocument.Parse(JsonSerializer.Serialize(new { roots = new[] { P("in") }, stages = new[] { new { name = "names", exclude_filename_any = new[] { "zzz" } } } })).RootElement;
                var r = JsonDocument.Parse(JsonSerializer.Serialize(engine.Handle(args, false, null, CancellationToken.None))).RootElement;
                CollectionAssert.AreEquivalent(new[] { "broken.xlsx", "broken.docx", "notes.txt", "plan.dxf", "photo.jpg" },
                    r.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()).ToArray());
            }
            PipelineEngine.OnStage2OpenForTest = null;
            Assert.AreEqual(0, opened.Count, string.Join(", ", opened));
        }

        [TestMethod]
        public async Task ContentIndex_KeepsDocuments_ThatSwapOrFollowEachOther()
        {
            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            string d = Dir("docs");
            foreach (string n in new[] { "a", "b", "c", "d", "e" }) File.WriteAllText(P($@"docs\{n}.txt"), "content of kanata" + n, new UTF8Encoding(false));
            using (var index = new LocalIndexService(P(@"_db\i.db"), cfg, guard))
            using (var content = new LocalContentIndexService(P(@"_db\c.db"), cfg, guard, index, forceInProcessExtractor: true))
            {
                await index.ScanRootsAsync(new[] { d }, CancellationToken.None);
                await content.RefreshIncrementalAsync(CancellationToken.None);
                string Where(string n)
                {
                    var r = JsonDocument.Parse(JsonSerializer.Serialize(content.SearchContent("kanata" + n, new List<string> { d }))).RootElement.ToString();
                    return string.Join(",", new[] { "a", "b", "c", "d", "e", "z" }.Where(x => r.Contains($"\\\\{x}.txt")));
                }
                foreach (string n in new[] { "a", "b", "c", "d", "e" }) Assert.AreEqual(n, Where(n), "before");

                // As after an operation: the files are already in their new places.
                void Moved(params (string From, string To)[] steps)
                {
                    foreach (var m in steps) File.Move(P($@"docs\{m.From}.txt"), P($@"docs\{m.From}.tmp"));
                    foreach (var m in steps) { File.Delete(P($@"docs\{m.To}.txt")); File.Move(P($@"docs\{m.From}.tmp"), P($@"docs\{m.To}.txt")); }
                    var moves = steps.Select(m => (P($@"docs\{m.From}.txt"), P($@"docs\{m.To}.txt"), false)).ToList();
                    index.SyncMovesAndPaths(moves, moves.SelectMany(m => new[] { m.Item1, m.Item2 }).ToList());
                    content.SyncMovedOrDeletedPaths(moves, null);
                }

                // a <-> b, and c -> d -> e -> z, first the step whose place is still taken.
                Moved(("a", "b"), ("b", "a"), ("c", "d"), ("d", "e"), ("e", "z"));
                foreach (var (n, at) in new[] { ("a", "b"), ("b", "a"), ("c", "d"), ("d", "e"), ("e", "z") }) Assert.AreEqual(at, Where(n), "after: " + n);

                // The other order, and a file that is really replaced.
                Moved(("e", "c"), ("a", "z"));
                Assert.AreEqual("c", Where("d"));
                Assert.AreEqual("z", Where("b"));
                Assert.AreEqual("", Where("e"), "its place was taken by another file");
            }
        }

        // ---- smaller things of the same review

        [TestMethod]
        public void Rename_ToAFileOfTheBatchThatStays_IsRefused()
        {
            string a = Write("n\\a.txt", "a"), b = Write("n\\b.txt", "b"), c = Write("n\\c.txt", "c");
            using (var planner = new LocalOperationPlanner(_cfg, _guard, null))
            {
                // b keeps its name, so a cannot have it, and c cannot have the name of a.
                var plan = planner.PlanRename(new[] { (a, "b.txt"), (b, "b.txt"), (c, "a.txt") });
                Assert.AreEqual("a.txt:blocked b.txt:skip c.txt:blocked", string.Join(" ", plan.Items.OrderBy(i => i.Source, StringComparer.Ordinal).Select(i => Path.GetFileName(i.Source) + ":" + i.Status)));
                // All three move on: fine.
                plan = planner.PlanRename(new[] { (a, "b.txt"), (b, "d.txt"), (c, "a.txt") });
                Assert.IsTrue(plan.Items.All(i => i.Status == "ok"), string.Join("; ", plan.Items.Select(i => i.Reason)));
            }
        }

        [TestMethod]
        public void Recycle_AndArchive_AFileInAChosenFolder_CountsOnce()
        {
            string f = Write("both\\sub\\f.txt", "12345");
            using (var planner = new LocalOperationPlanner(_cfg, _guard, null))
                foreach (var plan in new[] { planner.PlanRecycle(new[] { f, P("both") }), planner.PlanArchive(new[] { P("both"), f }, P("both.zip")) })
                {
                    Assert.AreEqual("both", Path.GetFileName(plan.Items.Single(i => i.Status == "ok").Source), plan.OperationType);
                    Assert.AreEqual("skip", plan.Items.Single(i => i.Source == f).Status, plan.OperationType);
                    Assert.AreEqual(5, plan.TotalBytes, plan.OperationType);
                }
        }

        [TestMethod]
        public void Undo_OfAFolderFromAnotherDrive_WhenItsEmptyShellStayed()
        {
            string src = Path.GetDirectoryName(Path.GetDirectoryName(Write("cross\\deep\\f.txt", "f")));
            string dest = Dir("elsewhere");
            LocalOperationExecutor.TestForceCrossDrive = true;
            try
            {
                using (var planner = new LocalOperationPlanner(_cfg, _guard, null))
                {
                    var res = Run(Take(planner, planner.PlanMoveOrCopy("move", new[] { src }, dest)));
                    Assert.IsTrue(res.Ok, string.Join("; ", res.Errors));
                    Dir("cross\\deep");   // as when Explorer still had it open
                    var undo = Executor.UndoOperation(res.OpId);
                    Assert.IsTrue(undo.Ok, string.Join("; ", undo.Errors));
                    Assert.AreEqual("f", File.ReadAllText(P("cross\\deep\\f.txt")));

                    // With a file in it, it is somebody's folder: nothing is touched.
                    res = Run(Take(planner, planner.PlanMoveOrCopy("move", new[] { src }, dest)));
                    Write("cross\\deep\\new.txt", "new");
                    undo = Executor.UndoOperation(res.OpId);
                    Assert.IsFalse(undo.Ok);
                    Assert.AreEqual("deep\\new.txt=new", All("cross"));
                    Assert.AreEqual("cross\\deep\\f.txt=f", All("elsewhere"));
                }
            }
            finally { LocalOperationExecutor.TestForceCrossDrive = false; }
        }

        [TestMethod]
        public void MarkOfTheWeb_AtTheLengthLimit()
        {
            byte[] mark = Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n");
            foreach (int length in new[] { 200, 240, 247 })
            {
                string f = Write(new string('a', length - _root.Length - 5) + ".txt", "x");
                Assert.AreEqual(length, f.Length);
                Win32SafeOps.WriteZoneIdentifier(f, mark);
                CollectionAssert.AreEqual(mark, Win32SafeOps.ReadZoneIdentifier(f), "length " + length);
            }
        }

        [TestMethod]
        public void Tags_OfAMovedFile_AllKnowTheNewPlace()
        {
            string f = Write("t\\f.txt", "x"), to = P("t\\g.txt");
            var store = new TagStore(P("tags.db"));
            store.SetTags(new[] { f }, new[] { "one" }, false);
            if (!TagStore.FileKey(f).StartsWith("id:")) Assert.Inconclusive("no file ids on this drive");
            File.Move(f, to);
            store.SetTags(new[] { to }, new[] { "two" }, false);
            Assert.AreEqual(to, store.Find(new[] { "one" }, _ => null).Single().Path);
            File.Delete(to);
            Assert.AreEqual(1, store.SetTags(new[] { to }, new[] { "one" }, true), "removed by its last place");
        }

        [TestMethod]
        public void References_OnlyWholePathsAreReplaced()
        {
            var map = new List<(string, string)> { (@"D:\a", @"D:\z") };
            Assert.AreEqual(@"D:\z\f ""D:/z"" MYD:\a (D:\z) D:\ab", LocalReferenceUpdater.ReplacePaths(@"D:\a\f ""D:/a"" MYD:\a (D:\a) D:\ab", map, out int n));
            Assert.AreEqual(3, n);
        }

        [TestMethod]
        public void OtherDrives_ProgramFolders_AreProtectedByName()
        {
            string drive = Path.GetPathRoot(Environment.SystemDirectory);
            foreach (string name in new[] { "Program Files (Test only)\\x", "$SysReset", "pagefile.sys" })
                Assert.IsTrue(_guard.IsLevelBProtected(drive + name, out _), name);
            Assert.IsFalse(_guard.IsLevelBProtected(P("Program Files\\x"), out _), "only at the top of a drive");
        }

        [TestMethod]
        public void Search_WithOtherSwitches_IsAnotherSearch()
        {
            string Of(Action<LocalSearchQuery> set) { var q = new LocalSearchQuery { NameContains = "x" }; set(q); return LocalIndexService.ComputeQueryFingerprint(q); }
            var all = new[] { Of(q => { }), Of(q => q.IncludeSystem = true), Of(q => q.IncludeAppsAndGames = true), Of(q => q.ExcludeProjectFiles = false), Of(q => q.ExcludeProjectFiles = true) };
            Assert.AreEqual(all.Length, all.Distinct().Count());
        }

        [TestMethod]
        public async Task Index_AFolderRenamedToNodeModules_IsForgotten()
        {
            string d = Dir("proj\\lib");
            Write("proj\\lib\\deep\\a.txt", "a");
            using (var index = new LocalIndexService(P(@"_db\i.db"), _cfg, _guard))
            {
                await index.ScanRootsAsync(new[] { P("proj") }, CancellationToken.None);
                int Count() => index.SearchLocal(new LocalSearchQuery { Roots = new List<string> { P("proj") }, Kind = "all" }).TotalCount;
                Assert.IsTrue(Count() >= 3);
                Directory.Move(d, P("proj\\node_modules"));
                index.SyncMovesAndPaths(new[] { (d, P("proj\\node_modules"), true) }, null);
                Assert.AreEqual(0, index.SearchLocal(new LocalSearchQuery { Roots = new List<string> { P("proj") }, NameContains = "a.txt", Kind = "all" }).TotalCount);
            }
        }

        [TestMethod]
        public void Server_ReadsRequestsFromAFile_AndEnds()
        {
            string exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "LocalFiles.Mcp.exe");
            if (!File.Exists(exe)) Assert.Inconclusive("no server beside the tests");
            // Longer than one read (4,096 bytes), so the place in the file matters.
            var lines = Enumerable.Range(1, 60).Select(i => "{\"jsonrpc\":\"2.0\",\"id\":" + i + ",\"method\":\"ping\",\"params\":{\"pad\":\"" + new string('p', 100) + "\"}}");
            Write("in.txt", string.Join("\n", lines) + "\n");
            Write("cfg.json", "{}");
            File.WriteAllText(P("go.cmd"), $"@\"{exe}\" --config \"{P("cfg.json")}\" --index-db \"{P("i.db")}\" --content-db \"{P("t.db")}\" --audit-log \"{P("a.jsonl")}\" --data-root \"{P("data")}\" --no-watchers --no-auto-scan < \"{P("in.txt")}\" > \"{P("out.txt")}\"\r\n", Encoding.Default);
            using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{P("go.cmd")}\"") { UseShellExecute = false, CreateNoWindow = true }))
            {
                bool ended = p.WaitForExit(40000);
                if (!ended) Process.Start(new ProcessStartInfo("taskkill", $"/t /f /pid {p.Id}") { UseShellExecute = false, CreateNoWindow = true }).WaitForExit();
                Assert.IsTrue(ended, "it read the start of the file again and again");
            }
            var ids = File.ReadAllLines(P("out.txt")).Where(l => l.Length > 0).Select(l => JsonDocument.Parse(l).RootElement).Where(r => r.TryGetProperty("id", out _)).Select(r => r.GetProperty("id").GetInt32()).ToList();
            CollectionAssert.AreEqual(Enumerable.Range(1, 60).ToList(), ids);
        }
    }
}
