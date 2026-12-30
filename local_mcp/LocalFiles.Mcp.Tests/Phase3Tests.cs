using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalFiles.Mcp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LocalFiles.Mcp.Tests
{
    [TestClass]
    public class Phase3Tests
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

        private string _tempRoot;

        [TestInitialize]
        public void Setup()
        {
            SQLitePCL.Batteries_V2.Init();
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            _tempRoot = Path.Combine(baseDir, "_LocalFilesMcpP3_" + Guid.NewGuid().ToString("N").Substring(0, 8));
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
        public async Task ProjectDetection_Priority1To8_UnityInGit_Mixed_Dataset_LoosePyAndObsidian()
        {
            string ws = Path.Combine(_tempRoot, "Workspace");
            Directory.CreateDirectory(ws);

            // 1. Unity inside a Git repo with generated .sln/.csproj -> MUST be "unity", inner PNG hidden from broad search!
            string unityDir = Path.Combine(ws, "MyUnityGame");
            Directory.CreateDirectory(Path.Combine(unityDir, ".git"));
            Directory.CreateDirectory(Path.Combine(unityDir, "Assets", "Textures"));
            Directory.CreateDirectory(Path.Combine(unityDir, "ProjectSettings"));
            File.WriteAllText(Path.Combine(unityDir, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 2022.3");
            File.WriteAllText(Path.Combine(unityDir, "MyUnityGame.sln"), "sln");
            File.WriteAllText(Path.Combine(unityDir, "Assembly-CSharp.csproj"), "<Project/>");
            File.WriteAllText(Path.Combine(unityDir, "Assets", "Textures", "grass.png"), "png");

            // 2. Mixed C# + C++ solution with .slnx -> MUST be "mixed" (matches BOTH csharp & cpp!)
            string mixedDir = Path.Combine(ws, "Algorithms");
            Directory.CreateDirectory(mixedDir);
            File.WriteAllText(Path.Combine(mixedDir, "Algorithms.slnx"), "<Solution/>");
            File.WriteAllText(Path.Combine(mixedDir, "Algorithms.csproj"), "<Project/>");
            File.WriteAllText(Path.Combine(mixedDir, "Algorithms.vcxproj"), "<Project/>");

            // 3. Manifest Python project vs Loose .py scripts + data (DataScapping must NOT hide its data!)
            string pyDir = Path.Combine(ws, "PyTool");
            Directory.CreateDirectory(pyDir);
            File.WriteAllText(Path.Combine(pyDir, "pyproject.toml"), "[project]");
            File.WriteAllText(Path.Combine(pyDir, "main.py"), "print(1)");

            string looseDir = Path.Combine(ws, "DataScapping");
            Directory.CreateDirectory(looseDir);
            for (int i = 0; i < 5; i++) File.WriteAllText(Path.Combine(looseDir, $"scrape_{i}.py"), "pass");
            string looseJson = Path.Combine(looseDir, "result_data.json");
            File.WriteAllText(looseJson, "{}");

            // 4. YOLO Dataset -> MUST be "dataset", inner PNG hidden from broad PNG search!
            string dsDir = Path.Combine(ws, "FloorPlan_YOLOv8");
            Directory.CreateDirectory(Path.Combine(dsDir, "images"));
            Directory.CreateDirectory(Path.Combine(dsDir, "labels"));
            File.WriteAllText(Path.Combine(dsDir, "data.yaml"), "nc: 5");
            File.WriteAllText(Path.Combine(dsDir, "images", "frame001.png"), "png");

            // 5. Obsidian Vault containing .obsidian\snippets\Test.slnx -> MUST stay "library" (NOT csharp!)
            string obsDir = Path.Combine(ws, "ObsidianVault");
            Directory.CreateDirectory(Path.Combine(obsDir, ".obsidian", "snippets"));
            File.WriteAllText(Path.Combine(obsDir, ".obsidian", "snippets", "Test.slnx"), "<Solution/>");
            File.WriteAllText(Path.Combine(obsDir, "note.md"), "# Note");

            // 6. Git worktree (.git as a FILE!) -> MUST be "git"
            string wtDir = Path.Combine(ws, "WorktreeRepo");
            Directory.CreateDirectory(wtDir);
            File.WriteAllText(Path.Combine(wtDir, ".git"), "gitdir: ../main/.git/worktrees/wt");
            File.WriteAllText(Path.Combine(wtDir, "README.md"), "hello");

            // 7. Standalone user PNG outside any project -> MUST appear in broad PNG search!
            string userPng = Path.Combine(ws, "photo.png");
            File.WriteAllText(userPng, "real photo");

            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            using (var index = new LocalIndexService(Path.Combine(_tempRoot, "p3_idx.db"), cfg, guard))
            using (var planner = new LocalOperationPlanner(cfg, guard, index))
            {
                await index.ScanRootsAsync(new[] { ws }, CancellationToken.None);

                // Verify all 6 project/dataset/library classifications
                var allProjs = index.SearchLocal(new LocalSearchQuery { Kind = "projects", Limit = 50 });
                var byName = allProjs.Items.ToDictionary(i => i.Name, i => i.ProjectType, StringComparer.OrdinalIgnoreCase);
                // BUG-05: library/dataset are excluded from default kind=projects; fetch them explicitly.
                Assert.IsFalse(byName.ContainsKey("ObsidianVault") || byName.ContainsKey("FloorPlan_YOLOv8"), "default projects must exclude library/dataset");
                foreach (var pt in new[] { "library", "dataset" })
                    foreach (var h in index.SearchLocal(new LocalSearchQuery { Kind = "projects", ProjectType = pt, Limit = 50 }).Items)
                        byName[h.Name] = h.ProjectType;

                Assert.AreEqual("unity", byName["MyUnityGame"]);
                Assert.AreEqual("mixed", byName["Algorithms"]);
                Assert.AreEqual("python", byName["PyTool"]);
                Assert.AreEqual("dataset", byName["FloorPlan_YOLOv8"]);
                Assert.AreEqual("library", byName["ObsidianVault"]);
                Assert.AreEqual("git", byName["WorktreeRepo"]);
                Assert.IsFalse(byName.ContainsKey("DataScapping"), "Loose .py scripts must NOT hide sibling data as a project!");

                // Mixed matches BOTH csharp and cpp queries!
                var csHits = index.SearchLocal(new LocalSearchQuery { Kind = "projects", ProjectType = "csharp" });
                Assert.IsTrue(csHits.Items.Any(i => i.Name == "Algorithms"));
                var cppHits = index.SearchLocal(new LocalSearchQuery { Kind = "projects", ProjectType = "cpp" });
                Assert.IsTrue(cppHits.Items.Any(i => i.Name == "Algorithms"));

                // Broad PNG search excludes Unity Assets & YOLO Dataset frames, returns ONLY user photo.png!
                var pngHits = index.SearchLocal(new LocalSearchQuery { Kind = "files", Types = new List<string> { "PNG" } });
                Assert.AreEqual(1, pngHits.TotalCount);
                Assert.AreEqual(userPng, pngHits.Items[0].FullPath);

                // Loose DataScapping JSON remains visible in broad file search!
                var jsonHits = index.SearchLocal(new LocalSearchQuery { Kind = "files", Types = new List<string> { "JSON" } });
                Assert.IsTrue(jsonHits.Items.Any(i => i.FullPath == looseJson));

                // group_by: "project_type" puts Unity -> Unity\ and Mixed -> Mixed\
                string dest = Path.Combine(_tempRoot, "OrganizedProjects");
                Directory.CreateDirectory(dest);
                var plan = planner.PlanMoveOrCopy("move", new[] { unityDir, mixedDir }, dest, groupBy: "project_type");
                Assert.IsTrue(plan.CanExecute);
                Assert.AreEqual(Path.Combine(dest, "Unity", "MyUnityGame"), plan.Items[0].Destination);
                Assert.AreEqual(Path.Combine(dest, "CSharp_Cpp", "Algorithms"), plan.Items[1].Destination);
            }
        }

        [TestMethod]
        public void Analysis_DuplicatesHardlink_CleanupZoneId_CompareNfc_AndPreviewSecrets()
        {
            string work = Path.Combine(_tempRoot, "Analysis");
            string dirA = Path.Combine(work, "FolderA");
            string dirB = Path.Combine(work, "FolderB");
            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);

            // 1. Duplicates + NTFS Hardlink dedup
            string orig = Path.Combine(dirA, "spec.bin");
            string dupCopy = Path.Combine(dirB, "spec (1).bin");
            string hardlink = Path.Combine(dirA, "spec_hardlink.bin");
            byte[] payload = Enumerable.Range(0, 4096).Select(i => (byte)(i % 251)).ToArray();
            File.WriteAllBytes(orig, payload);
            File.WriteAllBytes(dupCopy, payload);
            bool hlOk = CreateHardLinkW(hardlink, orig, IntPtr.Zero);

            // 2. Cleanup candidates: downloaded installer (ZoneId=3) vs local build output (no ZoneId)
            string webSetup = Path.Combine(dirA, "7z2605-x64.exe");
            string mySetup = Path.Combine(dirA, "NASAPPHR_Setup_1.2.0.exe");
            // Minimal PE stub: "MZ", e_lfanew = 0x80, "PE\0\0" at 0x80 (installers now require a real PE signature)
            var pe = new byte[0x100];
            pe[0] = (byte)'M'; pe[1] = (byte)'Z';
            BitConverter.GetBytes(0x80).CopyTo(pe, 0x3C);
            pe[0x80] = (byte)'P'; pe[0x81] = (byte)'E';
            File.WriteAllBytes(webSetup, pe);
            File.WriteAllText(mySetup, "local-inno-setup-binary-data-2");
            Win32SafeOps.WriteZoneIdentifier(webSetup, Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n"));

            // Archive + folder pair (backup newer than folder!)
            string projFolder = Path.Combine(dirA, "DataScapping");
            Directory.CreateDirectory(projFolder);
            File.WriteAllText(Path.Combine(projFolder, "a.txt"), "old");
            Directory.SetLastWriteTimeUtc(projFolder, DateTime.UtcNow.AddDays(-10));
            string backup7z = Path.Combine(dirA, "DataScapping.7z");
            File.WriteAllText(backup7z, "backup");

            // 3. Compare folders: NFC matches NFD, while half-width & full-width kana stay DISTINCT!
            File.WriteAllText(Path.Combine(dirA, "ｴﾚﾍﾞｰﾀｰ.txt"), "half");
            File.WriteAllText(Path.Combine(dirB, "エレベーター.txt"), "full");

            // 4. Text preview: BOM-less UTF-16LE + 2nd-layer secret scanner
            string utf16File = Path.Combine(dirA, "utf16_log.txt");
            File.WriteAllBytes(utf16File, Encoding.Unicode.GetBytes("正常なログメッセージです\r\nOK"));

            string secretTxt = Path.Combine(dirA, "notes.txt");
            File.WriteAllText(secretTxt, "my api key is sk-proj-1234567890abcdefghijklmnop");

            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            var analysis = new LocalAnalysisService(cfg, guard, null);

            // Check analyze_disk_usage
            string diskJson = JsonSerializer.Serialize(analysis.AnalyzeDiskUsage(work));
            Assert.IsTrue(diskJson.Contains("total_alloc_bytes"));
            Assert.IsTrue(diskJson.Contains("total_logical_bytes"));

            // Check find_duplicates: must find orig + dupCopy, and NOT double-count hardlink!
            string dupJson = JsonSerializer.Serialize(analysis.FindDuplicates(new List<string> { work }, minSizeBytes: 100));
            using (var dupDoc = JsonDocument.Parse(dupJson))
            {
                var groups = dupDoc.RootElement.GetProperty("groups");
                Assert.AreEqual(1, groups.GetArrayLength());
                Assert.AreEqual(orig, groups[0].GetProperty("recommended_keep").GetString());
                if (hlOk)
                    Assert.AreEqual(1, groups[0].GetProperty("duplicates").GetArrayLength(), "NTFS hardlink must be deduplicated!");
            }

            // Check find_cleanup_candidates
            string clJson = JsonSerializer.Serialize(analysis.FindCleanupCandidates(new List<string> { dirA }));
            Assert.IsTrue(clJson.Contains("7z2605-x64.exe"), "Downloaded installer with ZoneId=3 should be detected.");
            Assert.IsFalse(clJson.Contains("NASAPPHR_Setup_1.2.0.exe"), "Local build installer without ZoneId=3 must NOT be flagged!");
            Assert.IsTrue(clJson.Contains("\"likely_backup\":true"), "Newer .7z backup must be flagged as likely_backup!");

            // Check compare_folders: ｴﾚﾍﾞｰﾀｰ.txt and エレベーター.txt must NOT be merged by NFKC!
            string cmpJson = JsonSerializer.Serialize(analysis.CompareFolders(dirA, dirB, compareHash: true));
            using (var cmpDoc = JsonDocument.Parse(cmpJson))
            {
                var onlyA = cmpDoc.RootElement.GetProperty("only_in_a").EnumerateArray().Select(e => e.GetString()).ToList();
                var onlyB = cmpDoc.RootElement.GetProperty("only_in_b").EnumerateArray().Select(e => e.GetString()).ToList();
                Assert.IsTrue(onlyA.Contains("ｴﾚﾍﾞｰﾀｰ.txt"));
                Assert.IsTrue(onlyB.Contains("エレベーター.txt"));
            }

            // Check read_text_preview: BOM-less UTF-16LE succeeds & wraps in untrusted tags
            string prevJson = JsonSerializer.Serialize(analysis.ReadTextPreview(utf16File));
            using (var prevDoc = JsonDocument.Parse(prevJson))
            {
                string content = prevDoc.RootElement.GetProperty("content").GetString();
                Assert.IsTrue(content.Contains("正常なログメッセージです"));
                Assert.IsTrue(content.Contains("<untrusted_file_content>"));
            }

            // Check read_text_preview: 2nd-layer secret scanner blocks sk-... inside plain .txt!
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => analysis.ReadTextPreview(secretTxt));
        }

        [TestMethod]
        public async Task PlanCompliance_ExtraProjectEngines_FolderRenameCascade_SnapshotGuard_KeepCopy_MtimeTol_AndLineCap()
        {
            string ws = Path.Combine(_tempRoot, "FullCompliance");
            Directory.CreateDirectory(ws);

            // 1. Extra Priority 2 & 6 markers: Unreal, Godot, Go, Java, Mobile, PHP
            Directory.CreateDirectory(Path.Combine(ws, "MyUnreal")); File.WriteAllText(Path.Combine(ws, "MyUnreal", "Game.uproject"), "{}");
            Directory.CreateDirectory(Path.Combine(ws, "MyGodot")); File.WriteAllText(Path.Combine(ws, "MyGodot", "project.godot"), "[app]");
            Directory.CreateDirectory(Path.Combine(ws, "MyGo")); File.WriteAllText(Path.Combine(ws, "MyGo", "go.mod"), "module x");
            Directory.CreateDirectory(Path.Combine(ws, "MyJava")); File.WriteAllText(Path.Combine(ws, "MyJava", "pom.xml"), "<project/>");
            Directory.CreateDirectory(Path.Combine(ws, "MyFlutter")); File.WriteAllText(Path.Combine(ws, "MyFlutter", "pubspec.yaml"), "name: app");
            Directory.CreateDirectory(Path.Combine(ws, "MyPhp")); File.WriteAllText(Path.Combine(ws, "MyPhp", "composer.json"), "{}");

            // 2. Folder with nested child for folder-rename cascade test
            string renOld = Path.Combine(ws, "OldFolder");
            Directory.CreateDirectory(renOld);
            string nestedFile = Path.Combine(renOld, "child_doc.pdf");
            File.WriteAllText(nestedFile, "pdf-bytes");

            // 3. Hardlink dedup in local_content.db (2 hardlinks -> only 1 extraction open!)
            string hlDir = Path.Combine(ws, "HlDocs");
            Directory.CreateDirectory(hlDir);
            string hl1 = Path.Combine(hlDir, "orig.txt");
            string hl2 = Path.Combine(hlDir, "link.txt");
            File.WriteAllText(hl1, "ハードリンク重複テスト 青葉構造図", new UTF8Encoding(false));
            bool hlCreated = CreateHardLinkW(hl2, hl1, IntPtr.Zero);

            // 4. 200-line file for read_text_preview 120-line cap
            string longTxt = Path.Combine(ws, "long200.txt");
            File.WriteAllLines(longTxt, Enumerable.Range(1, 200).Select(i => $"line {i}"));

            // 5. compare_folders 2-second mtime tolerance
            string cmpA = Path.Combine(ws, "CmpA");
            string cmpB = Path.Combine(ws, "CmpB");
            Directory.CreateDirectory(cmpA);
            Directory.CreateDirectory(cmpB);
            string sameTolA = Path.Combine(cmpA, "tol.txt");
            string sameTolB = Path.Combine(cmpB, "tol.txt");
            string diffTimeA = Path.Combine(cmpA, "old.txt");
            string diffTimeB = Path.Combine(cmpB, "old.txt");
            File.WriteAllText(sameTolA, "abcd"); File.WriteAllText(sameTolB, "abcd");
            File.WriteAllText(diffTimeA, "abcd"); File.WriteAllText(diffTimeB, "abcd");
            DateTime t0 = DateTime.UtcNow.AddMinutes(-5);
            File.SetLastWriteTimeUtc(sameTolA, t0);
            File.SetLastWriteTimeUtc(sameTolB, t0.AddSeconds(1));   // within 2s -> identical!
            File.SetLastWriteTimeUtc(diffTimeA, t0);
            File.SetLastWriteTimeUtc(diffTimeB, t0.AddSeconds(15)); // > 2s -> mtime_diff!

            using (var server = new LocalMcpServer(new LocalMcpServerOptions
            {
                IndexDbPath = Path.Combine(_tempRoot, "fc_idx.db"),
                ContentDbPath = Path.Combine(_tempRoot, "fc_cnt.db"),
                AuditLogPath = Path.Combine(_tempRoot, "fc_audit.jsonl"),
                DisableAutoScan = true,
                DisableWatchers = true,
                ForceInProcessExtractor = false, // Tests real Low-Integrity Job Object worker!
            }))
            {
                await server.IndexService.ScanRootsAsync(new[] { ws }, CancellationToken.None);

                // Verify Priority 2 & 6 project types
                var projs = server.IndexService.SearchLocal(new LocalSearchQuery { Kind = "projects", Limit = 50 });
                var map = projs.Items.ToDictionary(x => x.Name, x => x.ProjectType, StringComparer.OrdinalIgnoreCase);
                Assert.AreEqual("unreal", map["MyUnreal"]);
                Assert.AreEqual("godot", map["MyGodot"]);
                Assert.AreEqual("go", map["MyGo"]);
                Assert.AreEqual("java", map["MyJava"]);
                Assert.AreEqual("mobile", map["MyFlutter"]);
                Assert.AreEqual("php", map["MyPhp"]);

                // Verify snapshot mismatch refusal on plan_local_results!
                var pdfSearch = server.IndexService.SearchLocal(new LocalSearchQuery { Kind = "files", Types = new List<string> { "PDF" } });
                string badSnapReq = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 10,
                    method = "tools/call",
                    @params = new
                    {
                        name = "plan_local_results",
                        arguments = new
                        {
                            operation = "copy",
                            destination_dir = Path.Combine(_tempRoot, "SnapOut"),
                            snapshot_id = pdfSearch.SnapshotId,
                            kind = "files",
                            types = new[] { "TXT" }, // Differs from snapshot's PDF!
                        },
                    },
                });
                string badSnapResp = await server.HandleLineAsync(badSnapReq);
                using (var bd = JsonDocument.Parse(badSnapResp))
                using (var bi = JsonDocument.Parse(bd.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()))
                {
                    Assert.IsFalse(bi.RootElement.GetProperty("can_execute").GetBoolean());
                    Assert.IsTrue(bi.RootElement.GetProperty("blocked_reasons")[0].GetString().Contains("一致しません"));
                }

                // Verify expired/unknown snapshot_id refusal!
                string expSnapReq = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 11,
                    method = "tools/call",
                    @params = new
                    {
                        name = "plan_local_results",
                        arguments = new
                        {
                            operation = "copy",
                            destination_dir = Path.Combine(_tempRoot, "SnapOut"),
                            snapshot_id = "deadbeef0000",
                            kind = "files",
                        },
                    },
                });
                string expSnapResp = await server.HandleLineAsync(expSnapReq);
                using (var ed = JsonDocument.Parse(expSnapResp))
                using (var ei = JsonDocument.Parse(ed.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()))
                {
                    Assert.IsFalse(ei.RootElement.GetProperty("can_execute").GetBoolean());
                    Assert.IsTrue(ei.RootElement.GetProperty("blocked_reasons")[0].GetString().Contains("期限切れ"));
                }

                // Verify plan_recycle kept-copy guard: refusing when keep_paths == targets!
                var pNoKeep = server.Planner.PlanRecycle(new[] { hl1 }, keepPaths: new[] { hl1 });
                Assert.IsFalse(pNoKeep.CanExecute);
                if (hlCreated)
                {
                    var pGoodKeep = server.Planner.PlanRecycle(new[] { hl2 }, keepPaths: new[] { hl1 });
                    Assert.IsTrue(pGoodKeep.CanExecute, string.Join("; ", pGoodKeep.BlockedReasons));
                }

                // Verify hardlink dedup in local_content.db + Low Integrity out-of-process worker!
                await server.ContentIndex.RefreshIncrementalAsync(CancellationToken.None);
                var cHits = server.ContentIndex.SearchContent("青葉");
                Assert.AreEqual(1, cHits.TotalCount, "Hardlinked text file must be indexed once (not duplicated!).");

                // Verify compare_folders 2s tolerance
                var analysis = new LocalAnalysisService(new LocalMcpConfig(), server.Guard, server.IndexService);
                string cmpJson = JsonSerializer.Serialize(analysis.CompareFolders(cmpA, cmpB, compareHash: false));
                using (var cd = JsonDocument.Parse(cmpJson))
                {
                    Assert.AreEqual(1, cd.RootElement.GetProperty("identical_count").GetInt32());
                    Assert.AreEqual(1, cd.RootElement.GetProperty("different_count").GetInt32());
                    Assert.AreEqual("mtime_diff", cd.RootElement.GetProperty("different")[0].GetProperty("reason").GetString());
                }

                // Verify read_text_preview 120-line cap
                string pJson = JsonSerializer.Serialize(analysis.ReadTextPreview(longTxt, maxBytes: 32768));
                using (var pd = JsonDocument.Parse(pJson))
                {
                    Assert.AreEqual(120, pd.RootElement.GetProperty("lines_shown").GetInt32());
                    Assert.IsTrue(pd.RootElement.GetProperty("truncated").GetBoolean());
                }
            }
        }
    }
}
