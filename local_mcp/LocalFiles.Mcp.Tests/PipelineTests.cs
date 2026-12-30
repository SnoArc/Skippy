using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using LocalFiles.Mcp;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace LocalFiles.Mcp.Tests
{
    // Pipeline guide v3, Phase 1: run_pipeline (list / run / refine), adapters, anti-oracle guard, checkpoints.
    [TestClass]
    public class PipelineTests
    {
        private static string NewRoot(string tag)
        {
            string d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "_lfm_pipe_" + tag + "_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(d);
            return d;
        }

        private static (PipelineEngine Engine, string StoreDir) NewEngine(string root, LocalMcpConfig cfg = null)
        {
            cfg = cfg ?? new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            string storeDir = Path.Combine(root, "_store");
            var engine = new PipelineEngine(guard, null, new LocalAnalysisService(cfg, guard, null),
                new PipelineCheckpointStore(storeDir, guard.PrivatePaths), new PipelinePresetStore(Path.Combine(root, "_store_presets.json")),
                new SandboxedExtractClient(forceInProcess: true), ownsExtractor: true);
            return (engine, storeDir);
        }

        /// <summary>A filter the user saved, with sheet names (a rule a cloud model may not write itself).</summary>
        private static void SaveSheetsPreset(string root) => new PipelinePresetStore(Path.Combine(root, "_store_presets.json")).SaveUser(new PipelineSpec
        {
            Name = "sheets",
            Source = new PipelineSource { Types = new List<string> { "XLSX", "XLS", "XLSM", "ODS" } },
            Normalize = new PipelineNormalize { Nfkc = true, StripWhitespace = true, AsciiAlnum = true, CaseInsensitive = true },
            Stages = new List<PipelineStage>
            {
                new PipelineStage { Name = "sheet_names", XlsxSheetAny = new List<string> { "内訳", "表紙" } },
                new PipelineStage { Name = "exclude_templates", ExcludeFilenameAny = new List<string> { "テンプレート" } },
            },
        });

        private static JsonElement Run(PipelineEngine e, object args, bool contentBlind = false)
        {
            var a = JsonDocument.Parse(JsonSerializer.Serialize(args)).RootElement;
            return JsonDocument.Parse(JsonSerializer.Serialize(e.Handle(a, contentBlind, null, System.Threading.CancellationToken.None))).RootElement;
        }

        private static List<string> Names(JsonElement r) => r.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()).ToList();

        private static byte[] Png(int w, int h, int padTo)
        {
            var b = new byte[Math.Max(33, padTo)];
            new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' }.CopyTo(b, 0);
            b[16] = (byte)(w >> 24); b[17] = (byte)(w >> 16); b[18] = (byte)(w >> 8); b[19] = (byte)w;
            b[20] = (byte)(h >> 24); b[21] = (byte)(h >> 16); b[22] = (byte)(h >> 8); b[23] = (byte)h;
            new Random(w * 31 + h).NextBytes(new Span<byte>(b, 40, b.Length - 40).ToArray());   // padding differs per image
            for (int i = 40; i < b.Length; i++) b[i] = (byte)((i * 7 + w + h) & 0xFF);
            return b;
        }

        // JPEG: SOI, APP1 EXIF (little-endian TIFF, IFD0 with Orientation), SOF0 with height / width, padding.
        private static byte[] Jpeg(int w, int h, int orientation, int padTo)
        {
            var ms = new MemoryStream();
            ms.Write(new byte[] { 0xFF, 0xD8 }, 0, 2);
            var tiff = new List<byte> { (byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0, 1, 0, 0x12, 0x01, 3, 0, 1, 0, 0, 0, (byte)orientation, 0, 0, 0, 0, 0, 0, 0 };
            var app1 = new List<byte> { (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0 };
            app1.AddRange(tiff);
            int len = app1.Count + 2;
            ms.Write(new byte[] { 0xFF, 0xE1, (byte)(len >> 8), (byte)len }, 0, 4);
            ms.Write(app1.ToArray(), 0, app1.Count);
            ms.Write(new byte[] { 0xFF, 0xC0, 0, 11, 8, (byte)(h >> 8), (byte)h, (byte)(w >> 8), (byte)w, 1, 1, 0x11, 0 }, 0, 13);
            while (ms.Length < padTo) ms.WriteByte((byte)((ms.Length * 13 + w) & 0xFF));
            return ms.ToArray();
        }

        private static void Xlsx(string path, params string[] sheetNames)
        {
            using (var doc = SpreadsheetDocument.Create(path, SpreadsheetDocumentType.Workbook))
            {
                var wb = doc.AddWorkbookPart();
                wb.Workbook = new Workbook();
                var sheets = wb.Workbook.AppendChild(new Sheets());
                uint id = 1;
                foreach (string n in sheetNames)
                {
                    var ws = wb.AddNewPart<WorksheetPart>();
                    var data = new SheetData(new Row(new Cell { CellValue = new CellValue("金額 " + n), DataType = CellValues.String }));
                    ws.Worksheet = new Worksheet(data);
                    sheets.Append(new Sheet { Id = wb.GetIdOfPart(ws), SheetId = id++, Name = n });
                }
            }
        }

        [TestMethod]
        public void Pipeline_List_ShowsBuiltIns()
        {
            string root = NewRoot("list");
            try
            {
                var r = Run(NewEngine(root).Engine, new { action = "list" });
                var names = r.GetProperty("presets").EnumerateArray().Select(p => p.GetProperty("name").GetString()).ToList();
                CollectionAssert.IsSubsetOf(new[] { "photos_clean", "dedup_and_batch_any" }, names);
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void Pipeline_Dedup_KeepsCleanName_UniqueSizeNeverDropped()
        {
            string root = NewRoot("dedup");
            try
            {
                string d = Path.Combine(root, "in");
                Directory.CreateDirectory(d);
                File.WriteAllText(Path.Combine(d, "report.txt"), "same content");
                File.WriteAllText(Path.Combine(d, "report - Copy.txt"), "same content");
                File.WriteAllText(Path.Combine(d, "other.txt"), "diff content");   // same size, other bytes
                File.WriteAllText(Path.Combine(d, "unique.txt"), "a longer unique text");
                var r = Run(NewEngine(root).Engine, new { preset = "dedup_and_batch_any", roots = new[] { d } });
                Assert.AreEqual(4, r.GetProperty("source_files_total").GetInt32());
                Assert.AreEqual(3, r.GetProperty("unique_files").GetInt32());
                Assert.AreEqual(1, r.GetProperty("dedup_skipped").GetInt32());
                CollectionAssert.AreEquivalent(new[] { "report.txt", "other.txt", "unique.txt" }, Names(r), "the copy is the one dropped");
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void Pipeline_Images_SizeOrientationAndExifRotation()
        {
            string root = NewRoot("img");
            try
            {
                string d = Path.Combine(root, "photos");
                Directory.CreateDirectory(d);
                File.WriteAllBytes(Path.Combine(d, "big_landscape.png"), Png(1600, 900, 160 * 1024));
                File.WriteAllBytes(Path.Combine(d, "small.png"), Png(800, 600, 160 * 1024));
                File.WriteAllBytes(Path.Combine(d, "thumb.png"), Png(1600, 900, 2000));                 // under 150 KB
                File.WriteAllBytes(Path.Combine(d, "camera_upright.jpg"), Jpeg(1600, 900, 1, 170 * 1024));
                File.WriteAllBytes(Path.Combine(d, "camera_rotated.jpg"), Jpeg(1600, 900, 6, 171 * 1024)); // stored sideways: really portrait
                var r = Run(NewEngine(root).Engine, new { preset = "photos_clean", roots = new[] { d } });
                CollectionAssert.AreEquivalent(new[] { "big_landscape.png", "camera_upright.jpg" }, Names(r));
                var dropped = r.GetProperty("sample_dropped").EnumerateArray().ToDictionary(x => x.GetProperty("name").GetString(), x => x.GetProperty("drop_reason").GetString());
                Assert.AreEqual("smaller_than_min_size", dropped["thumb.png"]);
                Assert.AreEqual("image_too_narrow", dropped["small.png"]);
                Assert.AreEqual("image_too_narrow", dropped["camera_rotated.jpg"], "EXIF orientation 6 swaps width and height (900 wide)");
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void Pipeline_Excel_SheetNames_FileAndSheetUnits()
        {
            string root = NewRoot("xlsx");
            try
            {
                string d = Path.Combine(root, "books");
                Directory.CreateDirectory(d);
                Xlsx(Path.Combine(d, "estimate_A.xlsx"), "表紙", "内訳書", "Data");
                Xlsx(Path.Combine(d, "budget.xlsx"), "Sheet1");
                Xlsx(Path.Combine(d, "見積テンプレート.xlsx"), "内訳");
                var e = NewEngine(root).Engine;
                SaveSheetsPreset(root);
                var r = Run(e, new { preset = "sheets", roots = new[] { d } });
                CollectionAssert.AreEquivalent(new[] { "estimate_A.xlsx" }, Names(r), "budget has no such sheet; the template is excluded by name");
                var sheets = Run(e, new { preset = "sheets", roots = new[] { d }, spec = new { unit = "sheet" } });
                Assert.AreEqual(5, sheets.GetProperty("total_units").GetInt32(), "3 + 1 + 1 sheets");
                Assert.AreEqual(2, sheets.GetProperty("kept_units").GetInt32(), "表紙 and 内訳書 of estimate_A");
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void Pipeline_ContentBlind_AllowsSimpleKeywords_RefusesLocalOnlyAndProbing()
        {
            string root = NewRoot("oracle");
            try
            {
                string d = Path.Combine(root, "in");
                Directory.CreateDirectory(d);
                Xlsx(Path.Combine(d, "estimate.xlsx"), "内訳");
                var e = NewEngine(root).Engine;

                // Tracker N.1: cloud models may use simple text keywords (>= 2 chars) and classify_buckets.
                var kw = Run(e, new { roots = new[] { d }, stages = new[] { new { name = "kw", require_any = new[] { "金額" } } } }, contentBlind: true);
                Assert.AreEqual(1, kw.GetProperty("kept_units").GetInt32(), "simple >=2-char keywords are allowed in content-blind mode");
                var bkt = Run(e, new { roots = new[] { d }, spec = new { classify_buckets = new[] { new { name = "est", match_any = new[] { "金額" } } } } }, contentBlind: true);
                Assert.AreEqual(1, bkt.GetProperty("kept_units").GetInt32(), "classify_buckets with >=2-char keywords is allowed");

                // Still refused in content-blind mode: local-only internal predicates + anti-probing guards.
                Assert.ThrowsExactly<UnauthorizedAccessException>(() => Run(e, new { roots = new[] { d }, stages = new[] { new { name = "s", xlsx_sheet_any = new[] { "内訳" } } } }, contentBlind: true), "sheet names stay local-only");
                Assert.ThrowsExactly<UnauthorizedAccessException>(() => Run(e, new { roots = new[] { d }, stages = new[] { new { name = "f", xlsx_require_formulas = true } } }, contentBlind: true), "formula rules stay local-only");
                Assert.ThrowsExactly<UnauthorizedAccessException>(() => Run(e, new { roots = new[] { d }, stages = new[] { new { name = "t", require_non_empty_text = true } } }, contentBlind: true), "require_non_empty_text stays local-only");
                Assert.ThrowsExactly<UnauthorizedAccessException>(() => Run(e, new { roots = new[] { d }, stages = new[] { new { name = "p1", require_any = new[] { "金" } } } }, contentBlind: true), "1-char probing is refused");
                Assert.ThrowsExactly<UnauthorizedAccessException>(() => Run(e, new { roots = new[] { d }, classify_buckets = new[] { new { name = "p1", match_any = new[] { "a" } } } }, contentBlind: true), "1-char bucket probe is refused");
                Assert.ThrowsExactly<UnauthorizedAccessException>(() => Run(e, new { roots = new[] { d }, stages = new[] { new { name = "many", require_any = Enumerable.Range(0, PipelineEngine.MaxCloudKeywordsPerList + 1).Select(i => $"kw{i:00}").ToArray() } } }, contentBlind: true), ">MaxCloudKeywordsPerList keywords refused");
                // 26 keywords (e.g. multilingual topic search) are allowed in content-blind mode, including via top-level require_any!
                var k26 = Enumerable.Range(0, 25).Select(i => $"kw{i:00}").Concat(new[] { "金額" }).ToArray();
                var r26 = Run(e, new { roots = new[] { d }, require_any = k26 }, contentBlind: true);
                Assert.AreEqual(1, r26.GetProperty("kept_units").GetInt32(), "26 keywords via top-level require_any should work in content-blind mode");
                // Truly unknown top-level arguments are rejected (never silently dropped!)
                Assert.ThrowsExactly<ArgumentException>(() => Run(e, new { roots = new[] { d }, bogus_filter = "x" }, contentBlind: true));

                // Presets (including their own xlsx_sheet_any) + metadata + append_stages work for cloud models.
                SaveSheetsPreset(root);
                var preset = Run(e, new { preset = "sheets", roots = new[] { d } }, contentBlind: true);
                Assert.AreEqual(1, preset.GetProperty("kept_units").GetInt32(), "a preset's own content rules are allowed");
                var presetAppend = Run(e, new { preset = "sheets", roots = new[] { d }, append_stages = new[] { new { name = "kw", require_any = new[] { "金額" } } } }, contentBlind: true);
                Assert.AreEqual(1, presetAppend.GetProperty("kept_units").GetInt32(), "append_stages adds onto the preset");
                var meta = Run(e, new { roots = new[] { d }, stages = new[] { new { name = "big", min_size_bytes = 1 } } }, contentBlind: true);
                Assert.AreEqual(1, meta.GetProperty("kept_units").GetInt32(), "metadata stages are allowed");

                // Local models have no content-blind restriction (sheet rules and 1-char keywords both work).
                var local = Run(e, new { roots = new[] { d }, stages = new object[] { new { name = "s", xlsx_sheet_any = new[] { "内訳" } }, new { name = "p1", require_any = new[] { "金" } } } }, contentBlind: false);
                Assert.AreEqual(1, local.GetProperty("kept_units").GetInt32(), "a local model may use all content rules");
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void Pipeline_Refine_UsesCheckpointWithoutFiles_AndKeepsGuard()
        {
            string root = NewRoot("refine");
            try
            {
                string d = Path.Combine(root, "in");
                Directory.CreateDirectory(d);
                File.WriteAllText(Path.Combine(d, "small.txt"), "x");
                File.WriteAllText(Path.Combine(d, "large.txt"), new string('y', 5000));
                var e = NewEngine(root).Engine;
                var r = Run(e, new { preset = "dedup_and_batch_any", roots = new[] { d } });
                string runId = r.GetProperty("run_id").GetString();
                Directory.Delete(d, true);   // the refine must not need the files any more
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var r2 = Run(e, new { action = "refine", run_id = runId, stages = new[] { new { name = "big", min_size_bytes = 1000 } } });
                Assert.IsTrue(sw.ElapsedMilliseconds < 2000, "refine took " + sw.ElapsedMilliseconds + " ms");
                CollectionAssert.AreEquivalent(new[] { "large.txt" }, Names(r2));

                // Guarded cloud refines: 1-char probe and local-only predicates refused; max 5 refines per run_id.
                Assert.ThrowsExactly<UnauthorizedAccessException>(() => Run(e, new { action = "refine", run_id = runId, stages = new[] { new { name = "p", require_all = new[] { "y" } } } }, contentBlind: true));
                Assert.ThrowsExactly<UnauthorizedAccessException>(() => Run(e, new { action = "refine", run_id = runId, stages = new[] { new { name = "s", xlsx_sheet_any = new[] { "表紙" } } } }, contentBlind: true));
                for (int i = 0; i < PipelineEngine.MaxCloudRefinesPerRun; i++)
                {
                    var ok = Run(e, new { action = "refine", run_id = runId, stages = new[] { new { name = "sz", min_size_bytes = 100 + i } } }, contentBlind: true);
                    Assert.AreEqual(1, ok.GetProperty("kept_units").GetInt32());
                }
                Assert.ThrowsExactly<UnauthorizedAccessException>(() => Run(e, new { action = "refine", run_id = runId, stages = new[] { new { name = "cap", min_size_bytes = 500 } } }, contentBlind: true), "6th cloud refine is capped");
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void Pipeline_PrivateFolder_UnknownCondition_AndCheckpointPurge()
        {
            string root = NewRoot("priv");
            try
            {
                string d = Path.Combine(root, "in"), priv = Path.Combine(root, "in", "private");
                Directory.CreateDirectory(priv);
                File.WriteAllText(Path.Combine(d, "open.txt"), "o");
                File.WriteAllText(Path.Combine(priv, "secret.txt"), "s");
                var cfg = new LocalMcpConfig();
                cfg.PrivatePaths.Add(priv);
                var (e, storeDir) = NewEngine(root, cfg);
                var r = Run(e, new { preset = "dedup_and_batch_any", roots = new[] { d } });
                CollectionAssert.AreEquivalent(new[] { "open.txt" }, Names(r), "nothing from the private folder");
                Assert.ThrowsExactly<ArgumentException>(() => Run(e, new { roots = new[] { d }, stages = new[] { new { name = "future", unknown_future_predicate = 1000 } } }), "Unknown conditions are refused, not ignored");

                // A store opened with other private folders deletes the old checkpoints (their text may now be private).
                string runId = r.GetProperty("run_id").GetString();
                var guard2 = new LocalPathGuard(new LocalMcpConfig());
                var store2 = new PipelineCheckpointStore(storeDir, guard2.PrivatePaths);
                Assert.IsFalse(store2.TryLoad(runId, out _, out _, out _), "checkpoint purged after the private folders changed");
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        // plan_pipeline_output report_only → ✓ Execute writes the CSV → ↶ Undo recycles it.
        [TestMethod]
        public void Pipeline_ReportOnly_PlanExecuteUndo_AndConflicts()
        {
            string root = NewRoot("report");
            try
            {
                string d = Path.Combine(root, "in"), outDir = Path.Combine(root, "out");
                Directory.CreateDirectory(d); Directory.CreateDirectory(outDir);
                File.WriteAllText(Path.Combine(d, "図面A.txt"), "a");
                File.WriteAllText(Path.Combine(d, "=SUM(1).txt"), "bb");   // a name Excel would read as a formula
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                var (e, _) = NewEngine(root, cfg);
                var r = Run(e, new { preset = "dedup_and_batch_any", roots = new[] { d } });
                string runId = r.GetProperty("run_id").GetString();
                using (var planner = new LocalOperationPlanner(cfg, guard, null) { ProfileSource = () => new OrganizationProfile() })
                {
                    var args = JsonDocument.Parse(JsonSerializer.Serialize(new { run_id = runId, output_mode = "report_only", destination_dir = outDir, output_stem = "テスト" })).RootElement;
                    var plan = e.PlanOutput(args, planner);
                    Assert.IsTrue(plan.CanExecute, string.Join("; ", plan.BlockedReasons.Concat(plan.Items.Select(i => i.Reason ?? ""))));
                    Assert.AreEqual("pipeline_report", plan.OperationType);
                    string csv = Path.Combine(outDir, "テスト_index.csv");
                    Assert.IsFalse(File.Exists(csv), "nothing is written before Execute");

                    var exec = new LocalOperationExecutor(cfg, guard, null, Path.Combine(root, "audit.jsonl"));
                    Assert.IsTrue(planner.TryTakePlan(plan.PlanId, plan.ConfirmToken, out var taken, out _));
                    var res = exec.Execute(taken, null, System.Threading.CancellationToken.None);
                    Assert.IsTrue(res.Ok, string.Join("; ", res.Errors));
                    byte[] bytes = File.ReadAllBytes(csv);
                    CollectionAssert.AreEqual(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3).ToArray(), "UTF-8 BOM for Excel");
                    string text = System.Text.Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
                    StringAssert.StartsWith(text, "index,file_name,path,unit,size_bytes");
                    StringAssert.Contains(text, "\"図面A.txt\"");
                    StringAssert.Contains(text, "\"'=SUM(1).txt\"", "a formula-like name is defused");
                    Assert.AreEqual(3, text.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries).Length, "header + 2 rows");

                    // Same name again: blocked without rename, "(2)" with rename.
                    var again = e.PlanOutput(args, planner);
                    Assert.IsFalse(again.CanExecute, "never overwrites");
                    var renamed = e.PlanOutput(JsonDocument.Parse(JsonSerializer.Serialize(new { run_id = runId, destination_dir = outDir, output_stem = "テスト", conflict_mode = "rename" })).RootElement, planner);
                    Assert.IsTrue(renamed.CanExecute);
                    StringAssert.EndsWith(renamed.Items[0].Destination, "テスト_index (2).csv");

                    var undo = exec.UndoOperation(res.OpId, false, null, System.Threading.CancellationToken.None);
                    Assert.IsTrue(undo.Ok, undo.Summary + " " + string.Join("; ", undo.Errors));
                    Assert.IsFalse(File.Exists(csv), "Undo sent the CSV to the Recycle Bin");
                    Assert.IsTrue(File.Exists(Path.Combine(d, "図面A.txt")), "source files untouched");
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        // split_batches — divmod sizes, copy and move plans, batch CSV, Execute and Undo.
        [TestMethod]
        public void Pipeline_SplitBatches_Sizes()
        {
            CollectionAssert.AreEqual(new[] { 75, 75, 74, 74 }, PipelineEngine.BatchSizes(298, 4), "same split's baseline");
            CollectionAssert.AreEqual(new[] { 3, 3, 2, 2 }, PipelineEngine.BatchSizes(10, 4));
            CollectionAssert.AreEqual(new[] { 3, 2 }, PipelineEngine.BatchSizes(5, 2));
        }

        private static (LocalPlan Plan, LocalOperationPlanner Planner) PlanSplit(PipelineEngine e, LocalMcpConfig cfg, string runId, string outDir, int n, string op)
        {
            var planner = new LocalOperationPlanner(cfg, new LocalPathGuard(cfg), null) { ProfileSource = () => new OrganizationProfile() };
            var args = JsonDocument.Parse(JsonSerializer.Serialize(new { run_id = runId, output_mode = "split_batches", destination_dir = outDir, output_stem = "set", split_batches = n, operation = op })).RootElement;
            return (e.PlanOutput(args, planner), planner);
        }

        [TestMethod]
        public void Pipeline_SplitBatches_Copy_ExecuteUndo()
        {
            string root = NewRoot("batchcopy");
            try
            {
                string d = Path.Combine(root, "in"), outDir = Path.Combine(root, "out");
                Directory.CreateDirectory(d); Directory.CreateDirectory(outDir);
                for (int i = 0; i < 10; i++) File.WriteAllText(Path.Combine(d, $"f{i:00}.txt"), new string('x', i + 1));
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                var (e, _) = NewEngine(root, cfg);
                string runId = Run(e, new { preset = "dedup_and_batch_any", roots = new[] { d } }).GetProperty("run_id").GetString();
                var (plan, planner) = PlanSplit(e, cfg, runId, outDir, 4, "copy");
                using (planner)
                {
                    Assert.IsTrue(plan.CanExecute, string.Join("; ", plan.BlockedReasons.Concat(plan.Items.Where(i => i.Status != "ok").Select(i => i.Reason ?? ""))));
                    Assert.AreEqual("copy", plan.OperationType);
                    Assert.AreEqual(11, plan.ActionableCount, "10 files + the CSV");
                    var exec = new LocalOperationExecutor(cfg, guard, null, Path.Combine(root, "audit.jsonl"));
                    Assert.IsTrue(planner.TryTakePlan(plan.PlanId, plan.ConfirmToken, out var taken, out _));
                    var res = exec.Execute(taken, null, System.Threading.CancellationToken.None);
                    Assert.IsTrue(res.Ok, string.Join("; ", res.Errors));
                    var counts = Enumerable.Range(1, 4).Select(k => Directory.GetFiles(Path.Combine(outDir, $"set_batch_{k}_of_4")).Length).ToArray();
                    CollectionAssert.AreEqual(new[] { 3, 3, 2, 2 }, counts);
                    string csv = Path.Combine(outDir, "set_batches_index.csv");
                    var lines = File.ReadAllLines(csv, System.Text.Encoding.UTF8);
                    Assert.AreEqual(11, lines.Length, "header + 10 rows");
                    StringAssert.StartsWith(lines[0].TrimStart('\uFEFF'), "batch,batch_index,file_name,source_path,destination_path");
                    Assert.AreEqual(10, Directory.GetFiles(d).Length, "copy keeps the sources");

                    var undo = exec.UndoOperation(res.OpId, false, null, System.Threading.CancellationToken.None);
                    Assert.IsTrue(undo.Ok, undo.Summary + " " + string.Join("; ", undo.Errors));
                    Assert.IsFalse(File.Exists(csv), "CSV recycled");
                    Assert.AreEqual(0, Directory.GetDirectories(outDir).Length, "batch folders removed");
                    Assert.AreEqual(10, Directory.GetFiles(d).Length);
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void Pipeline_SplitBatches_Move_UndoReturnsFiles_RecyclesCsv_AndLimits()
        {
            string root = NewRoot("batchmove");
            try
            {
                string d = Path.Combine(root, "in"), outDir = Path.Combine(root, "out");
                Directory.CreateDirectory(d); Directory.CreateDirectory(outDir);
                for (int i = 0; i < 5; i++) File.WriteAllText(Path.Combine(d, $"m{i}.txt"), new string('y', i + 1));
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                var (e, storeDir) = NewEngine(root, cfg);
                string runId = Run(e, new { preset = "dedup_and_batch_any", roots = new[] { d } }).GetProperty("run_id").GetString();

                Assert.ThrowsExactly<ArgumentException>(() => PlanSplit(e, cfg, runId, outDir, 1, "copy"), "at least 2 batches");
                Assert.ThrowsExactly<ArgumentException>(() => PlanSplit(e, cfg, runId, outDir, 6, "copy"), "not more batches than files");

                var (plan, planner) = PlanSplit(e, cfg, runId, outDir, 2, "move");
                using (planner)
                {
                    Assert.IsTrue(plan.CanExecute, string.Join("; ", plan.BlockedReasons.Concat(plan.Items.Where(i => i.Status != "ok").Select(i => i.Reason ?? ""))));
                    Assert.AreEqual("move", plan.OperationType);
                    var exec = new LocalOperationExecutor(cfg, guard, null, Path.Combine(root, "audit.jsonl"));
                    Assert.IsTrue(planner.TryTakePlan(plan.PlanId, plan.ConfirmToken, out var taken, out _));
                    var res = exec.Execute(taken, null, System.Threading.CancellationToken.None);
                    Assert.IsTrue(res.Ok, string.Join("; ", res.Errors));
                    Assert.AreEqual(0, Directory.GetFiles(d).Length, "moved out");
                    CollectionAssert.AreEqual(new[] { 3, 2 }, new[] { 1, 2 }.Select(k => Directory.GetFiles(Path.Combine(outDir, $"set_batch_{k}_of_2")).Length).ToArray());
                    string csv = Path.Combine(outDir, "set_batches_index.csv");
                    Assert.IsTrue(File.Exists(csv));

                    var undo = exec.UndoOperation(res.OpId, false, null, System.Threading.CancellationToken.None);
                    Assert.IsTrue(undo.Ok, undo.Summary + " " + string.Join("; ", undo.Errors));
                    Assert.AreEqual(5, Directory.GetFiles(d).Length, "files are back");
                    Assert.IsFalse(File.Exists(csv), "the CSV is gone from the output folder");
                    string staged = Path.Combine(storeDir, "staged");
                    Assert.AreEqual(0, Directory.Exists(staged) ? Directory.GetFiles(staged).Length : 0, "the CSV is recycled, not moved back to its staging folder");
                    Assert.AreEqual(0, Directory.GetDirectories(outDir).Length);
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        // "Save as pipeline" stores the run's (refined) spec as a user preset; the server accepts it only
        // with the UI's confirm secret and does not list it as a tool.
        [TestMethod]
        public void Pipeline_SaveFromRun_AddsUserPreset_WithRefinedStages()
        {
            string root = NewRoot("save");
            try
            {
                string d = Path.Combine(root, "in");
                Directory.CreateDirectory(d);
                File.WriteAllText(Path.Combine(d, "a.txt"), new string('a', 3000));
                var e = NewEngine(root).Engine;
                string runId = Run(e, new { preset = "dedup_and_batch_any", roots = new[] { d } }).GetProperty("run_id").GetString();
                Run(e, new { action = "refine", run_id = runId, stages = new[] { new { name = "big", label = "≥ 1 KB", min_size_bytes = 1024 } } });
                var saved = JsonDocument.Parse(JsonSerializer.Serialize(e.SaveFromRun(runId, "my_big_files"))).RootElement;
                Assert.AreEqual("my_big_files", saved.GetProperty("name").GetString());
                var list = Run(e, new { action = "list" }).GetProperty("presets").EnumerateArray().ToList();
                var mine = list.Single(p => p.GetProperty("name").GetString() == "my_big_files");
                Assert.IsFalse(mine.GetProperty("builtin").GetBoolean());
                var r = Run(e, new { preset = "my_big_files", roots = new[] { d } });
                Assert.AreEqual("big", r.GetProperty("funnel").EnumerateArray().Last().GetProperty("stage").GetString(), "the refined stage was saved");
                Assert.ThrowsExactly<ArgumentException>(() => e.SaveFromRun(runId, "photos_clean"), "built-in names are refused");
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public async System.Threading.Tasks.Task Pipeline_SavePipeline_ServerRefusesWithoutSecret_AndIsNotListed()
        {
            string root = NewRoot("savesrv");
            try
            {
                using (var server = new LocalMcpServer(new LocalMcpServerOptions
                {
                    ConfigPath = Path.Combine(root, "cfg.json"), IndexDbPath = Path.Combine(root, "idx.db"),
                    DisableAutoScan = true, DisableWatchers = true, ConfirmSecret = "s3cret-for-test",
                }))
                {
                    await server.HandleLineAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}");
                    string list = await server.HandleLineAsync("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\",\"params\":{}}");
                    StringAssert.Contains(list, "\"run_pipeline\"");
                    Assert.IsFalse(list.Contains("\"save_pipeline\""), "save_pipeline is not offered to the model");
                    foreach (string token in new[] { null, "wrong" })
                    {
                        string call = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 3, method = "tools/call", @params = new { name = "save_pipeline", arguments = new { run_id = "pipe_x", name = "n", confirm_token = token } } });
                        string resp = await server.HandleLineAsync(call);
                        var res = JsonDocument.Parse(resp).RootElement.GetProperty("result");
                        Assert.IsTrue(res.GetProperty("isError").GetBoolean(), "refused with token " + (token ?? "(none)") + ": " + resp);
                        StringAssert.Contains(res.GetProperty("content")[0].GetProperty("text").GetString(), "画面のボタン", "refused by the secret check, not by the unknown run");
                    }
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void Pipeline_Dedup_PartialHashSkipsFullHashOnUniqueHead_AndDetectsMidFileDiff()
        {
            string root = NewRoot("dedupfast");
            try
            {
                string d = Path.Combine(root, "in");
                Directory.CreateDirectory(d);
                const int sz = 200 * 1024;   // > 128 KB so partial hash != whole file
                byte[] a = new byte[sz], b = new byte[sz];
                for (int i = 0; i < sz; i++) { a[i] = 0x11; b[i] = 0x22; }
                File.WriteAllBytes(Path.Combine(d, "head_a.bin"), a);
                File.WriteAllBytes(Path.Combine(d, "head_b.bin"), b);

                int fullCalls = 0;
                PipelineEngine.OnFullHashForTest = _ => System.Threading.Interlocked.Increment(ref fullCalls);
                try
                {
                    var r1 = Run(NewEngine(root).Engine, new { preset = "dedup_and_batch_any", roots = new[] { d } });
                    Assert.AreEqual(2, r1.GetProperty("unique_files").GetInt32());
                    Assert.AreEqual(0, fullCalls, "unique partial hashes must never trigger full SHA-256 reads");

                    // Now add two files with identical first+last 64 KB but different middle byte, plus one exact copy.
                    byte[] m1 = new byte[sz], m2 = new byte[sz];
                    for (int i = 0; i < sz; i++) { m1[i] = 0x55; m2[i] = 0x55; }
                    m2[100 * 1024] = 0x99;
                    File.WriteAllBytes(Path.Combine(d, "mid_1.bin"), m1);
                    File.WriteAllBytes(Path.Combine(d, "mid_1 - Copy.bin"), m1);
                    File.WriteAllBytes(Path.Combine(d, "mid_2.bin"), m2);

                    fullCalls = 0;
                    var r2 = Run(NewEngine(root).Engine, new { preset = "dedup_and_batch_any", roots = new[] { d } });
                    Assert.AreEqual(3, fullCalls, "only the 3 colliding partial-hash files should be full-hashed (not head_a/head_b)");
                    Assert.AreEqual(4, r2.GetProperty("unique_files").GetInt32());
                    Assert.AreEqual(1, r2.GetProperty("dedup_skipped").GetInt32());
                    CollectionAssert.AreEquivalent(new[] { "head_a.bin", "head_b.bin", "mid_1.bin", "mid_2.bin" }, Names(r2));
                }
                finally { PipelineEngine.OnFullHashForTest = null; }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void Pipeline_Discover_IndexedRootWithZeroMatches_DoesNotFallbackToWalk()
        {
            string root = NewRoot("idxzero");
            try
            {
                string indexedDir = Path.Combine(root, "indexed");
                string unindexedDir = Path.Combine(root, "unindexed");
                Directory.CreateDirectory(indexedDir);
                Directory.CreateDirectory(unindexedDir);
                File.WriteAllText(Path.Combine(indexedDir, "note.txt"), "hello");
                File.WriteAllText(Path.Combine(unindexedDir, "live.pdf"), "pdf");

                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var idx = new LocalIndexService(Path.Combine(root, "idx.db"), cfg, guard))
                {
                    idx.ScanRootsAsync(new[] { indexedDir }, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                    Assert.IsTrue(idx.IsRootIndexed(indexedDir), "scanned folder should be recognized as indexed");
                    Assert.IsFalse(idx.IsRootIndexed(unindexedDir), "unscanned folder should not be marked indexed");

                    // Drop a new PDF on disk WITHOUT updating the index: an indexed 0-match query must NOT fall back to Walk.
                    File.WriteAllText(Path.Combine(indexedDir, "unindexed_sneaky.pdf"), "pdf");
                    var engine = new PipelineEngine(guard, idx, new LocalAnalysisService(cfg, guard, idx),
                        new PipelineCheckpointStore(Path.Combine(root, "_store"), guard.PrivatePaths),
                        new PipelinePresetStore(Path.Combine(root, "_presets.json")));

                    var rIndexed = Run(engine, new { roots = new[] { indexedDir }, spec = new { source = new { types = new[] { "PDF" } } } });
                    Assert.AreEqual(0, rIndexed.GetProperty("source_files_total").GetInt32(), "indexed root with 0 hits must not walk disk");

                    var rUnindexed = Run(engine, new { roots = new[] { unindexedDir }, spec = new { source = new { types = new[] { "PDF" } } } });
                    Assert.AreEqual(1, rUnindexed.GetProperty("source_files_total").GetInt32(), "unindexed root falls back to Walk");
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void Pipeline_Walk_RelativeDateBounds_WorkWithoutIndex()
        {
            string root = NewRoot("reldate");
            try
            {
                string d = Path.Combine(root, "in");
                Directory.CreateDirectory(d);
                string recent = Path.Combine(d, "recent.txt");
                string old = Path.Combine(d, "old.txt");
                File.WriteAllText(recent, "new");
                File.WriteAllText(old, "old");
                File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddYears(-3));

                var e = NewEngine(root).Engine;
                var r7 = Run(e, new { roots = new[] { d }, spec = new { source = new { from_date = "last_7_days" } } });
                CollectionAssert.AreEquivalent(new[] { "recent.txt" }, Names(r7));
                var rYr = Run(e, new { roots = new[] { d }, spec = new { source = new { from_date = "this_year" } } });
                CollectionAssert.AreEquivalent(new[] { "recent.txt" }, Names(rYr));
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void Pipeline_Excel_EncryptedOleContainer_ReportsEncryptedError()
        {
            string root = NewRoot("encxlsx");
            try
            {
                string d = Path.Combine(root, "books");
                Directory.CreateDirectory(d);
                Xlsx(Path.Combine(d, "ok.xlsx"), "内訳");
                // OLE Compound File magic header (password-protected .xlsx)
                File.WriteAllBytes(Path.Combine(d, "locked.xlsx"), new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0, 0, 0 });

                SaveSheetsPreset(root);
                var r = Run(NewEngine(root).Engine, new { preset = "sheets", roots = new[] { d } });
                Assert.AreEqual(1, r.GetProperty("read_errors").GetInt32());
                Assert.AreEqual(1, r.GetProperty("kept_units").GetInt32());
                var dropped = r.GetProperty("sample_dropped").EnumerateArray().Single(x => x.GetProperty("name").GetString() == "locked.xlsx");
                Assert.AreEqual("read_error", dropped.GetProperty("drop_stage").GetString());
                Assert.AreEqual("encrypted", dropped.GetProperty("drop_reason").GetString());
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void Pipeline_CheckpointStore_PurgesWhenMarkerMissing()
        {
            string root = NewRoot("marker");
            try
            {
                string d = Path.Combine(root, "in");
                Directory.CreateDirectory(d);
                File.WriteAllText(Path.Combine(d, "a.txt"), "hello");
                var (e, storeDir) = NewEngine(root);
                string runId = Run(e, new { preset = "dedup_and_batch_any", roots = new[] { d } }).GetProperty("run_id").GetString();
                File.Delete(Path.Combine(storeDir, "private_paths.sha256"));
                var store2 = new PipelineCheckpointStore(storeDir, new LocalPathGuard(new LocalMcpConfig()).PrivatePaths);
                Assert.IsFalse(store2.TryLoad(runId, out _, out _, out _), "missing marker must purge pre-existing checkpoints");
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        private static void WriteZip(string path, params (string Entry, string Content)[] entries)
        {
            using (var fs = File.Create(path))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                foreach (var (name, content) in entries)
                {
                    var e = zip.CreateEntry(name, CompressionLevel.Fastest);
                    using (var sw = new StreamWriter(e.Open(), new UTF8Encoding(false))) sw.Write(content);
                }
            }
        }

        // .docx tables+text, .pptx slides+text, .odt/.ods + encrypted detection + zip-bomb XML cap refused.
        [TestMethod]
        public void Pipeline_Office_DocxPptxOdtOds_AndZipBombRefused()
        {
            string root = NewRoot("office21");
            try
            {
                string d = Path.Combine(root, "docs");
                Directory.CreateDirectory(d);

                // .docx with 2 tables and header text
                WriteZip(Path.Combine(d, "spec.docx"),
                    ("word/document.xml",
                     "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                     "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>" +
                     "<w:p><w:r><w:t>構造計算書</w:t></w:r></w:p>" +
                     "<w:tbl><w:tr><w:tc><w:p><w:r><w:t>表1</w:t></w:r></w:p></w:tc></w:tr></w:tbl>" +
                     "<w:tbl><w:tr><w:tc><w:p><w:r><w:t>表2</w:t></w:r></w:p></w:tc></w:tr></w:tbl>" +
                     "</w:body></w:document>"),
                    ("word/header1.xml",
                     "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                     "<w:hdr xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:p><w:r><w:t>青葉プロジェクト</w:t></w:r></w:p></w:hdr>"));

                // .pptx with 3 slides
                WriteZip(Path.Combine(d, "deck.pptx"),
                    ("ppt/slides/slide1.xml", "<p:sld xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"><a:p><a:r><a:t>表紙</a:t></a:r></a:p></p:sld>"),
                    ("ppt/slides/slide2.xml", "<p:sld xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"><a:p><a:r><a:t>工程表</a:t></a:r></a:p></p:sld>"),
                    ("ppt/slides/slide3.xml", "<p:sld xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"><a:p><a:r><a:t>まとめ</a:t></a:r></a:p></p:sld>"));

                // .odt with 1 table
                WriteZip(Path.Combine(d, "memo.odt"),
                    ("content.xml",
                     "<office:document-content xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" " +
                     "xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\">" +
                     "<office:body><office:text><text:p>特記仕様書</text:p><table:table><table:table-row><table:table-cell><text:p>A1</text:p></table:table-cell></table:table-row></table:table></office:text></office:body></office:document-content>"));

                // .ods with 2 sheets (one matching the saved filter + formula)
                WriteZip(Path.Combine(d, "calc.ods"),
                    ("content.xml",
                     "<office:document-content xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" " +
                     "xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\">" +
                     "<office:body><office:spreadsheet>" +
                     "<table:table table:name=\"内訳書\"><table:table-row><table:table-cell table:formula=\"of:=SUM([.A1:.A2])\"><text:p>合計金額</text:p></table:table-cell></table:table-row></table:table>" +
                     "<table:table table:name=\"メモ\"><table:table-row><table:table-cell><text:p>備考</text:p></table:table-cell></table:table-row></table:table>" +
                     "</office:spreadsheet></office:body></office:document-content>"));

                // Encrypted OLE .docx + encrypted .odt
                File.WriteAllBytes(Path.Combine(d, "enc.docx"), new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0 });
                WriteZip(Path.Combine(d, "enc.odt"),
                    ("META-INF/manifest.xml", "<manifest:manifest xmlns:manifest=\"urn:oasis:names:tc:opendocument:xmlns:manifest:1.0\"><manifest:encryption-data /></manifest:manifest>"),
                    ("content.xml", "encrypted-bytes"));

                // Zip-bomb-sized content.xml (> 32 MB uncompressed, tiny on disk)
                string bombXml = "<office:document-content xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\"><text:p>"
                    + new string('a', (int)OfficeDocPipelineAdapter.MaxXmlEntryBytes + 1024) + "</text:p></office:document-content>";
                WriteZip(Path.Combine(d, "bomb.odt"), ("content.xml", bombXml));

                var e = NewEngine(root).Engine;

                // Structural counts work even in contentBlind mode
                var rTbl = Run(e, new { roots = new[] { d }, stages = new[] { new { name = "tbl", docx_min_tables = 2 } } }, contentBlind: true);
                CollectionAssert.AreEquivalent(new[] { "spec.docx" }, Names(rTbl));
                Assert.AreEqual(3, rTbl.GetProperty("read_errors").GetInt32(), "enc.docx + enc.odt + bomb.odt");
                var dropped = rTbl.GetProperty("sample_dropped").EnumerateArray().ToDictionary(x => x.GetProperty("name").GetString(), x => x.GetProperty("drop_reason").GetString());
                Assert.AreEqual("encrypted", dropped["enc.docx"]);
                Assert.AreEqual("encrypted", dropped["enc.odt"]);
                Assert.AreEqual("xml_too_large", dropped["bomb.odt"], "zip-bomb content.xml must be refused cleanly");

                var rSlide = Run(e, new { roots = new[] { d }, stages = new object[] { new { name = "sl", pptx_min_slides = 3 }, new { name = "kw", require_any = new[] { "工程表" } } } }, contentBlind: true);
                CollectionAssert.AreEquivalent(new[] { "deck.pptx" }, Names(rSlide));

                var rHeader = Run(e, new { roots = new[] { d }, stages = new[] { new { name = "h", require_any = new[] { "青葉" } } } }, contentBlind: true);
                CollectionAssert.AreEquivalent(new[] { "spec.docx" }, Names(rHeader), "header text in .docx is searchable");

                var rOdt = Run(e, new { roots = new[] { d }, stages = new[] { new { name = "k", require_any = new[] { "特記仕様書" } } } }, contentBlind: true);
                CollectionAssert.AreEquivalent(new[] { "memo.odt" }, Names(rOdt));

                // .ods works with a saved filter in both file and sheet modes (plus formula detection)
                SaveSheetsPreset(root);
                var rOds = Run(e, new { preset = "sheets", roots = new[] { d }, spec = new { unit = "sheet" } }, contentBlind: true);
                Assert.AreEqual(2, rOds.GetProperty("total_units").GetInt32());
                Assert.AreEqual(1, rOds.GetProperty("kept_units").GetInt32());
                CollectionAssert.AreEquivalent(new[] { "calc.ods" }, Names(rOds));
                var rForm = Run(e, new { roots = new[] { d }, stages = new[] { new { name = "f", xlsx_require_formulas = true } } }, contentBlind: false);
                CollectionAssert.AreEquivalent(new[] { "calc.ods" }, Names(rForm));
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        // DXF adapter ($DWGCODEPAGE ANSI_932 CP932 layers, ENTITIES count, TEXT/MTEXT + \U+XXXX).
        [TestMethod]
        public void Pipeline_Dxf_Cp932LayerEntitiesText_AndCloudGuard()
        {
            string root = NewRoot("dxf22");
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                var cp932 = Encoding.GetEncoding(932);
                string d = Path.Combine(root, "cad");
                Directory.CreateDirectory(d);

                string cp932Dxf = string.Join("\r\n", new[]
                {
                    "0", "SECTION", "2", "HEADER",
                    "9", "$DWGCODEPAGE", "3", "ANSI_932",
                    "0", "ENDSEC",
                    "0", "SECTION", "2", "TABLES",
                    "0", "TABLE", "2", "LAYER",
                    "0", "LAYER", "2", "構造_梁伏",
                    "0", "ENDTAB",
                    "0", "ENDSEC",
                    "0", "SECTION", "2", "ENTITIES",
                    "0", "LINE", "8", "構造_梁伏",
                    "0", "TEXT", "8", "構造_梁伏", "1", "2階梁伏図",
                    "0", "MTEXT", "8", "柱芯", "1", @"{\A1;\fMS Gothic;\U+67F1}C1\P梁G1",
                    "0", "ENDSEC",
                    "0", "EOF",
                });
                File.WriteAllBytes(Path.Combine(d, "frame_cp932.dxf"), cp932.GetBytes(cp932Dxf));

                string utf8Dxf = string.Join("\n", new[]
                {
                    "0", "SECTION", "2", "ENTITIES",
                    "0", "TEXT", "8", "家具", "1", "デスク配置",
                    "0", "ENDSEC", "0", "EOF",
                });
                File.WriteAllText(Path.Combine(d, "furniture_utf8.dxf"), utf8Dxf, new UTF8Encoding(false));
                File.WriteAllBytes(Path.Combine(d, "bin.dxf"), Encoding.ASCII.GetBytes("AutoCAD Binary DXF\r\n\x1a\0binarydata"));

                var e = NewEngine(root).Engine;

                // CP932 layer filter (local)
                var rLayer = Run(e, new { roots = new[] { d }, stages = new[] { new { name = "ly", dxf_layer_any = new[] { "梁伏" } } } }, contentBlind: false);
                CollectionAssert.AreEquivalent(new[] { "frame_cp932.dxf" }, Names(rLayer));
                Assert.AreEqual(1, rLayer.GetProperty("read_errors").GetInt32());
                var dropped = rLayer.GetProperty("sample_dropped").EnumerateArray().Single(x => x.GetProperty("name").GetString() == "bin.dxf");
                Assert.AreEqual("binary_dxf", dropped.GetProperty("drop_reason").GetString());

                // Entity count (allowed in contentBlind) + \U+67F1 (柱) decoded in MTEXT
                var rEnt = Run(e, new { roots = new[] { d }, stages = new object[] { new { name = "ent", dxf_min_entities = 3 }, new { name = "kw", require_any = new[] { "柱C1" } } } }, contentBlind: true);
                CollectionAssert.AreEquivalent(new[] { "frame_cp932.dxf" }, Names(rEnt));

                // dxf_layer_any stays local-only in contentBlind mode
                Assert.ThrowsExactly<UnauthorizedAccessException>(() =>
                    Run(e, new { roots = new[] { d }, stages = new[] { new { name = "ly", dxf_layer_any = new[] { "梁伏" } } } }, contentBlind: true));
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        // Text/code adapter (CP932, BOM-less UTF-16LE, imports, binary check, secrets NEVER enter checkpoints).
        [TestMethod]
        public void Pipeline_TextCode_EncodingsImports_AndSecretsNeverEnterCheckpoint()
        {
            string root = NewRoot("text23");
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                var cp932 = Encoding.GetEncoding(932);
                string d = Path.Combine(root, "src");
                Directory.CreateDirectory(d);

                File.WriteAllBytes(Path.Combine(d, "cp932_note.txt"), cp932.GetBytes("青葉 構造メモ\r\n確認済み"));
                File.WriteAllBytes(Path.Combine(d, "u16_bomless.txt"), new UnicodeEncoding(false, false).GetBytes("Hello UTF16LE document text"));
                File.WriteAllText(Path.Combine(d, "analyzer.py"), "import numpy as np\nfrom pathlib import Path\nprint('青葉')\n", new UTF8Encoding(false));
                const string fakeSecret = "sk-1234567890abcdef1234567890abcdef";
                File.WriteAllText(Path.Combine(d, "leak.py"), $"API_KEY = \"{fakeSecret}\"\nprint('青葉')\n", new UTF8Encoding(false));
                const string secretCfgMarker = "SECRET_CONFIG_MARKER_XYZ_9876";
                File.WriteAllText(Path.Combine(d, "local_mcp_config.json"), $"{{\"note\":\"{secretCfgMarker}\"}}", new UTF8Encoding(false));
                File.WriteAllBytes(Path.Combine(d, "fake_bin.txt"), new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0, 0, 0, 0, 1, 2, 3, 4 });

                var (e, storeDir) = NewEngine(root);
                var rAll = Run(e, new { roots = new[] { d } }, contentBlind: false);
                string runId = rAll.GetProperty("run_id").GetString();
                CollectionAssert.AreEquivalent(new[] { "cp932_note.txt", "u16_bomless.txt", "analyzer.py" }, Names(rAll));
                Assert.AreEqual(3, rAll.GetProperty("read_errors").GetInt32(), "leak.py + local_mcp_config.json + fake_bin.txt");
                var dropped = rAll.GetProperty("sample_dropped").EnumerateArray().ToDictionary(x => x.GetProperty("name").GetString(), x => x.GetProperty("drop_reason").GetString());
                Assert.AreEqual("secret_skipped", dropped["leak.py"]);
                Assert.AreEqual("secret_skipped", dropped["local_mcp_config.json"]);
                Assert.AreEqual("binary_file", dropped["fake_bin.txt"]);

                // Verify ZERO secret bytes entered the checkpoint SQLite file on disk!
                string sqlitePath = Path.Combine(storeDir, runId + ".sqlite");
                byte[] dbBytes = File.ReadAllBytes(sqlitePath);
                string dbAscii = Encoding.UTF8.GetString(dbBytes);
                Assert.IsFalse(dbAscii.Contains(fakeSecret), "secret content must never be stored in checkpoint DB");
                Assert.IsFalse(dbAscii.Contains(secretCfgMarker), "secret-filename content must never be stored in checkpoint DB");

                // CP932 + BOM-less UTF-16LE + code_import_any work cleanly
                var rCp = Run(e, new { action = "refine", run_id = runId, stages = new[] { new { name = "kw", require_any = new[] { "青葉" } } } }, contentBlind: true);
                CollectionAssert.AreEquivalent(new[] { "cp932_note.txt", "analyzer.py" }, Names(rCp));
                var rU16 = Run(e, new { action = "refine", run_id = runId, stages = new[] { new { name = "u16", require_any = new[] { "UTF16LE" } } } }, contentBlind: true);
                CollectionAssert.AreEquivalent(new[] { "u16_bomless.txt" }, Names(rU16));
                var rImp = Run(e, new { action = "refine", run_id = runId, stages = new[] { new { name = "imp", code_import_any = new[] { "numpy" } } } }, contentBlind: false);
                CollectionAssert.AreEquivalent(new[] { "analyzer.py" }, Names(rImp));

                // code_import_any stays local-only in contentBlind mode
                Assert.ThrowsExactly<UnauthorizedAccessException>(() =>
                    Run(e, new { action = "refine", run_id = runId, stages = new[] { new { name = "imp", code_import_any = new[] { "numpy" } } } }, contentBlind: true));
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        // Code scan P1: when dropped units keep only part of their text, a refine that changes stages is refused
        // (it could silently miss matches); a bucket-only refine still works.
        [TestMethod]
        public void Refine_RefusesStageChangesWhenDroppedTextWasCut()
        {
            string root = NewRoot("p1cap");
            try
            {
                string d = Path.Combine(root, "docs");
                Directory.CreateDirectory(d);
                for (int i = 0; i < 520; i++)
                    File.WriteAllText(Path.Combine(d, $"note_{i:D3}.txt"), i == 0 ? "目印A があります" : $"ふつうの文書 {i}", new UTF8Encoding(false));
                // A long dropped file whose late text holds another keyword: its stored text gets cut to 16k chars.
                File.WriteAllText(Path.Combine(d, "long.txt"), new string('あ', 20000) + " 目印B", new UTF8Encoding(false));

                var (e, storeDir) = NewEngine(root);
                var r = Run(e, new { roots = new[] { d }, stages = new[] { new { name = "kw", require_any = new[] { "目印A" } } }, time_budget_sec = 120 });
                string runId = r.GetProperty("run_id").GetString();
                CollectionAssert.AreEquivalent(new[] { "note_000.txt" }, Names(r));

                var ex = Assert.ThrowsExactly<ArgumentException>(() =>
                    Run(e, new { action = "refine", run_id = runId, stages = new[] { new { name = "kw", require_any = new[] { "目印B" } } } }));
                StringAssert.Contains(ex.Message, "run");

                var ok = Run(e, new { action = "refine", run_id = runId, classify_buckets = new[] { new { name = "A", match_any = new[] { "目印A" } } } });
                CollectionAssert.AreEquivalent(new[] { "note_000.txt" }, Names(ok));
                e.Dispose();
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        // Code scan P5: Windows reserved device names never become bucket / output folder names.
        [TestMethod]
        public void SafeStem_RenamesReservedDeviceNames()
        {
            Assert.AreEqual("_CON", PipelineEngine.SafeStem("CON"));
            Assert.AreEqual("_nul", PipelineEngine.SafeStem("nul"));
            Assert.AreEqual("_COM1", PipelineEngine.SafeStem("COM1"));
            Assert.AreEqual("_LPT9.txt", PipelineEngine.SafeStem("LPT9.txt"));
            Assert.AreEqual("CONTRACT", PipelineEngine.SafeStem("CONTRACT"));
            Assert.AreEqual("N1_N2", PipelineEngine.SafeStem("N1/N2"));
            Assert.AreEqual("pipeline", PipelineEngine.SafeStem(".."));
        }

        [TestMethod]
        public void StagesSignature_KeywordsOnlyIgnoresSizeStages()
        {
            var a = new PipelineSpec { Stages = new List<PipelineStage> { new PipelineStage { Name = "kw", RequireAny = new List<string> { "x" } } } };
            var b = new PipelineSpec { Stages = new List<PipelineStage> { new PipelineStage { Name = "kw", RequireAny = new List<string> { "x" }, MinSizeBytes = 10 } } };
            var c = new PipelineSpec { Stages = new List<PipelineStage> { new PipelineStage { Name = "kw", RequireAny = new List<string> { "y" } } } };
            Assert.AreEqual(PipelineEngine.StagesSignature(a, true), PipelineEngine.StagesSignature(b, true));
            Assert.AreNotEqual(PipelineEngine.StagesSignature(a, true), PipelineEngine.StagesSignature(c, true));
            Assert.AreNotEqual(PipelineEngine.StagesSignature(a, false), PipelineEngine.StagesSignature(b, false));
        }

        private static void WriteTestDrawingPdf(string path)
        {
            var builder = new PdfDocumentBuilder();
            var font = builder.AddStandard14Font(Standard14Font.Helvetica);

            // Page 1: A3+ landscape (1191 x 842 pt) with text + 50 vector lines
            var p1 = builder.AddPage(1191, 842);
            p1.AddText("2F Beam Plan C1 G1", 14, new PdfPoint(40, 780), font);
            for (int i = 0; i < 50; i++)
                p1.DrawLine(new PdfPoint(50, 50 + i * 10), new PdfPoint(1100, 50 + i * 10));

            // Page 2: A4 portrait (595 x 842 pt) with text + 2 lines
            var p2 = builder.AddPage(595, 842);
            p2.AddText("Spec Sheet", 12, new PdfPoint(40, 780), font);
            p2.DrawLine(new PdfPoint(40, 700), new PdfPoint(500, 700));
            p2.DrawLine(new PdfPoint(40, 680), new PdfPoint(500, 680));

            // Page 3: A3+ landscape with NO text layer and only 5 lines (scanned/sparse page)
            var p3 = builder.AddPage(1191, 842);
            for (int i = 0; i < 5; i++)
                p3.DrawLine(new PdfPoint(50, 50 + i * 20), new PdfPoint(400, 50 + i * 20));

            File.WriteAllBytes(path, builder.Build());
        }

        // PdfPig page adapter inside the real out-of-process sandboxed ExtractWorker (Job Object + Low Integrity).
        [TestMethod]
        public void Pipeline_PdfPig_SandboxedOutOfProcess_PageFactsVectorsAndNoText()
        {
            string root = NewRoot("pdf24");
            try
            {
                string d = Path.Combine(root, "pdfs");
                Directory.CreateDirectory(d);
                WriteTestDrawingPdf(Path.Combine(d, "drawing.pdf"));
                File.WriteAllText(Path.Combine(d, "corrupt.pdf"), "%PDF-1.7\nnot valid pdf content");

                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var extractor = new SandboxedExtractClient())   // real out-of-process Low-Integrity Job Object worker
                using (var engine = new PipelineEngine(guard, null, new LocalAnalysisService(cfg, guard, null),
                    new PipelineCheckpointStore(Path.Combine(root, "_store"), guard.PrivatePaths),
                    new PipelinePresetStore(Path.Combine(root, "_presets.json")),
                    extractor))
                {
                    Assert.IsTrue(extractor.IsAvailable, "LocalFiles.Mcp.exe worker should be available next to test assembly: " + extractor.Status);

                    // Page-unit run with structural PDF predicates (all allowed in contentBlind mode!)
                    var r = Run(engine, new
                    {
                        roots = new[] { d },
                        spec = new { unit = "page" },
                        stages = new object[]
                        {
                            new { name = "land", label = "Landscape A3+", pdf_orientation = "landscape", pdf_min_width_pt = 1000.0 },
                            new { name = "vec", label = ">= 30 vectors", pdf_min_vector_primitives = 30, pdf_allow_raster_fallback = false },
                        },
                    }, contentBlind: true);

                    Assert.AreEqual(4, r.GetProperty("total_units").GetInt32(), "3 pages of drawing.pdf + 1 error unit of corrupt.pdf");
                    Assert.AreEqual(1, r.GetProperty("read_errors").GetInt32(), "corrupt.pdf fails cleanly");
                    Assert.AreEqual(1, r.GetProperty("no_text_layer").GetInt32(), "page 3 has no text layer");
                    Assert.AreEqual(1, r.GetProperty("kept_units").GetInt32(), "only page 1 passes landscape A3+ and >=30 vectors");
                    var keptItem = r.GetProperty("items")[0];
                    Assert.AreEqual("drawing.pdf", keptItem.GetProperty("name").GetString());
                    Assert.AreEqual("Page 1", keptItem.GetProperty("unit_label").GetString());

                    // File-unit keyword run in contentBlind mode
                    var rFile = Run(engine, new
                    {
                        roots = new[] { d },
                        stages = new[] { new { name = "kw", require_any = new[] { "Beam Plan" } } },
                    }, contentBlind: true);
                    CollectionAssert.AreEquivalent(new[] { "drawing.pdf" }, Names(rFile));

                    // MetadataOnly preset (dedup_and_batch_any) skips heavy PDF parsing completely
                    var rMeta = Run(engine, new { preset = "dedup_and_batch_any", roots = new[] { d } }, contentBlind: true);
                    Assert.AreEqual(0, rMeta.GetProperty("read_errors").GetInt32(), "dedup_and_batch_any must not open/parse PDFs");
                    Assert.AreEqual(2, rMeta.GetProperty("kept_units").GetInt32());
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        // Tracker 2.4 + Matrix #10: a hanging PDF times out (worker killed & respawned cleanly) and ■ Stop cancels immediately.
        [TestMethod]
        public void Pipeline_PdfPig_HangingPdfTimesOut_AndCancelAborts_ServerSurvives()
        {
            string root = NewRoot("pdfhang");
            string prevDelay = Environment.GetEnvironmentVariable("LFM_TEST_PDF_INSPECT_DELAY_MS");
            try
            {
                string d = Path.Combine(root, "pdfs");
                Directory.CreateDirectory(d);
                WriteTestDrawingPdf(Path.Combine(d, "01_hang_test_.pdf"));
                WriteTestDrawingPdf(Path.Combine(d, "02_ok.pdf"));

                Environment.SetEnvironmentVariable("LFM_TEST_PDF_INSPECT_DELAY_MS", "60000"   /* far above the time limits below, which leave room for a busy PC */);

                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var extractor = new SandboxedExtractClient())
                using (var engine = new PipelineEngine(guard, null, new LocalAnalysisService(cfg, guard, null),
                    new PipelineCheckpointStore(Path.Combine(root, "_store"), guard.PrivatePaths),
                    new PipelinePresetStore(Path.Combine(root, "_presets.json")),
                    extractor, pdfTimeoutMs: 8_000))
                {
                    var r = Run(engine, new { roots = new[] { d }, stages = new[] { new { name = "kw", require_any = new[] { "Beam" } } } }, contentBlind: true);
                    Assert.AreEqual(1, r.GetProperty("read_errors").GetInt32(), "hanging PDF timed out");
                    var dropped = r.GetProperty("sample_dropped").EnumerateArray().Single(x => x.GetProperty("name").GetString() == "01_hang_test_.pdf");
                    Assert.AreEqual("timeout", dropped.GetProperty("drop_reason").GetString());
                    CollectionAssert.AreEquivalent(new[] { "02_ok.pdf" }, Names(r), "server respawned the worker and inspected the next PDF cleanly");
                }

                // ■ Stop (CancellationToken) kills a hanging out-of-process worker promptly without waiting for timeoutMs
                using (var extractor = new SandboxedExtractClient())
                using (var engine = new PipelineEngine(guard, null, new LocalAnalysisService(cfg, guard, null),
                    new PipelineCheckpointStore(Path.Combine(root, "_store2"), guard.PrivatePaths),
                    new PipelinePresetStore(Path.Combine(root, "_presets2.json")),
                    extractor, pdfTimeoutMs: 45_000))
                {
                    using (var cts = new System.Threading.CancellationTokenSource(350))
                    {
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        var args = JsonDocument.Parse(JsonSerializer.Serialize(new { roots = new[] { d }, stages = new[] { new { name = "kw", require_any = new[] { "Beam" } } } })).RootElement;
                        Assert.ThrowsExactly<OperationCanceledException>(() => engine.Handle(args, true, null, cts.Token));
                        Assert.IsTrue(sw.ElapsedMilliseconds < 20_000, $"cancellation should abort promptly, took {sw.ElapsedMilliseconds} ms");
                    }

                    // Worker must recover cleanly for subsequent requests after cancellation
                    Environment.SetEnvironmentVariable("LFM_TEST_PDF_INSPECT_DELAY_MS", null);
                    File.Delete(Path.Combine(d, "01_hang_test_.pdf"));
                    var rAfter = Run(engine, new { roots = new[] { d }, stages = new[] { new { name = "kw", require_any = new[] { "Beam" } } } }, contentBlind: true);
                    CollectionAssert.AreEquivalent(new[] { "02_ok.pdf" }, Names(rAfter));
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("LFM_TEST_PDF_INSPECT_DELAY_MS", prevDelay);
                try { Directory.Delete(root, true); } catch { }
            }
        }

        /// <summary>Writes a valid N-page PDF with exact xref offsets and optional uncompressed padding object to exceed a target byte size.</summary>
        private static void WriteMinimalMultiPagePdf(string path, int pageCount, Func<int, string> textForPage, int padBytes = 0)
        {
            using (var ms = new MemoryStream())
            {
                var ascii = Encoding.ASCII;
                void W(string s) { var b = ascii.GetBytes(s); ms.Write(b, 0, b.Length); }
                var offsets = new List<long> { 0 }; // object 0
                void BeginObj(int id) { offsets.Add(ms.Position); W($"{id} 0 obj\n"); }

                W("%PDF-1.4\n");
                // 1: Catalog, 2: Pages, 3: Font, then per page (4 + 2*i = Page, 5 + 2*i = Contents), optional last obj = padding stream
                BeginObj(1); W("<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
                var kids = string.Join(" ", Enumerable.Range(0, pageCount).Select(i => $"{4 + i * 2} 0 R"));
                BeginObj(2); W($"<< /Type /Pages /Kids [{kids}] /Count {pageCount} >>\nendobj\n");
                BeginObj(3); W("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n");

                for (int i = 0; i < pageCount; i++)
                {
                    int pageId = 4 + i * 2;
                    int contentId = 5 + i * 2;
                    BeginObj(pageId);
                    W($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 3 0 R >> >> /Contents {contentId} 0 R >>\nendobj\n");
                    string txt = (textForPage(i + 1) ?? "").Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
                    string stream = $"BT /F1 12 Tf 50 750 Td ({txt}) Tj ET\n";
                    BeginObj(contentId);
                    W($"<< /Length {ascii.GetByteCount(stream)} >>\nstream\n{stream}endstream\nendobj\n");
                }

                if (padBytes > 0)
                {
                    int padId = 4 + pageCount * 2;
                    BeginObj(padId);
                    W($"<< /Length {padBytes} >>\nstream\n");
                    var chunk = new byte[65536];
                    for (int i = 0; i < chunk.Length; i++) chunk[i] = (byte)' ';
                    int rem = padBytes;
                    while (rem > 0) { int n = Math.Min(rem, chunk.Length); ms.Write(chunk, 0, n); rem -= n; }
                    W("\nendstream\nendobj\n");
                }

                long xrefPos = ms.Position;
                W($"xref\n0 {offsets.Count}\n0000000000 65535 f \n");
                for (int i = 1; i < offsets.Count; i++) W($"{offsets[i]:D10} 00000 n \n");
                W($"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xrefPos}\n%%EOF\n");
                File.WriteAllBytes(path, ms.ToArray());
            }
        }

        // Tracker 2.5 + 2.6 + N.3: content index stores truncated=1 on >=10 MB PDF >50 pages; Stage 0.5 skips 95 unchanged
        // non-matching complete docs without opening them, while opening newly edited docs and the truncated big PDF;
        // local report_only CSV includes matched_context.
        [TestMethod]
        public void Pipeline_ContentIndexTruncated_AndStage05OpenCount_AndCsvContext()
        {
            string root = NewRoot("fts2526");
            try
            {
                string d = Path.Combine(root, "docs");
                string outDir = Path.Combine(root, "out");
                Directory.CreateDirectory(d);
                Directory.CreateDirectory(outDir);

                // 95 unchanged non-matching docs
                for (int i = 0; i < 95; i++)
                    File.WriteAllText(Path.Combine(d, $"noise_{i:000}.txt"), $"Ordinary document number {i} without the target term.");
                // 2 matching docs
                File.WriteAllText(Path.Combine(d, "match_01.txt"), "Header info TargetKeywordAlpha appears right here in doc one.");
                File.WriteAllText(Path.Combine(d, "match_02.txt"), "Another note mentioning TargetKeywordAlpha clearly.");
                // 1 doc that will be edited AFTER content indexing
                string editedPath = Path.Combine(d, "edited_later.txt");
                File.WriteAllText(editedPath, "Initially empty of keyword.");
                // 1 small complete PDF (2 pages, no keyword)
                string smallPdf = Path.Combine(d, "small_complete.pdf");
                WriteMinimalMultiPagePdf(smallPdf, 2, p => $"Small PDF page {p} plain text");
                // 1 big >= 10 MB PDF with 55 pages where the keyword is ONLY on page 55 (past the 50-page content-index cap!)
                string bigPdf = Path.Combine(d, "big_55pages.pdf");
                WriteMinimalMultiPagePdf(bigPdf, 55, p => p == 55 ? "Hidden TargetKeywordAlpha on page 55" : $"Drawing page {p}", padBytes: 10_600_000);
                Assert.IsTrue(new FileInfo(bigPdf).Length >= 10L * 1024 * 1024);

                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var idx = new LocalIndexService(Path.Combine(root, "idx.db"), cfg, guard))
                using (var content = new LocalContentIndexService(Path.Combine(root, "content.db"), cfg, guard, idx, forceInProcessExtractor: true))
                {
                    idx.ScanRootsAsync(new[] { d }, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                    content.RefreshIncrementalAsync(System.Threading.CancellationToken.None).GetAwaiter().GetResult();

                    // Tracker 2.5 verify: >= 10 MB PDF with > 50 pages stored with truncated = 1; small PDF has truncated = 0.
                    Assert.IsTrue(content.TryGetStoredTruncatedFlag(bigPdf, out bool bigTrunc), "big PDF should be in doc_map");
                    Assert.IsTrue(bigTrunc, "big >= 10 MB 55-page PDF must be stored with truncated = 1");
                    Assert.IsTrue(content.TryGetStoredTruncatedFlag(smallPdf, out bool smallTrunc), "small PDF should be in doc_map");
                    Assert.IsFalse(smallTrunc, "small 2-page PDF must have truncated = 0");

                    // Now edit edited_later.txt on disk WITHOUT re-running content index (bump mtime + size)
                    File.WriteAllText(editedPath, "Updated later to include TargetKeywordAlpha right now!");
                    File.SetLastWriteTimeUtc(editedPath, DateTime.UtcNow.AddSeconds(5));

                    var opened = new List<string>();
                    PipelineEngine.OnStage2OpenForTest = p => { lock (opened) opened.Add(Path.GetFileName(p)); };
                    try
                    {
                        using (var engine = new PipelineEngine(guard, idx, new LocalAnalysisService(cfg, guard, idx),
                            new PipelineCheckpointStore(Path.Combine(root, "_store"), guard.PrivatePaths),
                            new PipelinePresetStore(Path.Combine(root, "_presets.json")),
                            new SandboxedExtractClient(forceInProcess: true), ownsExtractor: true, content: content))
                        {
                            var r = Run(engine, new
                            {
                                roots = new[] { d },
                                stages = new[] { new { name = "kw", require_any = new[] { "TargetKeywordAlpha" } } },
                            }, contentBlind: true);

                            // Tracker 2.6 verify: 95 noise docs + 1 small complete PDF were NEVER opened;
                            // 2 matches + 1 edited doc + 1 truncated big PDF WERE opened and all 4 kept!
                            Assert.AreEqual(4, opened.Count, "Opened: " + string.Join(", ", opened));
                            CollectionAssert.AreEquivalent(new[] { "match_01.txt", "match_02.txt", "edited_later.txt", "big_55pages.pdf" }, opened);
                            CollectionAssert.AreEquivalent(new[] { "match_01.txt", "match_02.txt", "edited_later.txt", "big_55pages.pdf" }, Names(r));
                            Assert.IsTrue(r.GetProperty("funnel").EnumerateArray().Any(f => f.GetProperty("stage").GetString() == "content_index_prefilter" && f.GetProperty("removed").GetInt32() == 96),
                                "funnel should report 96 docs pruned by content_index_prefilter");

                            // Tracker N.3 verify: local report_only CSV includes matched_context column
                            string runId = r.GetProperty("run_id").GetString();
                            using (var planner = new LocalOperationPlanner(cfg, guard, idx) { ProfileSource = () => new OrganizationProfile() })
                            {
                                var planArgs = JsonDocument.Parse(JsonSerializer.Serialize(new { run_id = runId, output_mode = "report_only", destination_dir = outDir, output_stem = "ctx" })).RootElement;
                                var plan = engine.PlanOutput(planArgs, planner);
                                Assert.IsTrue(plan.CanExecute);
                                var exec = new LocalOperationExecutor(cfg, guard, idx, Path.Combine(root, "audit.jsonl"));
                                Assert.IsTrue(planner.TryTakePlan(plan.PlanId, plan.ConfirmToken, out var taken, out _));
                                var res = exec.Execute(taken, null, System.Threading.CancellationToken.None);
                                Assert.IsTrue(res.Ok);
                                string csvText = File.ReadAllText(Path.Combine(outDir, "ctx_index.csv"), Encoding.UTF8);
                                StringAssert.Contains(csvText, "matched_context");
                                StringAssert.Contains(csvText, "TargetKeywordAlpha");
                            }
                        }
                    }
                    finally { PipelineEngine.OnStage2OpenForTest = null; }
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        // plan_pipeline_output organize_files (classify_buckets, group_by, profile_destination, CSV, Execute, Undo).
        [TestMethod]
        public void Pipeline_OrganizeFiles_BucketsGroupByAndProfile_PlanExecuteUndo()
        {
            string root = NewRoot("org27");
            try
            {
                string srcDir = Path.Combine(root, "in");
                string outBuckets = Path.Combine(root, "out_buckets");
                string profileBase = Path.Combine(root, "profile_docs");   // non-existent target created on Execute!
                Directory.CreateDirectory(srcDir);
                Directory.CreateDirectory(outBuckets);

                File.WriteAllText(Path.Combine(srcDir, "struct_plan.txt"), "構造図 梁伏図");
                File.WriteAllText(Path.Combine(srcDir, "arch_plan.txt"), "平面図 意匠");
                File.WriteAllText(Path.Combine(srcDir, "misc_note.txt"), "一般メモ");

                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                var (e, _) = NewEngine(root, cfg);

                // A. classify_buckets + copy + CSV + Undo
                var r = Run(e, new
                {
                    roots = new[] { srcDir },
                    classify_buckets = new[]
                    {
                        new { name = "Structural", match_any = new[] { "構造図" } },
                        new { name = "Architectural", match_any = new[] { "平面図" } },
                    },
                }, contentBlind: true);
                string runId = r.GetProperty("run_id").GetString();

                var profile = new OrganizationProfile
                {
                    Destinations = new List<ProfileDestination>
                    {
                        new ProfileDestination { Name = "documents", Pattern = profileBase },
                    },
                };

                using (var planner = new LocalOperationPlanner(cfg, guard, null) { ProfileSource = () => profile })
                {
                    var orgArgs = JsonDocument.Parse(JsonSerializer.Serialize(new
                    {
                        run_id = runId,
                        output_mode = "organize_files",
                        operation = "copy",
                        destination_dir = outBuckets,
                        output_stem = "drawings",
                    })).RootElement;
                    var plan = e.PlanOutput(orgArgs, planner);
                    Assert.IsTrue(plan.CanExecute, string.Join("; ", plan.BlockedReasons.Concat(plan.Items.Where(i => i.Status != "ok").Select(i => i.Reason ?? ""))));
                    Assert.AreEqual(4, plan.ActionableCount, "3 files + drawings_organize_index.csv");

                    var exec = new LocalOperationExecutor(cfg, guard, null, Path.Combine(root, "audit.jsonl"));
                    Assert.IsTrue(planner.TryTakePlan(plan.PlanId, plan.ConfirmToken, out var taken, out _));
                    var res = exec.Execute(taken, null, System.Threading.CancellationToken.None);
                    Assert.IsTrue(res.Ok, string.Join("; ", res.Errors));

                    Assert.IsTrue(File.Exists(Path.Combine(outBuckets, "Structural", "struct_plan.txt")));
                    Assert.IsTrue(File.Exists(Path.Combine(outBuckets, "Architectural", "arch_plan.txt")));
                    Assert.IsTrue(File.Exists(Path.Combine(outBuckets, "その他", "misc_note.txt")));
                    string csv = Path.Combine(outBuckets, "drawings_organize_index.csv");
                    Assert.IsTrue(File.Exists(csv));
                    Assert.AreEqual(4, File.ReadAllLines(csv, Encoding.UTF8).Length, "header + 3 rows");
                    Assert.AreEqual(3, Directory.GetFiles(srcDir).Length, "copy preserves originals");

                    var undo = exec.UndoOperation(res.OpId, false, null, System.Threading.CancellationToken.None);
                    Assert.IsTrue(undo.Ok, undo.Summary + " " + string.Join("; ", undo.Errors));
                    Assert.IsFalse(File.Exists(csv), "CSV recycled");
                    Assert.AreEqual(0, Directory.GetDirectories(outBuckets).Length, "bucket folders removed on Undo");

                    // B. profile_destination + group_by="type" + move + Undo (creates new profileBase folder!)
                    var profArgs = JsonDocument.Parse(JsonSerializer.Serialize(new
                    {
                        run_id = runId,
                        output_mode = "organize_files",
                        operation = "move",
                        profile_destination = "documents",
                        group_by = "type",
                        output_stem = "sorted",
                    })).RootElement;
                    var plan2 = e.PlanOutput(profArgs, planner);
                    Assert.IsTrue(plan2.CanExecute, string.Join("; ", plan2.BlockedReasons.Concat(plan2.Items.Where(i => i.Status != "ok").Select(i => i.Reason ?? ""))));
                    Assert.IsTrue(planner.TryTakePlan(plan2.PlanId, plan2.ConfirmToken, out var taken2, out _));
                    var res2 = exec.Execute(taken2, null, System.Threading.CancellationToken.None);
                    Assert.IsTrue(res2.Ok, string.Join("; ", res2.Errors));

                    Assert.AreEqual(0, Directory.GetFiles(srcDir).Length, "moved out of source");
                    Assert.AreEqual(3, Directory.GetFiles(Path.Combine(profileBase, "TXT")).Length, "grouped into TXT subfolder");
                    string csv2 = Path.Combine(profileBase, "sorted_organize_index.csv");
                    Assert.IsTrue(File.Exists(csv2));

                    var undo2 = exec.UndoOperation(res2.OpId, false, null, System.Threading.CancellationToken.None);
                    Assert.IsTrue(undo2.Ok, undo2.Summary + " " + string.Join("; ", undo2.Errors));
                    Assert.AreEqual(3, Directory.GetFiles(srcDir).Length, "all moved files restored");
                    Assert.IsFalse(File.Exists(csv2), "generated CSV recycled, not moved back to staging");
                    Assert.IsFalse(Directory.Exists(profileBase), "scan S2: the folder created for the plan (and its CSV) is removed on Undo");
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void Pipeline_JapaneseStudy26Keywords_JlptBuckets_SkipsNonTextAndAvoidsSection2FalsePositive()
        {
            string root = NewRoot("jlpt26");
            try
            {
                string src = Path.Combine(root, "Docs");
                string jpN2Dir = Path.Combine(src, "Japanese Learning", "N2");
                string jpAudioDir = Path.Combine(src, "Jp");
                string notesDir = Path.Combine(src, "Notes");
                string projDir = Path.Combine(src, "Projects");
                string imgsDir = Path.Combine(src, "Dataset");
                foreach (var d in new[] { jpN2Dir, jpAudioDir, notesDir, projDir, imgsDir }) Directory.CreateDirectory(d);

                // 1. Scanned/image-only PDF inside Japanese Learning\N2 (no text layer — matched via path & bucketed to N2)
                string scannedPdf = Path.Combine(jpN2Dir, "scanned_grammar.pdf");
                var bld = new PdfDocumentBuilder();
                bld.AddPage(PageSize.A4); // blank / image-only page (no text layer)
                File.WriteAllBytes(scannedPdf, bld.Build());

                // 2. Audio file named N3_listening.mp3 inside Jp\ (non-text — matched via filename/path & bucketed to N3)
                File.WriteAllBytes(Path.Combine(jpAudioDir, "N3_listening.mp3"), new byte[] { 0x49, 0x44, 0x33, 1, 2, 3 });

                // 3. Plain note with neutral filename but JLPT N1 content (matched via content & bucketed to N1)
                File.WriteAllText(Path.Combine(notesDir, "study_sheet.txt"), "JLPT N1 文法まとめ・重要表現");

                // 4. General Japanese study doc with no specific JLPT level (matched & bucketed to Other)
                File.WriteAllText(Path.Combine(notesDir, "kanji_basics.txt"), "日本語の漢字とひらがな練習");

                // 5. False-positive traps: "section2" / "plan2" must NOT match short ASCII token "N2"!
                File.WriteAllText(Path.Combine(projDir, "section2.txt"), "Architectural plan2 for section2 beam.");
                File.WriteAllText(Path.Combine(projDir, "version1.txt"), "Release version1 build notes.");

                // 6. Unrelated dataset PNGs (must be pruned BEFORE Stage 2 — never opened!)
                for (int i = 0; i < 8; i++)
                    File.WriteAllBytes(Path.Combine(imgsDir, $"img_{i:000}.png"), Png(64, 64, 256));

                string[] keywords26 =
                {
                    "japanese", "nihongo", "kanji", "hiragana", "katakana", "jlpt",
                    "genki", "minna", "tobira", "bunpro", "wanikani", "anki",
                    "日本語", "漢字", "ひらがな", "カタカナ", "文法", "単語", "語彙", "読解", "聴解",
                    "N1", "N2", "N3", "N4", "N5",
                };

                var opened = new List<string>();
                PipelineEngine.OnStage2OpenForTest = p => { lock (opened) opened.Add(Path.GetFileName(p)); };
                try
                {
                    var cfg = new LocalMcpConfig();
                    var guard = new LocalPathGuard(cfg);
                    var e = NewEngine(root, cfg).Engine;
                    var r = Run(e, new
                    {
                        roots = new[] { src },
                        require_any = keywords26, // top-level shorthand lifted cleanly!
                        classify_buckets = new[]
                        {
                            new { name = "N1", match_any = new[] { "N1", "1級" } },
                            new { name = "N2", match_any = new[] { "N2", "2級" } },
                            new { name = "N3", match_any = new[] { "N3", "3級" } },
                            new { name = "N4", match_any = new[] { "N4", "4級" } },
                            new { name = "N5", match_any = new[] { "N5", "5級" } },
                        },
                    }, contentBlind: true);

                    Assert.IsFalse(opened.Any(n => n.StartsWith("img_")), "Unrelated dataset PNGs must be pruned before Stage 2: " + string.Join(", ", opened));
                    CollectionAssert.AreEquivalent(
                        new[] { "scanned_grammar.pdf", "N3_listening.mp3", "study_sheet.txt", "kanji_basics.txt" },
                        Names(r),
                        "All 4 Japanese study files (including scanned PDF and MP3) kept; section2/version1/images excluded!");

                    // Organize into a brand-new folder Documents\Japanese Studies\{N1,N2,N3,Other} in one plan!
                    string runId = r.GetProperty("run_id").GetString();
                    string destBase = Path.Combine(root, "Japanese Studies"); // does not exist yet!
                    using (var planner = new LocalOperationPlanner(cfg, guard, null) { ProfileSource = () => new OrganizationProfile() })
                    {
                        var orgArgs = JsonDocument.Parse(JsonSerializer.Serialize(new
                        {
                            run_id = runId,
                            output_mode = "organize_files",
                            group_by = "bucket",
                            operation = "move",
                            destination_dir = destBase,
                            unbucketed_folder = "Other",
                            output_stem = "jp_study",
                        })).RootElement;
                        var plan = e.PlanOutput(orgArgs, planner);
                        Assert.IsTrue(plan.CanExecute, string.Join("; ", plan.BlockedReasons.Concat(plan.Items.Where(i => i.Status != "ok").Select(i => i.Reason ?? ""))));
                        Assert.IsTrue(planner.TryTakePlan(plan.PlanId, plan.ConfirmToken, out var taken, out _));
                        var exec = new LocalOperationExecutor(cfg, guard, null, Path.Combine(root, "audit.jsonl"));
                        var res = exec.Execute(taken, null, System.Threading.CancellationToken.None);
                        Assert.IsTrue(res.Ok, string.Join("; ", res.Errors));

                        Assert.IsTrue(File.Exists(Path.Combine(destBase, "N1", "study_sheet.txt")));
                        Assert.IsTrue(File.Exists(Path.Combine(destBase, "N2", "scanned_grammar.pdf")));
                        Assert.IsTrue(File.Exists(Path.Combine(destBase, "N3", "N3_listening.mp3")));
                        Assert.IsTrue(File.Exists(Path.Combine(destBase, "Other", "kanji_basics.txt")));
                        Assert.IsTrue(File.Exists(Path.Combine(projDir, "section2.txt")), "section2.txt must remain untouched");
                    }
                }
                finally { PipelineEngine.OnStage2OpenForTest = null; }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void Pipeline_Stage05_PrunesSkipTombstones_KeepsFilenameMatchedScannedPdf_AndHandlesDuplicateKeywords()
        {
            string root = NewRoot("tomb05");
            try
            {
                string d = Path.Combine(root, "docs");
                Directory.CreateDirectory(d);

                // Two scanned/textless PDFs (empty text streams -> content indexer records reason="no_text_layer" tombstones)
                string cadPdf = Path.Combine(d, "cad_drawing_01.pdf");
                string textbookPdf = Path.Combine(d, "21. Textbook N2 Kanji.pdf");
                WriteMinimalMultiPagePdf(cadPdf, 1, _ => "");
                WriteMinimalMultiPagePdf(textbookPdf, 1, _ => "");

                File.WriteAllText(Path.Combine(d, "notes_other.txt"), "Unrelated engineering meeting log.");
                // Filename says N3, body mentions N1: path/filename must win so it buckets as N3, not N1!
                File.WriteAllText(Path.Combine(d, "Sample JLPT N3 Grammar Deck.txt"), "Practicing Kanji for JLPT N3 exam (also previews N1 grammar).");

                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var idx = new LocalIndexService(Path.Combine(root, "idx.db"), cfg, guard))
                using (var content = new LocalContentIndexService(Path.Combine(root, "content.db"), cfg, guard, idx, forceInProcessExtractor: true))
                {
                    idx.ScanRootsAsync(new[] { d }, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                    content.RefreshIncrementalAsync(System.Threading.CancellationToken.None).GetAwaiter().GetResult();

                    var st = content.GetStatus();
                    Assert.AreEqual(2, st.SkippedNoTextLayer, "Both textless PDFs should be recorded in skip_tombstones");

                    var opened = new List<string>();
                    PipelineEngine.OnStage2OpenForTest = p => { lock (opened) opened.Add(Path.GetFileName(p)); };
                    try
                    {
                        using (var engine = new PipelineEngine(guard, idx, new LocalAnalysisService(cfg, guard, idx),
                            new PipelineCheckpointStore(Path.Combine(root, "_store"), guard.PrivatePaths),
                            new PipelinePresetStore(Path.Combine(root, "_presets.json")),
                            new SandboxedExtractClient(forceInProcess: true), ownsExtractor: true, content: content))
                        {
                            // Include duplicate case-variant keywords ("Kanji" & "kanji") to verify FTS stays enabled!
                            var r = Run(engine, new
                            {
                                roots = new[] { d },
                                stages = new[] { new { name = "topic", require_any = new[] { "Kanji", "kanji", "JLPT", "jlpt" } } },
                                classify_buckets = new[]
                                {
                                    new { name = "N1", match_any = new[] { "N1" } },
                                    new { name = "N2", match_any = new[] { "N2" } },
                                    new { name = "N3", match_any = new[] { "N3" } },
                                },
                            }, contentBlind: true);

                            // Neither textless PDF nor unrelated txt should be opened in Stage 2!
                            CollectionAssert.AreEquivalent(new[] { "Sample JLPT N3 Grammar Deck.txt" }, opened,
                                "Only the FTS-matched txt should be opened; tombstoned PDFs & non-matching txt must be skipped. Opened: " + string.Join(", ", opened));

                            // Both the FTS-matched txt AND the filename-matched scanned textbook PDF must be kept & bucketed accurately!
                            CollectionAssert.AreEquivalent(new[] { "21. Textbook N2 Kanji.pdf", "Sample JLPT N3 Grammar Deck.txt" }, Names(r));
                            var items = r.GetProperty("items").EnumerateArray().ToDictionary(x => x.GetProperty("name").GetString(), x => x.GetProperty("bucket").GetString());
                            Assert.AreEqual("N2", items["21. Textbook N2 Kanji.pdf"]);
                            Assert.AreEqual("N3", items["Sample JLPT N3 Grammar Deck.txt"], "Filename N3 must beat body-text mention of N1");
                        }
                    }
                    finally { PipelineEngine.OnStage2OpenForTest = null; }
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void SecretContentScanner_DetectsUrlCredsAndStaysFastOnLargeXml()
        {
            Assert.IsTrue(SecretContentScanner.ContainsSecret("connect to https://admin:s3cr3t@db.internal.local/app"));
            Assert.IsFalse(SecretContentScanner.ContainsSecret("see https://example.com/docs and contact info@example.com"));

            // 2 MB XML with lots of ASCII tags (previously catastrophic backtracking on unanchored URL regex)
            var sb = new StringBuilder(2_100_000);
            sb.Append("<Law><LawBody>");
            while (sb.Length < 2_000_000)
                sb.Append("<Paragraph Num=\"1\"><ParagraphSentence><Sentence>建築基準法施行令の規定による構造計算</Sentence></ParagraphSentence></Paragraph>\n");
            sb.Append("</LawBody></Law>");
            string xml = sb.ToString();

            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool hasSecret = SecretContentScanner.ContainsSecret(xml);
            sw.Stop();
            Assert.IsFalse(hasSecret);
            Assert.IsTrue(sw.ElapsedMilliseconds < 10_000, $"2 MB XML secret scan should be fast, took {sw.ElapsedMilliseconds} ms");
        }

        [TestMethod]
        public void SuggestSorting_WholePcScansAllIndexedFoldersAndSkipsProjects()
        {
            string root = NewRoot("wholepc");
            try
            {
                string folderA = Path.Combine(root, "CustomWork");
                string folderB = Path.Combine(root, "RandomStuff");
                string projDir = Path.Combine(root, "MyRepo");
                Directory.CreateDirectory(folderA);
                Directory.CreateDirectory(folderB);
                Directory.CreateDirectory(Path.Combine(projDir, ".git"));
                File.WriteAllText(Path.Combine(folderA, "setup_tool.msi"), "installer");
                File.WriteAllText(Path.Combine(folderB, "notes_export.csv"), "a,b\n1,2");
                File.WriteAllText(Path.Combine(projDir, "inside_repo.csv"), "x,y\n3,4");

                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var idx = new LocalIndexService(Path.Combine(root, "index.db"), cfg, guard))
                {
                    idx.ScanRootsAsync(new[] { root }, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                    var analysis = new LocalAnalysisService(cfg, guard, idx);
                    var res = JsonDocument.Parse(JsonSerializer.Serialize(analysis.SuggestSorting(null, limit: 100, includeSubfolders: false, wholePc: true))).RootElement;

                    Assert.IsTrue(res.GetProperty("ok").GetBoolean());
                    Assert.IsTrue(res.GetProperty("whole_pc").GetBoolean());
                    var names = res.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("name").GetString()).ToList();
                    // Rule A: files inside a subfolder the user made are already filed, never loose.
                    CollectionAssert.DoesNotContain(names, "setup_tool.msi", "inside the user's own CustomWork folder: filed, not loose");
                    CollectionAssert.DoesNotContain(names, "notes_export.csv", "inside the user's own RandomStuff folder: filed, not loose");
                    CollectionAssert.DoesNotContain(names, "inside_repo.csv", "Project interiors must be excluded from whole-PC loose-file scan");
                    Assert.IsTrue(res.GetProperty("skipped_in_own_folder").GetInt32() >= 2, "both files are reported as kept in their own folder");
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }
    }
}
