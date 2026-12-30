using System;
using System.IO;
using System.Linq;
using LocalFiles.Mcp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LocalFiles.Mcp.Tests
{
    [TestClass]
    public class BugAuditTests
    {
        private static string NewTempDir()
        {
            string d = Path.Combine(Path.GetTempPath(), "lfm_audit_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(d);
            return d;
        }

        // C1: Undo of a partly finished cross-drive folder move must put back source files that were already deleted.
        [TestMethod]
        public void C1_RestoreMissingSourceFile_CopiesBackOnlyMissing()
        {
            string root = NewTempDir();
            try
            {
                string src = Path.Combine(root, "Src"), dst = Path.Combine(root, "Dst");
                Directory.CreateDirectory(Path.Combine(dst, "sub"));
                Directory.CreateDirectory(src);
                File.WriteAllText(Path.Combine(dst, "sub", "a.txt"), "AAA");
                File.WriteAllText(Path.Combine(dst, "b.txt"), "copy");
                File.WriteAllText(Path.Combine(src, "b.txt"), "original"); // still present: must not be touched

                var res = new LocalUndoResult();
                Assert.IsTrue(LocalOperationExecutor.RestoreMissingSourceFile(src, dst, Path.Combine(dst, "sub", "a.txt"), res));
                Assert.IsTrue(LocalOperationExecutor.RestoreMissingSourceFile(src, dst, Path.Combine(dst, "b.txt"), res));

                Assert.AreEqual("AAA", File.ReadAllText(Path.Combine(src, "sub", "a.txt")));
                Assert.AreEqual("original", File.ReadAllText(Path.Combine(src, "b.txt")));
                Assert.AreEqual(0, res.Failed);
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }
            // H8: a folder and a file inside it renamed in one batch must undo cleanly.
        [TestMethod]
        public void H8_Undo_ParentAndChildRenamedTogether()
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "lfm_h8_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                string oldDir = Path.Combine(root, "OldDir");
                Directory.CreateDirectory(oldDir);
                File.WriteAllText(Path.Combine(oldDir, "b.txt"), "B");
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var planner = new LocalOperationPlanner(cfg, guard, null))
                {
                    var executor = new LocalOperationExecutor(cfg, guard, null, Path.Combine(root, "audit.jsonl"));
                    var plan = planner.PlanRename(new[] { (Path.Combine(oldDir, "b.txt"), "c.txt"), (oldDir, "NewDir") }, preserveExtension: true, fromLlm: false);
                    if (!plan.CanExecute) Assert.Inconclusive("planner refuses parent+child in one plan: " + string.Join("; ", plan.BlockedReasons));
                    Assert.IsTrue(planner.TryTakePlan(plan.PlanId, plan.ConfirmToken, out var taken, out _));
                    var exec = executor.Execute(taken, null, System.Threading.CancellationToken.None);
                    Assert.IsTrue(exec.Ok, string.Join("; ", exec.Errors));
                    Assert.IsTrue(File.Exists(Path.Combine(root, "NewDir", "c.txt")));

                    var undo = executor.UndoOperation(exec.OpId, false, null, System.Threading.CancellationToken.None);
                    Assert.IsTrue(undo.Ok, string.Join("; ", undo.Errors));
                    Assert.AreEqual("B", File.ReadAllText(Path.Combine(oldDir, "b.txt")));
                    Assert.IsFalse(Directory.Exists(Path.Combine(root, "NewDir")));
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }
            // H9: swaps and chains are replaced in one pass (no double replacement).
        [TestMethod]
        public void H9_ReplacePaths_SwapAndChain()
        {
            var swap = new System.Collections.Generic.List<(string Old, string New)> { (@"C:\A", @"C:\B"), (@"C:\B", @"C:\A") };
            Assert.AreEqual(@"x=C:\B\f.txt y=C:\A\g.txt", LocalReferenceUpdater.ReplacePaths(@"x=C:\A\f.txt y=C:\B\g.txt", swap, out int n1));
            Assert.AreEqual(2, n1);
            var chain = new System.Collections.Generic.List<(string Old, string New)> { (@"C:\A", @"C:\B"), (@"C:\B", @"C:\C") };
            Assert.AreEqual(@"C:\B C:\C", LocalReferenceUpdater.ReplacePaths(@"C:\A C:\B", chain, out _));
            Assert.AreEqual("C:/B/f", LocalReferenceUpdater.ReplacePaths("C:/A/f", swap, out _));
            Assert.AreEqual(@"C:\AB\f", LocalReferenceUpdater.ReplacePaths(@"C:\AB\f", swap, out int n0)); // not a boundary
            Assert.AreEqual(0, n0);
        }
            private static string DocsTemp(string tag)
        {
            string d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "_lfm_" + tag + "_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(d);
            return d;
        }

        // F1: moving a folder into a project marks its contents as inside the project.
        [TestMethod]
        public async System.Threading.Tasks.Task F1_FolderMovedIntoProject_UpdatesInsideProject()
        {
            string root = DocsTemp("f1");
            try
            {
                string proj = Path.Combine(root, "Code", "demo");
                Directory.CreateDirectory(Path.Combine(proj, ".git"));
                File.WriteAllText(Path.Combine(proj, "pyproject.toml"), "[project]\nname='demo'\n");
                string plain = Path.Combine(root, "Plain", "sub");
                Directory.CreateDirectory(plain);
                File.WriteAllText(Path.Combine(plain, "notes.txt"), "x");
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var index = new LocalIndexService(Path.Combine(root, "idx.db"), cfg, guard))
                {
                    await index.ScanRootsAsync(new[] { root }, System.Threading.CancellationToken.None);
                    string moved = Path.Combine(proj, "sub");
                    Assert.IsFalse(index.IsPathInsideProjectOrApp(Path.Combine(plain, "notes.txt")));
                    Directory.Move(plain, moved);
                    index.SyncMovesAndPaths(new[] { (plain, moved, true) }, null);
                    Assert.IsTrue(index.IsPathInsideProjectOrApp(Path.Combine(moved, "notes.txt")), "inside_project must follow the new location");
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        // F9: rename and recycle plans fail closed when the profile file is broken.
        [TestMethod]
        public void F9_RenameAndRecycle_FailClosed_OnBrokenProfile()
        {
            string root = DocsTemp("f9");
            try
            {
                string profPath = Path.Combine(root, "organization_profile.json");
                File.WriteAllText(profPath, "{ this is not json");
                var prof = OrganizationProfile.LoadOrCreate(profPath);
                Assert.IsNotNull(prof.LoadError);
                Assert.AreEqual("{ this is not json", File.ReadAllText(profPath), "a broken profile must never be overwritten");
                string f = Path.Combine(root, "a.txt");
                File.WriteAllText(f, "x");
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var planner = new LocalOperationPlanner(cfg, guard, null) { ProfileSource = () => prof })
                {
                    Assert.IsFalse(planner.PlanRename(new[] { (f, "b.txt") }, true, false).CanExecute);
                    Assert.IsFalse(planner.PlanRecycle(new[] { f }).CanExecute);
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        // F5: the empty-folder sweep never lists folders inside privatePaths.
        [TestMethod]
        public void F5_EmptyFolderSweep_SkipsPrivate()
        {
            string root = DocsTemp("f5");
            try
            {
                string priv = Path.Combine(root, "Private");
                Directory.CreateDirectory(Path.Combine(priv, "emptyInside"));
                Directory.CreateDirectory(Path.Combine(root, "emptyOutside"));
                File.WriteAllText(Path.Combine(priv, "keep.txt"), "x");
                var cfg = new LocalMcpConfig { PrivatePaths = new System.Collections.Generic.List<string> { priv } };
                var guard = new LocalPathGuard(cfg);
                using (var planner = new LocalOperationPlanner(cfg, guard, null))
                {
                    var plan = planner.PlanRecycle(null, emptyFoldersOnly: true, emptySearchRoot: root);
                    var sources = plan.Items.Select(i => i.Source ?? "").ToList();
                    Assert.IsTrue(sources.Any(s => s.EndsWith("emptyOutside", StringComparison.OrdinalIgnoreCase)), string.Join("; ", sources));
                    Assert.IsFalse(sources.Any(s => s.IndexOf("Private", StringComparison.OrdinalIgnoreCase) >= 0), string.Join("; ", sources));
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }
            // F13: a single-file cross-drive move that crashed after deleting the source gets the source back before the
        // copy is recycled.
        [TestMethod]
        public void F13_RestoreSingleSource_PutsTheCopyBack()
        {
            string root = DocsTemp("f13");
            try
            {
                string copy = Path.Combine(root, "dst", "a.txt");
                Directory.CreateDirectory(Path.GetDirectoryName(copy));
                File.WriteAllText(copy, "data");
                string source = Path.Combine(root, "src", "a.txt");   // gone (deleted before the crash)
                var res = new LocalUndoResult();
                Assert.IsTrue(LocalOperationExecutor.RestoreSingleSource(copy, source, res));
                Assert.AreEqual("data", File.ReadAllText(source));
                Assert.AreEqual(0, res.Failed);
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        // F19: tag_files canonicalizes paths: UNC and missing files are refused and not counted as tagged.
        [TestMethod]
        public async System.Threading.Tasks.Task F19_TagFiles_RejectsUncAndCountsRealFiles()
        {
            string root = DocsTemp("f19");
            try
            {
                using (var server = new LocalMcpServer(new LocalMcpServerOptions
                {
                    ConfigPath = Path.Combine(root, "cfg.json"),
                    IndexDbPath = Path.Combine(root, "idx.db"),
                    DisableAutoScan = true,
                    DisableWatchers = true,
                }))
                {
                    await server.HandleLineAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}");
                    string call = System.Text.Json.JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = "tag_files",
                        arguments = new { paths = new[] { @"\\server\share\x.txt", Path.Combine(root, "missing.txt") }, tags = new[] { "_f19" } } } });
                    string resp = await server.HandleLineAsync(call);
                    string text = System.Text.Json.JsonDocument.Parse(resp).RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString();
                    var o = System.Text.Json.JsonDocument.Parse(text).RootElement;
                    Assert.AreEqual(0, o.GetProperty("files").GetInt32(), text);
                    Assert.AreEqual(2, o.GetProperty("skipped_invalid").GetInt32(), text);
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }
            // loose scripts in a container folder (Code\ with Python\ inside) can be sorted;
        // a real script folder (3+ scripts, nothing else) is still protected.
        [TestMethod]
        public void FL21_ContainerFolder_IsNotAScriptGroup()
        {
            string root = DocsTemp("fl21");
            try
            {
                string code = Path.Combine(root, "Code");
                Directory.CreateDirectory(Path.Combine(code, "Python"));
                var loose = new System.Collections.Generic.List<string>();
                foreach (string n in new[] { "a", "b", "c", "d", "e" }) { string f = Path.Combine(code, n + ".py"); File.WriteAllText(f, "print(1)"); loose.Add(f); }
                string scripts = Path.Combine(code, "MyScripts");
                Directory.CreateDirectory(scripts);
                foreach (string n in new[] { "x", "y", "z" }) File.WriteAllText(Path.Combine(scripts, n + ".py"), "import os");
                var prof = OrganizationProfile.LoadOrCreate(Path.Combine(root, "profile.json"));
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var planner = new LocalOperationPlanner(cfg, guard, null) { ProfileSource = () => prof })
                {
                    var ok = planner.PlanMoveOrCopy("move", loose, Path.Combine(code, "Python"));
                    Assert.IsTrue(ok.CanExecute, string.Join("; ", ok.BlockedReasons.Concat(ok.Items.Where(i => i.Status != "ok").Select(i => i.Reason))));
                    Assert.AreEqual(5, ok.Items.Count(i => i.Status == "ok"));
                    var blocked = planner.PlanMoveOrCopy("move", new[] { Path.Combine(scripts, "x.py") }, Path.Combine(code, "Python"));
                    Assert.AreEqual("blocked", blocked.Items.Single().Status, "a real script folder must stay protected");
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        // grep_local_files skips PyInstaller _internal and vendored folders.
        [TestMethod]
        public void FL22_Grep_SkipsVendoredFolders()
        {
            string root = DocsTemp("fl22");
            try
            {
                string proj = Path.Combine(root, "proj");
                foreach (string sub in new[] { "_internal", "vendor", "third_party" })
                {
                    Directory.CreateDirectory(Path.Combine(proj, sub));
                    File.WriteAllText(Path.Combine(proj, sub, "lib.py"), "import cv2");
                }
                File.WriteAllText(Path.Combine(proj, "main.py"), "import cv2");
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                var analysis = new LocalAnalysisService(cfg, guard, null);
                var res = analysis.GrepLocalFiles(new System.Collections.Generic.List<string> { root }, "cv2", false, false, new System.Collections.Generic.List<string> { "PY" });
                string json = System.Text.Json.JsonSerializer.Serialize(res);
                var items = System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("path").GetString()).ToList();
                Assert.AreEqual(1, items.Count, string.Join("; ", items));
                StringAssert.EndsWith(items[0], "main.py");
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }
            // group_by_project returns one row per project, caps files per project, and returns no code lines.
        [TestMethod]
        public async System.Threading.Tasks.Task FL31_Grep_GroupByProject()
        {
            string root = DocsTemp("fl31");
            try
            {
                string big = Path.Combine(root, "BigRepo");
                Directory.CreateDirectory(Path.Combine(big, ".git"));
                File.WriteAllText(Path.Combine(big, "pyproject.toml"), "[project]\nname='big'\n");
                for (int i = 0; i < 20; i++) File.WriteAllText(Path.Combine(big, "m" + i + ".py"), "import cv2\n");
                Directory.CreateDirectory(Path.Combine(big, "_internal"));
                File.WriteAllText(Path.Combine(big, "_internal", "x.py"), "import cv2\n");
                string small = Path.Combine(root, "SmallTool");
                Directory.CreateDirectory(Path.Combine(small, ".git"));
                File.WriteAllText(Path.Combine(small, "pyproject.toml"), "[project]\nname='small'\n");
                File.WriteAllText(Path.Combine(small, "run.py"), "from ultralytics import YOLO\n");
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var index = new LocalIndexService(Path.Combine(root, "idx.db"), cfg, guard))
                {
                    await index.ScanRootsAsync(new[] { root }, System.Threading.CancellationToken.None);
                    var analysis = new LocalAnalysisService(cfg, guard, index);
                    var res = analysis.GrepLocalFiles(new System.Collections.Generic.List<string> { root }, "cv2|ultralytics", true, false,
                        new System.Collections.Generic.List<string> { "PY" }, 2, null, default, groupByProject: true);
                    var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(res)).RootElement;
                    var rows = json.GetProperty("items").EnumerateArray().ToList();
                    Assert.AreEqual(2, rows.Count, json.ToString());   // max_hits = 2 projects: the big repo did not use them up
                    var bigRow = rows.Single(r => r.GetProperty("name").GetString() == "BigRepo");
                    Assert.AreEqual(5, bigRow.GetProperty("matches").GetInt32(), "capped at 5 files per project");
                    Assert.IsTrue(rows.Any(r => r.GetProperty("name").GetString() == "SmallTool"));
                    Assert.IsFalse(json.ToString().Contains("import cv2"), "no code lines in grouped results");
                    Assert.IsFalse(json.ToString().Contains("_internal"), "vendored folders skipped");
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }
            // an untouched old "libraries" description is read as the new, programming-only wording;
        // a description the user edited stays as it is.
        [TestMethod]
        public void FL43_LibrariesDescription_Upgrade()
        {
            string root = DocsTemp("fl43");
            try
            {
                string path = Path.Combine(root, "profile.json");
                OrganizationProfile.LoadOrCreate(path);   // writes the defaults
                string json = File.ReadAllText(path);
                File.WriteAllText(path, json.Replace(OrganizationProfile.LibrariesDescription, "外部ライブラリ・参考資料"));
                var p = OrganizationProfile.LoadOrCreate(path);
                Assert.AreEqual(OrganizationProfile.LibrariesDescription, p.Destinations.Single(d => d.Name == "libraries").Description);
                File.WriteAllText(path, json.Replace(OrganizationProfile.LibrariesDescription, "my own wording"));
                Assert.AreEqual("my own wording", OrganizationProfile.LoadOrCreate(path).Destinations.Single(d => d.Name == "libraries").Description);
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void FL61_SuggestSorting_IncludeSubfolders_ListsFolders_AndSuggestsArchiveForZip()
        {
            // Under Documents: %TEMP% is inside AppData, which is protected and never offered as a folder row.
            string root = DocsTemp("fl61");
            Directory.CreateDirectory(Path.Combine(root, "someFolder"));
            File.WriteAllText(Path.Combine(root, "someFolder", "inner.txt"), "x");
            File.WriteAllText(Path.Combine(root, "bundle.zip"), "x");
            try
            {
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                var svc = new LocalAnalysisService(cfg, guard, null);
                System.Text.Json.JsonElement Run(bool sub) => System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(
                    svc.SuggestSorting(new System.Collections.Generic.List<string> { root }, 500, sub))).RootElement;

                var off = Run(false);
                Assert.IsFalse(off.GetProperty("items").EnumerateArray().Any(i => i.GetProperty("is_folder").GetBoolean()), "no folder rows without the option");
                Assert.AreEqual(1, off.GetProperty("total").GetInt32());

                var on = Run(true);
                var folder = on.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("is_folder").GetBoolean());
                Assert.AreEqual("someFolder", folder.GetProperty("name").GetString());
                Assert.AreEqual(System.Text.Json.JsonValueKind.Null, folder.GetProperty("destination").ValueKind, "a plain folder waits for a choice");
                Assert.AreEqual(1, on.GetProperty("folder_rows").GetInt32());
                Assert.AreEqual(0, on.GetProperty("skipped_cloud_only").GetInt32());

                // 6.2: .zip now maps to the profile's "archive" destination (when the profile has one).
                var zip = on.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("name").GetString() == "bundle.zip");
                bool hasArchive = OrganizationProfile.LoadOrCreate().Destinations.Any(d => string.Equals(d.Name, "archive", StringComparison.OrdinalIgnoreCase));
                if (hasArchive)
                {
                    Assert.AreEqual("type", zip.GetProperty("kind").GetString());
                    Assert.IsFalse(string.IsNullOrEmpty(zip.GetProperty("destination").GetString()));
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void FL89_CleanupCandidates_SkipNeverOrganizeFolders()
        {
            string root = DocsTemp("fl89");
            try
            {
                foreach (string d in new[] { "personal\\payslip", "personal\\emptyInside", "open\\photos", "open\\emptyHere" })
                    Directory.CreateDirectory(Path.Combine(root, d));
                File.WriteAllText(Path.Combine(root, "personal", "payslip.zip"), "x");
                File.WriteAllText(Path.Combine(root, "open", "photos.zip"), "x");
                File.SetLastWriteTimeUtc(Path.Combine(root, "personal", "payslip.zip"), DateTime.UtcNow.AddDays(-2));
                File.SetLastWriteTimeUtc(Path.Combine(root, "open", "photos.zip"), DateTime.UtcNow.AddDays(-2));
                string never = Path.Combine(root, "personal");
                var cfg = new LocalMcpConfig();
                var svc = new LocalAnalysisService(cfg, new LocalPathGuard(cfg), null)
                {
                    NeverOrganizeOverride = p => p.Equals(never, StringComparison.OrdinalIgnoreCase) || p.StartsWith(never + "\\", StringComparison.OrdinalIgnoreCase),
                };
                string json = System.Text.Json.JsonSerializer.Serialize(svc.FindCleanupCandidates(new System.Collections.Generic.List<string> { root }));
                StringAssert.Contains(json, "photos.zip", "the normal folder's ZIP pair is listed");
                StringAssert.Contains(json, "emptyHere");
                Assert.IsFalse(json.Contains("payslip"), "nothing from the never-organize folder: " + json);
                Assert.IsFalse(json.Contains("emptyInside"), "its empty folders are not listed either");
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        // 8.3: the real Undo on a crafted audit entry: a single-file cross-drive move that crashed after the source was
        // deleted but before that was recorded (SourceRetained = true, source missing). The source must come back.
        [TestMethod]
        public void FL83_Undo_SourceRetainedButMissing_RestoresSource()
        {
            string root = DocsTemp("fl83");
            try
            {
                string source = Path.Combine(root, "src", "a.txt");
                string copy = Path.Combine(root, "dst", "a.txt");
                Directory.CreateDirectory(Path.GetDirectoryName(source));
                Directory.CreateDirectory(Path.GetDirectoryName(copy));
                File.WriteAllText(copy, "only copy");
                var fi = new FileInfo(copy);
                string audit = Path.Combine(root, "audit.jsonl");
                var entry = new LocalAuditEntry
                {
                    OpId = "loc_fl83_test",
                    TimestampUtc = DateTime.UtcNow.ToString("o"),
                    OperationType = "move",
                    State = "in_progress",
                    Items = new System.Collections.Generic.List<LocalAuditItem>
                    {
                        new LocalAuditItem
                        {
                            Source = source, Destination = copy, IsDirectory = false, SizeBytes = fi.Length,
                            DestModifiedUtcMs = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds(), SourceRetained = true,
                        },
                    },
                };
                File.WriteAllText(audit, System.Text.Json.JsonSerializer.Serialize(entry) + Environment.NewLine);
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                var executor = new LocalOperationExecutor(cfg, guard, null, audit);
                var undo = executor.UndoOperation("loc_fl83_test", false, null, System.Threading.CancellationToken.None);
                Assert.IsTrue(File.Exists(source), "the source came back: " + undo.Summary + " " + string.Join("; ", undo.Errors));
                Assert.AreEqual("only copy", File.ReadAllText(source));
                Assert.IsFalse(File.Exists(copy), "the copy went to the Recycle Bin");
                Assert.AreEqual(0, undo.Failed, string.Join("; ", undo.Errors));
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        // 8.5 / M19: plan_organize and update_references stop when Skippy cancels (they never got the token before).
        [TestMethod]
        public void FL85_PlanOrganize_StopsOnCancel()
        {
            string root = DocsTemp("fl85");
            try
            {
                File.WriteAllText(Path.Combine(root, "a.txt"), "x");
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var cts = new System.Threading.CancellationTokenSource())
                using (var planner = new LocalOperationPlanner(cfg, guard, null))
                {
                    cts.Cancel();
                    var buckets = new System.Collections.Generic.List<OrganizeBucket>
                    {
                        new OrganizeBucket { Name = "x", DestinationDir = Path.Combine(root, "dest"), Sources = new System.Collections.Generic.List<string> { Path.Combine(root, "a.txt") } },
                    };
                    Assert.ThrowsExactly<OperationCanceledException>(() => planner.PlanOrganize("move", buckets, "rename", cts.Token));
                    Assert.IsNotNull(planner.PlanOrganize("move", buckets, "rename"), "without a cancel it still plans");
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

        // Checklist F2 / 8.12: with a private folder set, search_local kind=files on a broad root took > 10 minutes
        // (a correlated NOT EXISTS per row). The rewritten filter must still hide the private files and their hardlinks.
        [TestMethod]
        public async System.Threading.Tasks.Task FL812_Search_PrivateFolder_HidesFilesAndHardlinks()
        {
            string root = DocsTemp("fl812");
            string db = Path.Combine(Path.GetTempPath(), "fl812_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".db");
            try
            {
                string priv = Path.Combine(root, "priv"), open = Path.Combine(root, "open");
                Directory.CreateDirectory(priv); Directory.CreateDirectory(open);
                File.WriteAllText(Path.Combine(priv, "secret.txt"), "s");
                File.WriteAllText(Path.Combine(open, "normal.txt"), "n");
                bool linked = CreateHardLinkW(Path.Combine(open, "link.txt"), Path.Combine(priv, "secret.txt"), IntPtr.Zero);
                var cfg = new LocalMcpConfig();
                cfg.PrivatePaths.Add(priv);
                var guard = new LocalPathGuard(cfg);
                using (var index = new LocalIndexService(db, cfg, guard))
                {
                    await index.ScanRootsAsync(new[] { root }, System.Threading.CancellationToken.None);
                    var res = index.SearchLocal(new LocalSearchQuery { Roots = new System.Collections.Generic.List<string> { root }, Kind = "files", Limit = 100 });
                    var names = res.Items.Select(i => i.Name).ToList();
                    CollectionAssert.Contains(names, "normal.txt");
                    CollectionAssert.DoesNotContain(names, "secret.txt", "private file");
                    if (linked) CollectionAssert.DoesNotContain(names, "link.txt", "hardlink of a private file");
                    var all = index.SearchLocal(new LocalSearchQuery { Roots = new System.Collections.Generic.List<string> { root }, Kind = "all", Limit = 100 });
                    CollectionAssert.DoesNotContain(all.Items.Select(i => i.Name).ToList(), "priv", "the private folder itself");
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } try { File.Delete(db); } catch { } }
        }
    }
}