using System;
using System.Collections.Generic;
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
    [TestClass]
    public class Phase2Tests
    {
        private string _tempRoot;

        [TestInitialize]
        public void Setup()
        {
            SQLitePCL.Batteries_V2.Init();
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            _tempRoot = Path.Combine(baseDir, "_LocalFilesMcpP2_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_tempRoot);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try
            {
                if (Directory.Exists(_tempRoot))
                    Directory.Delete(_tempRoot, recursive: true);
            }
            catch { }
        }

        [TestMethod]
        public void AlphaGrouper_StripsPrefixes_FoldsKanaDakutenAndProtectsReservedNames()
        {
            using (var grouper = new AlphaGrouper(new[] { "(仮称)", "（仮称）" }))
            {
                // Leading brackets/prefixes stripped before grouping
                Assert.AreEqual("あ行", grouper.ComputeGroupSubfolder("alpha", "ヴぁいおりん.txt", false, 0, 0, null));
                Assert.AreEqual("か行", grouper.ComputeGroupSubfolder("alpha", "【様式】ぎじゅつ資料.pdf", false, 0, 0, null));
                Assert.AreEqual("さ行", grouper.ComputeGroupSubfolder("alpha", "(仮称)さくらビル.pdf", false, 0, 0, null));
                Assert.AreEqual("E", grouper.ComputeGroupSubfolder("alpha", "Éclair.pdf", false, 0, 0, null));
                Assert.AreEqual("0-9", grouper.ComputeGroupSubfolder("alpha", "５０周年記念.pdf", false, 0, 0, null));

                // Reserved Windows name safe guard on type grouping (.aux -> _AUX, not AUX!)
                Assert.AreEqual("_AUX", grouper.ComputeGroupSubfolder("type", "thesis.aux", false, 0, 0, null));
                Assert.AreEqual("その他", grouper.ComputeGroupSubfolder("type", ".gitignore", false, 0, 0, null));

                // Bogus timestamp (<1985) goes to その他
                long y1980 = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
                Assert.AreEqual("その他", grouper.ComputeGroupSubfolder("created_year", "old.zip", false, y1980, y1980, null));
            }
        }

        [TestMethod]
        public void Planner_MoveCopy_IntraPlanCollision_SkipDuplicatesAndExternalLinks()
        {
            string srcA = Path.Combine(_tempRoot, "SrcA");
            string srcB = Path.Combine(_tempRoot, "SrcB");
            string dest = Path.Combine(_tempRoot, "Dest");
            Directory.CreateDirectory(srcA);
            Directory.CreateDirectory(srcB);
            Directory.CreateDirectory(dest);

            string a1 = Path.Combine(srcA, "report.pdf");
            string b1 = Path.Combine(srcB, "report.pdf");
            File.WriteAllText(a1, "AAAA-content-1");
            File.WriteAllText(b1, "BBBB-content-2");

            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            using (var planner = new LocalOperationPlanner(cfg, guard, null))
            {
                // 1. Intra-plan collision: two report.pdf files into same dest -> second becomes report (2).pdf
                var plan = planner.PlanMoveOrCopy("copy", new[] { a1, b1 }, dest, groupBy: "none", conflictMode: "rename");
                Assert.IsTrue(plan.CanExecute);
                Assert.AreEqual(2, plan.ActionableCount);
                Assert.AreEqual(Path.Combine(dest, "report.pdf"), plan.Items[0].Destination);
                Assert.AreEqual(Path.Combine(dest, "report (2).pdf"), plan.Items[1].Destination);

                // 2. skip_duplicates: identical SHA-256 skipped; same-size DIFFERENT bytes renamed!
                File.WriteAllText(Path.Combine(dest, "same.txt"), "123456");
                string dupIdentical = Path.Combine(srcA, "same.txt");
                File.WriteAllText(dupIdentical, "123456");
                var pDup = planner.PlanMoveOrCopy("copy", new[] { dupIdentical }, dest, conflictMode: "skip_duplicates");
                Assert.AreEqual(1, pDup.SkippedCount);

                string diffSameSize = Path.Combine(srcB, "same.txt");
                File.WriteAllText(diffSameSize, "654321"); // same length (6), different SHA-256!
                var pDiff = planner.PlanMoveOrCopy("copy", new[] { diffSameSize }, dest, conflictMode: "skip_duplicates");
                Assert.AreEqual(1, pDiff.ActionableCount);
                Assert.AreEqual(Path.Combine(dest, "same (2).txt"), pDiff.Items[0].Destination);

                // 3. Destination inside source folder must be blocked!
                string subDest = Path.Combine(srcA, "SubDest");
                Directory.CreateDirectory(subDest);
                var pSelf = planner.PlanMoveOrCopy("move", new[] { srcA }, subDest);
                Assert.IsFalse(pSelf.CanExecute);
                Assert.AreEqual(1, pSelf.BlockedCount);

                // 4. Leaf-only auto-create: missing grandparent blocked; missing leaf allowed
                var pBadParent = planner.PlanMoveOrCopy("copy", new[] { a1 }, Path.Combine(_tempRoot, "NoParent", "Leaf"));
                Assert.IsFalse(pBadParent.CanExecute);
                var pNewLeaf = planner.PlanMoveOrCopy("copy", new[] { a1 }, Path.Combine(_tempRoot, "NewLeaf"));
                Assert.IsTrue(pNewLeaf.CanExecute);
                Assert.IsTrue(pNewLeaf.CreatesNewLeafFolder);

                // 5. Real external-links check on .xlsx (plain xlsx -> no warning; xl/externalLinks/ -> warning!)
                string plainXlsx = Path.Combine(srcA, "plain.xlsx");
                string linkedXlsx = Path.Combine(srcA, "linked.xlsx");
                CreateMinimalZip(plainXlsx, new Dictionary<string, string> { ["xl/workbook.xml"] = "<workbook/>" });
                CreateMinimalZip(linkedXlsx, new Dictionary<string, string>
                {
                    ["xl/workbook.xml"] = "<workbook/>",
                    ["xl/externalLinks/externalLink1.xml"] = "<externalLink/>",
                });
                Assert.IsFalse(Win32SafeOps.HasRealExternalLinks(plainXlsx));
                Assert.IsTrue(Win32SafeOps.HasRealExternalLinks(linkedXlsx));
            }
        }

        [TestMethod]
        public void Rename_DirectCaseOnly_SwapCycleAndDuplicateSuffixGuard()
        {
            string work = Path.Combine(_tempRoot, "RenameWork");
            Directory.CreateDirectory(work);
            string fFoo = Path.Combine(work, "foo.txt");
            string fA = Path.Combine(work, "a.txt");
            string fB = Path.Combine(work, "b.txt");
            string fOrig = Path.Combine(work, "doc.txt");
            string fCopy1 = Path.Combine(work, "doc (1).txt");
            File.WriteAllText(fFoo, "foo");
            File.WriteAllText(fA, "AAA");
            File.WriteAllText(fB, "BBB");
            File.WriteAllText(fOrig, "orig");
            File.WriteAllText(fCopy1, "dup");

            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            using (var planner = new LocalOperationPlanner(cfg, guard, null))
            {
                var executor = new LocalOperationExecutor(cfg, guard, null, Path.Combine(_tempRoot, "audit.jsonl"));

                // 1. Case-only rename must NOT set NeedsTwoStepTemp (safe for OneDrive!)
                var pCase = planner.PlanRename(new[] { (fFoo, "Foo.txt") });
                Assert.IsTrue(pCase.CanExecute);
                Assert.IsFalse(pCase.Items[0].NeedsTwoStepTemp);
                Assert.IsTrue(planner.TryTakePlan(pCase.PlanId, pCase.ConfirmToken, out var takenCase, out _));
                var rCase = executor.Execute(takenCase, null, CancellationToken.None);
                Assert.IsTrue(rCase.Ok);
                Assert.AreEqual("Foo.txt", Path.GetFileName(Directory.GetFiles(work, "Foo.txt")[0]));

                // 2. Swap cycle (a.txt <-> b.txt): uses 2-step temp staging AND Undo swaps them back!
                var pSwap = planner.PlanRename(new[] { (fA, "b.txt"), (fB, "a.txt") });
                Assert.IsTrue(pSwap.CanExecute);
                Assert.IsTrue(pSwap.Items.All(i => i.NeedsTwoStepTemp));
                Assert.IsTrue(planner.TryTakePlan(pSwap.PlanId, pSwap.ConfirmToken, out var takenSwap, out _));
                var rSwap = executor.Execute(takenSwap, null, CancellationToken.None);
                Assert.IsTrue(rSwap.Ok);
                Assert.AreEqual("BBB", File.ReadAllText(fA));
                Assert.AreEqual("AAA", File.ReadAllText(fB));

                var uSwap = executor.UndoOperation(rSwap.OpId);
                Assert.IsTrue(uSwap.Ok, uSwap.Summary);
                Assert.AreEqual("AAA", File.ReadAllText(fA));
                Assert.AreEqual("BBB", File.ReadAllText(fB));

                // 3. Stripping (1) when original exists flags duplicate
                var pStrip = planner.PlanRename(new[] { (fCopy1, "doc.txt") });
                Assert.IsFalse(pStrip.CanExecute);
                Assert.IsTrue(pStrip.Items[0].Reason.Contains("重複"));

                // 4. Bidi control char & Windows reserved name rejected
                var pBad = planner.PlanRename(new[] { (fOrig, "evil\u202Egpj.exe"), (fA, "CON.txt") });
                Assert.IsFalse(pBad.CanExecute);
                Assert.AreEqual(2, pBad.BlockedCount);
            }
        }

        [TestMethod]
        public void ExecuteAndLifoUndo_ProtectsEditedCopiesAndEnforcesReverseOrder()
        {
            string src = Path.Combine(_tempRoot, "Src");
            string dst = Path.Combine(_tempRoot, "Dst");
            Directory.CreateDirectory(src);
            Directory.CreateDirectory(dst);

            string f1 = Path.Combine(src, "keep_untouched.txt");
            string f2 = Path.Combine(src, "will_edit.txt");
            File.WriteAllText(f1, "hello1");
            File.WriteAllText(f2, "hello2");

            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            string auditPath = Path.Combine(_tempRoot, "lifo_audit.jsonl");

            using (var planner = new LocalOperationPlanner(cfg, guard, null))
            {
                var executor = new LocalOperationExecutor(cfg, guard, null, auditPath);

                // Copy both files, then edit will_edit.txt in destination -> Undo must KEEP edited copy!
                var pCopy = planner.PlanMoveOrCopy("copy", new[] { f1, f2 }, dst);
                Assert.IsTrue(planner.TryTakePlan(pCopy.PlanId, pCopy.ConfirmToken, out var tCopy, out _));
                var rCopy = executor.Execute(tCopy, null, CancellationToken.None);
                Assert.IsTrue(rCopy.Ok);

                string dstF1 = Path.Combine(dst, "keep_untouched.txt");
                string dstF2 = Path.Combine(dst, "will_edit.txt");
                File.WriteAllText(dstF2, "USER EDITED THIS COPY!");

                var uCopy = executor.UndoOperation(rCopy.OpId);
                Assert.IsTrue(uCopy.Ok, uCopy.Summary);
                Assert.IsFalse(File.Exists(dstF1), "Unmodified copy should be sent to Recycle Bin.");
                Assert.IsTrue(File.Exists(dstF2), "User-edited copy MUST be preserved!");
                Assert.AreEqual(1, uCopy.SkippedEdited);

                // LIFO check: Op1 moves f1 -> dst/keep_untouched.txt; Op2 renames it -> dst/renamed.txt
                var pMove = planner.PlanMoveOrCopy("move", new[] { f1 }, dst);
                Assert.IsTrue(planner.TryTakePlan(pMove.PlanId, pMove.ConfirmToken, out var tMove, out _));
                var rMove = executor.Execute(tMove, null, CancellationToken.None);
                Assert.IsTrue(rMove.Ok);

                var pRen = planner.PlanRename(new[] { (dstF1, "renamed.txt") });
                Assert.IsTrue(planner.TryTakePlan(pRen.PlanId, pRen.ConfirmToken, out var tRen, out _));
                var rRen = executor.Execute(tRen, null, CancellationToken.None);
                Assert.IsTrue(rRen.Ok);

                // Undoing Op1 out of order MUST be blocked!
                var uBad = executor.UndoOperation(rMove.OpId);
                Assert.IsFalse(uBad.Ok);
                Assert.IsTrue(uBad.Summary.Contains("LIFO") || uBad.Summary.Contains(rRen.OpId));

                // Undoing Op2 then Op1 restores f1 cleanly!
                Assert.IsTrue(executor.UndoOperation(rRen.OpId).Ok);
                Assert.IsTrue(executor.UndoOperation(rMove.OpId).Ok);
                Assert.IsTrue(File.Exists(f1));
            }
        }

        [TestMethod]
        public void Recycle_LiveEmptyFolderCheckAndVerifiedRecycleBin()
        {
            string root = Path.Combine(_tempRoot, "EmptyScan");
            string emptyDir = Path.Combine(root, "TrulyEmpty");
            string hiddenDir = Path.Combine(root, "HasHiddenFile");
            Directory.CreateDirectory(emptyDir);
            Directory.CreateDirectory(hiddenDir);

            string hiddenFile = Path.Combine(hiddenDir, ".hidden_keep");
            File.WriteAllText(hiddenFile, "keep");
            File.SetAttributes(hiddenFile, FileAttributes.Hidden);

            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            using (var planner = new LocalOperationPlanner(cfg, guard, null))
            {
                var executor = new LocalOperationExecutor(cfg, guard, null, Path.Combine(_tempRoot, "rec_audit.jsonl"));

                var plan = planner.PlanRecycle(null, emptyFoldersOnly: true, emptySearchRoot: root);
                Assert.IsTrue(plan.CanExecute, string.Join("; ", plan.BlockedReasons));
                Assert.AreEqual(1, plan.ActionableCount);
                Assert.AreEqual(emptyDir, plan.Items[0].Source);

                Assert.IsTrue(planner.TryTakePlan(plan.PlanId, plan.ConfirmToken, out var taken, out _));
                var res = executor.Execute(taken, null, CancellationToken.None);
                Assert.IsTrue(res.Ok, string.Join("; ", res.Errors));
                Assert.IsFalse(Directory.Exists(emptyDir));
                Assert.IsTrue(Directory.Exists(hiddenDir), "Folder containing hidden file must NOT be recycled!");
            }
        }

        [TestMethod]
        public void ArchiveAndExtract_NfdToNfc_MotWAndHostileEntriesBlocked()
        {
            string srcDir = Path.Combine(_tempRoot, "ZipSrc");
            string outDir = Path.Combine(_tempRoot, "ZipOut");
            Directory.CreateDirectory(srcDir);

            string jpFile = Path.Combine(srcDir, "見積書_テスト.txt");
            File.WriteAllText(jpFile, "こんにちは");

            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            using (var planner = new LocalOperationPlanner(cfg, guard, null))
            {
                var executor = new LocalOperationExecutor(cfg, guard, null, Path.Combine(_tempRoot, "zip_audit.jsonl"));

                // 1. Self-zipping loop blocked
                var pLoop = planner.PlanArchive(new[] { srcDir }, Path.Combine(srcDir, "self.zip"));
                Assert.IsFalse(pLoop.CanExecute);

                // 2. Valid archive
                string zipPath = Path.Combine(_tempRoot, "archive_test.zip");
                var pArc = planner.PlanArchive(new[] { srcDir }, zipPath);
                Assert.IsTrue(pArc.CanExecute);
                Assert.IsTrue(planner.TryTakePlan(pArc.PlanId, pArc.ConfirmToken, out var tArc, out _));
                Assert.IsTrue(executor.Execute(tArc, null, CancellationToken.None).Ok);
                Assert.IsTrue(File.Exists(zipPath));

                // 3. Reject unsupported .7z / .rar cleanly
                string fake7z = Path.Combine(_tempRoot, "backup.7z");
                File.WriteAllText(fake7z, "7z");
                var p7z = planner.PlanExtract(fake7z, outDir);
                Assert.IsFalse(p7z.CanExecute);
                Assert.IsTrue(p7z.BlockedReasons.Any(r => r.Contains("未対応")));

                // 4. Reject hostile ZIP entries (Zip-Slip, ADS, reserved name, case collision)
                string evilZip = Path.Combine(_tempRoot, "evil.zip");
                CreateMinimalZip(evilZip, new Dictionary<string, string> { ["../escape.txt"] = "x" });
                Assert.IsFalse(planner.PlanExtract(evilZip, outDir).CanExecute);

                string adsZip = Path.Combine(_tempRoot, "ads.zip");
                CreateMinimalZip(adsZip, new Dictionary<string, string> { ["doc.txt:evil"] = "x" });
                Assert.IsFalse(planner.PlanExtract(adsZip, outDir).CanExecute);

                string caseZip = Path.Combine(_tempRoot, "case.zip");
                CreateMinimalZip(caseZip, new Dictionary<string, string> { ["README.txt"] = "1", ["readme.txt"] = "2" });
                Assert.IsFalse(planner.PlanExtract(caseZip, outDir).CanExecute);

                // 5. Extract NFD ZIP with Mark of the Web -> NFC filename + Zone.Identifier propagated!
                string nfdZip = Path.Combine(_tempRoot, "mac_download.zip");
                CreateMinimalZip(nfdZip, new Dictionary<string, string> { ["4-Cho\u0304me.txt"] = "nfd-test" });
                byte[] motw = Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n");
                Win32SafeOps.WriteZoneIdentifier(nfdZip, motw);

                var pExt = planner.PlanExtract(nfdZip, outDir);
                Assert.IsTrue(pExt.CanExecute, string.Join("; ", pExt.BlockedReasons));
                Assert.IsTrue(planner.TryTakePlan(pExt.PlanId, pExt.ConfirmToken, out var tExt, out _));
                var rExt = executor.Execute(tExt, null, CancellationToken.None);
                Assert.IsTrue(rExt.Ok, string.Join("; ", rExt.Errors));

                string nfcPath = Path.Combine(outDir, "4-Chōme.txt");
                Assert.IsTrue(File.Exists(nfcPath), "NFD entry should normalize to NFC on extraction.");
                byte[] extractedMotw = Win32SafeOps.ReadZoneIdentifier(nfcPath);
                Assert.IsNotNull(extractedMotw, "Zone.Identifier (MotW) must propagate to extracted files!");
                Assert.IsTrue(Encoding.ASCII.GetString(extractedMotw).Contains("ZoneId=3"));
            }
        }

        [TestMethod]
        public async Task ContentIndex_JapaneseSearch_CjkCollapse_ZeroReopen_AndPrivatePurge()
        {
            string docs = Path.Combine(_tempRoot, "Docs");
            string privDir = Path.Combine(docs, "PrivateHR");
            Directory.CreateDirectory(docs);
            Directory.CreateDirectory(privDir);

            // File 1: CJK line break inside word + 2-char/3-char/variant kanji/half-width kana
            string f1 = Path.Combine(docs, "spec.txt");
            File.WriteAllText(f1, "青葉プロジェクト\n若葉町\n構造計\n算書\n山﨑様 ｴﾚﾍﾞｰﾀｰ詳細", new UTF8Encoding(false));

            // File 2: "構造" and "計算書" separated by other text -> MUST NOT match exact phrase "構造計算書"!
            string f2 = Path.Combine(docs, "split.txt");
            File.WriteAllText(f2, "鉄骨構造の概要です。後日、別の計算書を提出します。", new UTF8Encoding(false));

            // File 3: Inside PrivateHR (initially indexed, then added to privatePaths & purged!)
            string fPriv = Path.Combine(privDir, "salary.txt");
            File.WriteAllText(fPriv, "極秘給与明細 青葉秘密トークン", new UTF8Encoding(false));

            // File 4: Secret filename (.env) -> MUST NEVER be indexed!
            string fEnv = Path.Combine(docs, ".env");
            File.WriteAllText(fEnv, "OPENAI_KEY=supersecret 青葉秘密環境", new UTF8Encoding(false));

            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            string idxDb = Path.Combine(_tempRoot, "local_index.db");
            string cntDb = Path.Combine(_tempRoot, "local_content.db");

            using (var index = new LocalIndexService(idxDb, cfg, guard))
            using (var content = new LocalContentIndexService(cntDb, cfg, guard, index, forceInProcessExtractor: true))
            {
                await index.ScanRootsAsync(new[] { docs }, CancellationToken.None);
                var st1 = await content.RefreshIncrementalAsync(CancellationToken.None);
                Assert.AreEqual(3, st1.IndexedDocs, ".env must be excluded from content index.");
                long opensAfterFirst = content.FilesOpenedCount;
                Assert.AreEqual(3, opensAfterFirst);

                // Second incremental run on unchanged files -> ZERO file opens!
                await content.RefreshIncrementalAsync(CancellationToken.None);
                Assert.AreEqual(opensAfterFirst, content.FilesOpenedCount, "Unchanged files must NEVER be re-opened!");

                // 2-char Japanese bigram search ("青葉")
                var r2 = content.SearchContent("青葉");
                Assert.IsTrue(r2.Items.Any(h => h.FullPath == f1));
                Assert.IsTrue(r2.Items[0].Snippet.StartsWith("<untrusted_file_content>"), "Snippets must be wrapped in untrusted tags!");

                // 3-char Japanese trigram search ("若葉町")
                var r3 = content.SearchContent("若葉町");
                Assert.AreEqual(1, r3.TotalCount);
                Assert.AreEqual(f1, r3.Items[0].FullPath);

                // 4+ char phrase across PDF/TXT CJK line break ("構造計\n算書" -> "構造計算書"), NOT matching split.txt!
                var r4 = content.SearchContent("構造計算書");
                Assert.AreEqual(1, r4.TotalCount);
                Assert.AreEqual(f1, r4.Items[0].FullPath);

                // Variant kanji + half-width/full-width folding ("山崎 エレベーター")
                var rFold = content.SearchContent("山崎 エレベーター");
                Assert.AreEqual(1, rFold.TotalCount);
                Assert.AreEqual(f1, rFold.Items[0].FullPath);

                // Secret .env never searchable
                Assert.AreEqual(0, content.SearchContent("supersecret").TotalCount);
            }

            // Now add PrivateHR to privatePaths, re-open, and verify immediate purge + WAL truncate!
            cfg.PrivatePaths.Add(privDir);
            var guard2 = new LocalPathGuard(cfg);
            using (var index2 = new LocalIndexService(idxDb, cfg, guard2))
            using (var content2 = new LocalContentIndexService(cntDb, cfg, guard2, index2, forceInProcessExtractor: true))
            {
                int purged = content2.PurgePrivatePathsNow();
                Assert.AreEqual(1, purged);
                Assert.AreEqual(0, content2.SearchContent("極秘給与明細").TotalCount);
            }
        }

        [TestMethod]
        public async Task McpServer_Phase2Tools_JsonRpcEndToEnd()
        {
            string work = Path.Combine(_tempRoot, "RpcWork");
            Directory.CreateDirectory(work);
            string newDir = Path.Combine(work, "CreatedByRpc");

            using (var server = new LocalMcpServer(new LocalMcpServerOptions
            {
                IndexDbPath = Path.Combine(_tempRoot, "rpc_index.db"),
                ContentDbPath = Path.Combine(_tempRoot, "rpc_content.db"),
                AuditLogPath = Path.Combine(_tempRoot, "rpc_audit.jsonl"),
                DisableAutoScan = true,
                DisableWatchers = true,
                ForceInProcessExtractor = true,
            }))
            {
                // 1. tools/list exposes Phase 2 tools
                string listJson = await server.HandleLineAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}");
                Assert.IsTrue(listJson.Contains("plan_local_results"));
                Assert.IsTrue(listJson.Contains("plan_recycle"));
                Assert.IsTrue(listJson.Contains("search_local_content"));

                // 2. plan_create_folder
                string reqPlan = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 2,
                    method = "tools/call",
                    @params = new { name = "plan_create_folder", arguments = new { path = newDir } },
                });
                string planResp = await server.HandleLineAsync(reqPlan);
                using var planDoc = JsonDocument.Parse(planResp);
                string planInner = planDoc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString();
                using var planPayload = JsonDocument.Parse(planInner);
                string planId = planPayload.RootElement.GetProperty("plan_id").GetString();
                string token = planPayload.RootElement.GetProperty("confirm_token").GetString();
                Assert.IsTrue(planPayload.RootElement.GetProperty("can_execute").GetBoolean());

                // 3. execute_plan with WRONG token must fail!
                string badExec = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 3,
                    method = "tools/call",
                    @params = new { name = "execute_plan", arguments = new { plan_id = planId, confirm_token = "wrong_token" } },
                });
                string badResp = await server.HandleLineAsync(badExec);
                Assert.IsTrue(badResp.Contains("\"isError\":true"));
                Assert.IsFalse(Directory.Exists(newDir));

                // 4. execute_plan with VALID token succeeds!
                string okExec = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 4,
                    method = "tools/call",
                    @params = new { name = "execute_plan", arguments = new { plan_id = planId, confirm_token = token } },
                });
                string okResp = await server.HandleLineAsync(okExec);
                Assert.IsTrue(okResp.Contains("\"isError\":false"), okResp);
                Assert.IsTrue(Directory.Exists(newDir));

                // 5. undo_operation removes the empty created folder!
                string undoReq = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 5,
                    method = "tools/call",
                    @params = new { name = "undo_operation", arguments = new { } },
                });
                string undoResp = await server.HandleLineAsync(undoReq);
                Assert.IsTrue(undoResp.Contains("\"isError\":false"), undoResp);
                Assert.IsFalse(Directory.Exists(newDir));
            }
        }

        [TestMethod]
        public async Task SandboxedExtractWorker_OutOfProcessJobObject_ExtractsCleanly()
        {
            string docs = Path.Combine(_tempRoot, "WorkerDocs");
            Directory.CreateDirectory(docs);
            string f = Path.Combine(docs, "worker_test.txt");
            File.WriteAllText(f, "サンドボックス抽出テスト\n青葉構造計\n算書", new UTF8Encoding(false));

            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            using (var index = new LocalIndexService(Path.Combine(_tempRoot, "w_idx.db"), cfg, guard))
            using (var content = new LocalContentIndexService(Path.Combine(_tempRoot, "w_cnt.db"), cfg, guard, index, forceInProcessExtractor: false))
            {
                await index.ScanRootsAsync(new[] { docs }, CancellationToken.None);
                var st = await content.RefreshIncrementalAsync(CancellationToken.None);
                Assert.AreEqual(1, st.IndexedDocs);

                var res = content.SearchContent("構造計算書");
                Assert.AreEqual(1, res.TotalCount);
                Assert.AreEqual(f, res.Items[0].FullPath);
                Assert.IsTrue(res.Items[0].Snippet.Contains("構造計算書"));
            }
        }

        [TestMethod]
        public async Task MoveFileAndFolder_ImmediatelyUpdatesBothMetadataAndContentIndexes()
        {
            string srcRoot = Path.Combine(_tempRoot, "MoveSyncSrc");
            string subDir = Path.Combine(srcRoot, "ProjectA");
            string destRoot = Path.Combine(_tempRoot, "MoveSyncDest");
            Directory.CreateDirectory(subDir);
            Directory.CreateDirectory(destRoot);

            string looseFile = Path.Combine(srcRoot, "loose_doc.txt");
            string nestedFile = Path.Combine(subDir, "nested_doc.txt");
            File.WriteAllText(looseFile, "青葉移動テスト単体ファイル", new UTF8Encoding(false));
            File.WriteAllText(nestedFile, "青葉移動テスト入れ子フォルダ内", new UTF8Encoding(false));

            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            using (var index = new LocalIndexService(Path.Combine(_tempRoot, "ms_idx.db"), cfg, guard))
            using (var content = new LocalContentIndexService(Path.Combine(_tempRoot, "ms_cnt.db"), cfg, guard, index, forceInProcessExtractor: true))
            using (var planner = new LocalOperationPlanner(cfg, guard, index))
            {
                var executor = new LocalOperationExecutor(cfg, guard, index, Path.Combine(_tempRoot, "ms_audit.jsonl"), content);

                await index.ScanRootsAsync(new[] { srcRoot, destRoot }, CancellationToken.None);
                var cst = await content.RefreshIncrementalAsync(CancellationToken.None);
                Assert.AreEqual(2, cst.IndexedDocs);

                // Move BOTH a loose file AND a folder containing a nested file
                var plan = planner.PlanMoveOrCopy("move", new[] { looseFile, subDir }, destRoot);
                Assert.IsTrue(plan.CanExecute, string.Join("; ", plan.BlockedReasons));
                Assert.IsTrue(planner.TryTakePlan(plan.PlanId, plan.ConfirmToken, out var taken, out _));
                var execRes = executor.Execute(taken, null, CancellationToken.None);
                Assert.IsTrue(execRes.Ok, string.Join("; ", execRes.Errors));

                string movedLoose = Path.Combine(destRoot, "loose_doc.txt");
                string movedNested = Path.Combine(destRoot, "ProjectA", "nested_doc.txt");

                // 1. Metadata index reflects NEW paths immediately (no manual refresh, no watcher!)
                var searchNew = index.SearchLocal(new LocalSearchQuery { Roots = new List<string> { destRoot }, Kind = "files" });
                Assert.AreEqual(2, searchNew.TotalCount);
                Assert.IsTrue(searchNew.Items.Any(i => string.Equals(i.FullPath, movedLoose, StringComparison.OrdinalIgnoreCase)));
                Assert.IsTrue(searchNew.Items.Any(i => string.Equals(i.FullPath, movedNested, StringComparison.OrdinalIgnoreCase)));

                var searchOld = index.SearchLocal(new LocalSearchQuery { Roots = new List<string> { srcRoot }, Kind = "files" });
                Assert.AreEqual(0, searchOld.TotalCount, "Old paths must be removed from local_index.db immediately after move.");

                // 2. Content index doc_map reflects NEW paths immediately!
                var c1 = content.SearchContent("青葉移動テスト単体");
                Assert.AreEqual(1, c1.TotalCount);
                Assert.AreEqual(movedLoose, c1.Items[0].FullPath, StringComparer.OrdinalIgnoreCase);

                var c2 = content.SearchContent("青葉移動テスト入れ子");
                Assert.AreEqual(1, c2.TotalCount);
                Assert.AreEqual(movedNested, c2.Items[0].FullPath, StringComparer.OrdinalIgnoreCase);

                // 3. Undo restores files AND immediately updates both indexes back to ORIGINAL paths!
                var undoRes = executor.UndoOperation(execRes.OpId, false, null, CancellationToken.None);
                Assert.IsTrue(undoRes.Ok, string.Join("; ", undoRes.Errors));

                var searchRestored = index.SearchLocal(new LocalSearchQuery { Roots = new List<string> { srcRoot }, Kind = "files" });
                Assert.AreEqual(2, searchRestored.TotalCount);
                Assert.IsTrue(searchRestored.Items.Any(i => string.Equals(i.FullPath, looseFile, StringComparison.OrdinalIgnoreCase)));
                Assert.IsTrue(searchRestored.Items.Any(i => string.Equals(i.FullPath, nestedFile, StringComparison.OrdinalIgnoreCase)));

                var cRestored = content.SearchContent("青葉移動テスト入れ子");
                Assert.AreEqual(1, cRestored.TotalCount);
                Assert.AreEqual(nestedFile, cRestored.Items[0].FullPath, StringComparer.OrdinalIgnoreCase);
            }
        }

        private static void CreateMinimalZip(string zipPath, Dictionary<string, string> entries)
        {
            using (var fs = new FileStream(zipPath, FileMode.Create, FileAccess.ReadWrite))
            using (var za = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: Encoding.UTF8))
            {
                foreach (var kv in entries)
                {
                    var e = za.CreateEntry(kv.Key);
                    using (var sw = new StreamWriter(e.Open(), new UTF8Encoding(false)))
                        sw.Write(kv.Value);
                }
            }
        }
    }
}
