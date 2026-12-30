using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalFiles.Mcp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LocalFiles.Mcp.Tests
{
    [TestClass]
    public class Phase1Tests
    {
        private string _tempRoot;

        [TestInitialize]
        public void Setup()
        {
            SQLitePCL.Batteries_V2.Init();
            // Create test sandbox outside AppData (since AppData is Level B protected by LocalPathGuard!)
            string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            _tempRoot = Path.Combine(baseDir, "_LocalFilesMcpTest_" + Guid.NewGuid().ToString("N").Substring(0, 8));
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
        public void PathGuard_DrivePrefixNormalization_PreservesFullWidthColonInsideFolderName()
        {
            var guard = new LocalPathGuard();

            Assert.IsTrue(guard.TryNormalizeLocal("Ｃ：￥Temp￥01：Ａ.建築図面￥図面.pdf", out string norm, out string err), err);
            Assert.AreEqual(@"C:\Temp\01：Ａ.建築図面\図面.pdf", norm);
        }

        [TestMethod]
        public void PathGuard_RejectsUncAdminLoopbackTraversalAndTrailingDots()
        {
            var guard = new LocalPathGuard();

            Assert.IsFalse(guard.TryNormalizeLocal(@"\\NAS\共有\test.pdf", out _, out _));
            Assert.IsFalse(guard.TryNormalizeLocal(@"\\localhost\c$\Windows", out _, out _));
            Assert.IsFalse(guard.TryNormalizeLocal(@"C:\Users\..\Windows", out _, out _));
            Assert.IsFalse(guard.TryNormalizeLocal(@"C:\Temp\badname.", out _, out _));
            Assert.IsFalse(guard.TryNormalizeLocal(@"C:\Temp\file.txt:stream", out _, out _));
        }

        [TestMethod]
        public void PathGuard_LevelASplit_AllowsFilesInsideScreenshotsAndDocumentsWrite()
        {
            var guard = new LocalPathGuard();

            // Level B: Windows / Program Files (including 8.3 short name!) must be blocked
            Assert.IsFalse(guard.CheckMoveSourceAllowed(@"C:\Windows\System32\notepad.exe", out _, out _));
            Assert.IsFalse(guard.CheckMoveSourceAllowed(@"C:\PROGRA~1", out _, out _));
            Assert.IsFalse(guard.CheckWriteDestinationAllowed(@"C:\Windows\Temp\evil.txt", out _, out _));

            // Level B: writing into Documents\ MUST be allowed (blockAncestors: false on write dest!)
            string docs = Win32Native.GetKnownFolderPath(Win32Native.FOLDERID_Documents);
            if (!string.IsNullOrEmpty(docs))
            {
                Assert.IsTrue(guard.CheckWriteDestinationAllowed(Path.Combine(docs, "PDF整理"), out _, out string wErr), wErr);
                // Moving Documents itself (Level A) is blocked
                Assert.IsFalse(guard.CheckMoveSourceAllowed(docs, out _, out _));
            }

            // Moving a temp file inside a normal folder is allowed
            string userFile = Path.Combine(_tempRoot, "sample.pdf");
            File.WriteAllText(userFile, "hello");
            Assert.IsTrue(guard.CheckMoveSourceAllowed(userFile, out _, out string mErr), mErr);
        }

        [TestMethod]
        public void ReparseTagAllowlist_IsFailClosed()
        {
            // Cloud tags (OneDrive / Dropbox / Google Drive) + Dedup -> ALLOWED
            Assert.IsTrue(Win32Native.IsAllowedWalkReparseTag(0x9000001Au));
            Assert.IsTrue(Win32Native.IsAllowedWalkReparseTag(0x9000101Au));
            Assert.IsTrue(Win32Native.IsAllowedWalkReparseTag(0x9000F01Au));
            Assert.IsTrue(Win32Native.IsAllowedWalkReparseTag(Win32Native.IO_REPARSE_TAG_DEDUP));

            // Symlinks, junctions, app aliases, WSL LX_SYMLINK, unknown, unreadable (0) -> BLOCKED
            Assert.IsFalse(Win32Native.IsAllowedWalkReparseTag(0));
            Assert.IsFalse(Win32Native.IsAllowedWalkReparseTag(Win32Native.IO_REPARSE_TAG_SYMLINK));
            Assert.IsFalse(Win32Native.IsAllowedWalkReparseTag(Win32Native.IO_REPARSE_TAG_MOUNT_POINT));
            Assert.IsFalse(Win32Native.IsAllowedWalkReparseTag(Win32Native.IO_REPARSE_TAG_APPEXECLINK));
            Assert.IsFalse(Win32Native.IsAllowedWalkReparseTag(0xA000001Du)); // LX_SYMLINK
            Assert.IsFalse(Win32Native.IsAllowedWalkReparseTag(0x80001234u)); // Unknown
        }

        [TestMethod]
        public void TextFolding_FoldBeforeEscapeAndVariantKanjiAndNfd()
        {
            // Variant kanji + half-width kana + NFD + full-width space
            Assert.AreEqual(TextFolding.FoldForSearch("山崎"), TextFolding.FoldForSearch("山﨑"));
            Assert.AreEqual(TextFolding.FoldForSearch("エレベーター"), TextFolding.FoldForSearch("ｴﾚﾍﾞｰﾀｰ"));
            Assert.AreEqual(TextFolding.FoldForSearch("ガ"), TextFolding.FoldForSearch("カ\u3099"));
            Assert.AreEqual(TextFolding.FoldForSearch("見積書 確認"), TextFolding.FoldForSearch("見積書　確認"));

            // Fold BEFORE escape: ５０％ -> 50% -> 50\% and ＿ -> _ -> \_
            Assert.AreEqual(@"50\%", TextFolding.FoldAndEscapeLike("５０％"));
            Assert.AreEqual(@"a\_b", TextFolding.FoldAndEscapeLike("a＿b"));

            // Bidi escaping
            string spoof = "invoice\u202egpj.exe";
            string escaped = TextFolding.EscapeBidi(spoof);
            Assert.IsTrue(escaped.Contains("[U+202E]"));
        }

        [TestMethod]
        public void FilenameDateParser_StrictReiwa_IgnoresRevisionNumbers()
        {
            Assert.IsTrue(TextFolding.TryParseFilenameDate("230415_意匠図.pdf", out DateTime d1));
            Assert.AreEqual(new DateTime(2023, 4, 15), d1.Date);

            Assert.IsTrue(TextFolding.TryParseFilenameDate("令和元年5月1日_契約書.pdf", out DateTime d2));
            Assert.AreEqual(new DateTime(2019, 5, 1), d2.Date);

            Assert.IsTrue(TextFolding.TryParseFilenameDate("R8.04_見積書.xlsx", out DateTime d3));
            Assert.AreEqual(new DateTime(2026, 4, 1), d3.Date);

            Assert.IsTrue(TextFolding.TryParseFilenameDate("H23.08_図面.pdf", out DateTime d4));
            Assert.AreEqual(new DateTime(2011, 8, 1), d4.Date);

            // Must NOT misparse drawing revision numbers or invalid dates!
            Assert.IsFalse(TextFolding.TryParseFilenameDate("構造図_R2.pdf", out _));
            Assert.IsFalse(TextFolding.TryParseFilenameDate("R00000_draft.pdf", out _));
            Assert.IsFalse(TextFolding.TryParseFilenameDate("230230_invalid_feb30.pdf", out _));
        }

        [TestMethod]
        public async Task IndexService_NfkcSiblingsCoexist_ContextualSkips_AndStalePruning()
        {
            string scanDir = Path.Combine(_tempRoot, "Work");
            string dbPath = Path.Combine(_tempRoot, "index.db");
            Directory.CreateDirectory(scanDir);

            // Two NTFS-distinct files that fold identically under NFKC (v10 #2: must BOTH survive!)
            string halfWidth = Path.Combine(scanDir, "ｴﾚﾍﾞｰﾀｰ詳細図.pdf");
            string fullWidth = Path.Combine(scanDir, "エレベーター詳細図.pdf");
            string percentFile = Path.Combine(scanDir, "進捗50%_報告.pdf");
            string falsePercentFile = Path.Combine(scanDir, "進捗500_報告.pdf");
            string realLargeTmp = Path.Combine(scanDir, "fine_tune_dataset_part_01.tmp");
            string lockFile = Path.Combine(scanDir, "~$見積書.xlsx");
            string inProgress = Path.Combine(scanDir, "download.crdownload");

            File.WriteAllText(halfWidth, "a");
            File.WriteAllText(fullWidth, "b");
            File.WriteAllText(percentFile, "c");
            File.WriteAllText(falsePercentFile, "d");
            File.WriteAllBytes(realLargeTmp, new byte[8192]); // > 4KB real data .tmp must NOT be hidden!
            File.WriteAllText(lockFile, "lock");
            File.WriteAllText(inProgress, "part");

            // Contextual skips:
            // 1) User's own Library\ folder (NO Assets/ProjectSettings) -> MUST be indexed!
            string userLib = Path.Combine(scanDir, "Library");
            Directory.CreateDirectory(userLib);
            File.WriteAllText(Path.Combine(userLib, "my_book.pdf"), "book");

            // 2) Unity project's Library\ folder (WITH Assets\ + ProjectSettings\) -> MUST be skipped!
            string unityDir = Path.Combine(scanDir, "MyUnityGame");
            Directory.CreateDirectory(Path.Combine(unityDir, "Assets"));
            Directory.CreateDirectory(Path.Combine(unityDir, "ProjectSettings"));
            Directory.CreateDirectory(Path.Combine(unityDir, "Library"));
            File.WriteAllText(Path.Combine(unityDir, "Library", "cache.bin"), "cache");

            // 3) Venv named rag-env\ detected by pyvenv.cfg -> MUST be skipped!
            string venvDir = Path.Combine(scanDir, "rag-env");
            Directory.CreateDirectory(venvDir);
            File.WriteAllText(Path.Combine(venvDir, "pyvenv.cfg"), "home = C:\\Python");
            File.WriteAllText(Path.Combine(venvDir, "site.py"), "x");

            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            using (var idx = new LocalIndexService(dbPath, cfg, guard))
            {
                await idx.ScanRootsAsync(new[] { scanDir }, CancellationToken.None);

                // Both half-width & full-width siblings indexed and found together!
                var elev = idx.SearchLocal(new LocalSearchQuery { Roots = new List<string> { scanDir }, NameContains = "エレベーター" });
                Assert.AreEqual(2, elev.TotalCount, "Both ｴﾚﾍﾞｰﾀｰ and エレベーター siblings must coexist; got " + elev.TotalCount);

                // Fold-before-escape: ５０％ matches 50% ONLY, NOT 500!
                var pct = idx.SearchLocal(new LocalSearchQuery { Roots = new List<string> { scanDir }, NameContains = "５０％" });
                Assert.AreEqual(1, pct.TotalCount);
                Assert.IsTrue(pct.Items[0].Name.Contains("50%"));

                // Large real .tmp kept; ~$ lock & .crdownload skipped
                var tmpRes = idx.SearchLocal(new LocalSearchQuery { Roots = new List<string> { scanDir }, NameContains = "fine_tune" });
                Assert.AreEqual(1, tmpRes.TotalCount);
                Assert.AreEqual(0, idx.SearchLocal(new LocalSearchQuery { Roots = new List<string> { scanDir }, NameContains = "~$" }).TotalCount);
                Assert.AreEqual(0, idx.SearchLocal(new LocalSearchQuery { Roots = new List<string> { scanDir }, NameContains = "download" }).TotalCount);

                // Contextual Library\ skip: user's Library\my_book.pdf indexed; Unity Library\cache.bin skipped
                Assert.AreEqual(1, idx.SearchLocal(new LocalSearchQuery { Roots = new List<string> { scanDir }, NameContains = "my_book" }).TotalCount);
                Assert.AreEqual(0, idx.SearchLocal(new LocalSearchQuery { Roots = new List<string> { scanDir }, NameContains = "cache.bin" }).TotalCount);

                // pyvenv.cfg venv skipped
                Assert.AreEqual(0, idx.SearchLocal(new LocalSearchQuery { Roots = new List<string> { scanDir }, NameContains = "site.py" }).TotalCount);

                // Stale-row pruning: delete a file and re-scan -> pruned cleanly!
                File.Delete(falsePercentFile);
                await idx.ScanRootsAsync(new[] { scanDir }, CancellationToken.None);
                Assert.AreEqual(0, idx.SearchLocal(new LocalSearchQuery { Roots = new List<string> { scanDir }, NameContains = "500" }).TotalCount);
            }
        }

        [TestMethod]
        public async Task IndexService_CollapsesLargeHomogeneousFolderRuns_AndHidesPrivatePaths()
        {
            string scanDir = Path.Combine(_tempRoot, "Bulk");
            string lawDir = Path.Combine(scanDir, "all_xml");
            string privDir = Path.Combine(scanDir, "HR_Payslips");
            string dbPath = Path.Combine(_tempRoot, "bulk.db");
            Directory.CreateDirectory(lawDir);
            Directory.CreateDirectory(privDir);

            for (int i = 0; i < 115; i++)
                Directory.CreateDirectory(Path.Combine(lawDir, $"law_{i:D4}"));

            string secretFile = Path.Combine(privDir, "2026_給与明細_20,500,000.pdf");
            File.WriteAllText(secretFile, "secret");

            var cfg = new LocalMcpConfig { PrivatePaths = new List<string> { privDir } };
            var guard = new LocalPathGuard(cfg);
            using (var idx = new LocalIndexService(dbPath, cfg, guard))
            {
                await idx.ScanRootsAsync(new[] { scanDir }, CancellationToken.None);

                // Homogeneous >100 sibling folders collapse into 1 summary row
                var folders = idx.SearchLocal(new LocalSearchQuery
                {
                    Roots = new List<string> { lawDir },
                    Kind = "folders",
                    Limit = 50,
                });
                Assert.AreEqual(1, folders.TotalCount);
                Assert.IsTrue(folders.Items[0].IsCollapsedGroup);
                Assert.AreEqual(115, folders.Items[0].CollapsedCount);

                // Private path completely hidden from search_local
                var privRes = idx.SearchLocal(new LocalSearchQuery
                {
                    Roots = new List<string> { scanDir },
                    NameContains = "給与明細",
                });
                Assert.AreEqual(0, privRes.TotalCount);
            }
        }

        [TestMethod]
        public async Task McpServer_EndToEnd_JsonRpc_SearchSnapshotAndPrivacyMask()
        {
            string scanDir = Path.Combine(_tempRoot, "RpcWork");
            string privDir = Path.Combine(scanDir, "Private");
            string dbPath = Path.Combine(_tempRoot, "rpc.db");
            string cfgPath = Path.Combine(_tempRoot, "cfg.json");
            Directory.CreateDirectory(scanDir);
            Directory.CreateDirectory(privDir);

            string pdf = Path.Combine(scanDir, "2026-12-01_構造図.pdf");
            File.WriteAllText(pdf, "pdfdata");
            string privFile = Path.Combine(privDir, "secret_salary.pdf");
            File.WriteAllText(privFile, "secret");

            File.WriteAllText(cfgPath, JsonSerializer.Serialize(new LocalMcpConfig
            {
                PrivatePaths = new List<string> { privDir },
            }));

            using (var server = new LocalMcpServer(new LocalMcpServerOptions
            {
                ConfigPath = cfgPath,
                IndexDbPath = dbPath,
                DisableAutoScan = true,
                DisableWatchers = true,
            }))
            {
                // 1. initialize
                string initResp = await server.HandleLineAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}");
                Assert.IsTrue(initResp.Contains("LocalFiles.Mcp"));

                // 2. refresh_local_index on scanDir
                string refReq = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 2,
                    method = "tools/call",
                    @params = new { name = "refresh_local_index", arguments = new { path = scanDir } },
                });
                string refResp = await server.HandleLineAsync(refReq);
                using (var refDoc = JsonDocument.Parse(refResp))
                {
                    string refInner = refDoc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString();
                    Assert.IsTrue(refInner.Contains("\"ok\":true"), refInner);
                }

                // 3. search_local
                string searchReq = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 3,
                    method = "tools/call",
                    @params = new
                    {
                        name = "search_local",
                        arguments = new { roots = new[] { scanDir }, types = new[] { "PDF" } },
                    },
                });
                string searchResp = await server.HandleLineAsync(searchReq);
                using (var outer = JsonDocument.Parse(searchResp))
                {
                    string innerText = outer.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString();
                    using (var inner = JsonDocument.Parse(innerText))
                    {
                        Assert.AreEqual(1, inner.RootElement.GetProperty("total_count").GetInt32());
                        string snapId = inner.RootElement.GetProperty("snapshot_id").GetString();
                        Assert.IsFalse(string.IsNullOrEmpty(snapId));

                        // 4. get_file_info via snapshot_id + source_index
                        string infoReq = JsonSerializer.Serialize(new
                        {
                            jsonrpc = "2.0",
                            id = 4,
                            method = "tools/call",
                            @params = new { name = "get_file_info", arguments = new { snapshot_id = snapId, source_index = 1 } },
                        });
                        string infoResp = await server.HandleLineAsync(infoReq);
                        Assert.IsTrue(infoResp.Contains("構造図.pdf"), infoResp);
                    }
                }

                // 5. Private path access rejected with #P1 placeholder (never leaks filename!)
                string privReq = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 5,
                    method = "tools/call",
                    @params = new { name = "get_file_info", arguments = new { path = privFile } },
                });
                string privResp = await server.HandleLineAsync(privReq);
                Assert.IsTrue(privResp.Contains("#P1"), privResp);
                Assert.IsFalse(privResp.Contains("secret_salary"), privResp);
            }
        }
    }
}
