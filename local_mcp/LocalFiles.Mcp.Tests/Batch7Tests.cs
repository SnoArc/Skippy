using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalFiles.Mcp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LocalFiles.Mcp.Tests
{
    /// <summary>Checklist C4 (batch 7): a folder or file that cannot be read is reported, never treated as empty.</summary>
    [TestClass]
    public class Batch7Tests
    {
        private string _root;

        [TestInitialize]
        public void Init()
        {
            _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "_lfm_b7_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_root);
        }

        [TestCleanup]
        public void Cleanup() { try { Directory.Delete(_root, true); } catch { } }

        private string P(string rel) => Path.Combine(_root, rel);

        private string Text(string rel, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(P(rel)));
            File.WriteAllText(P(rel), text, new UTF8Encoding(false));
            return P(rel);
        }

        private static JsonElement Json(object o) => JsonDocument.Parse(JsonSerializer.Serialize(o)).RootElement;

        /// <summary>A folder the current user may not list, until disposed.</summary>
        private sealed class Unlistable : IDisposable
        {
            private readonly DirectoryInfo _dir;
            private readonly FileSystemAccessRule _rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.ListDirectory, AccessControlType.Deny);

            public Unlistable(string dir)
            {
                _dir = new DirectoryInfo(dir);
                var acl = _dir.GetAccessControl();
                acl.AddAccessRule(_rule);
                _dir.SetAccessControl(acl);
            }

            public void Dispose()
            {
                var acl = _dir.GetAccessControl();
                acl.RemoveAccessRule(_rule);
                _dir.SetAccessControl(acl);
            }
        }

        private LocalAnalysisService Analysis(LocalMcpConfig cfg = null)
        {
            cfg = cfg ?? new LocalMcpConfig();
            return new LocalAnalysisService(cfg, new LocalPathGuard(cfg), null);
        }

        [TestMethod]
        public void C4_Analysis_CountsFoldersItCouldNotOpen()
        {
            Text(@"r\a.txt", "needle"); Text(@"r\locked\b.txt", "needle");
            var svc = Analysis();
            var roots = new List<string> { P("r") };
            var all = new Dictionary<string, Func<object>>
            {
                ["disk usage"] = () => svc.AnalyzeDiskUsage(P("r")),
                ["duplicates"] = () => svc.FindDuplicates(roots),
                ["cleanup"] = () => svc.FindCleanupCandidates(roots),
                ["grep"] = () => svc.GrepLocalFiles(roots, "needle", types: new List<string> { "txt" }),
                ["grep by project"] = () => svc.GrepLocalFiles(roots, "needle", types: new List<string> { "txt" }, groupByProject: true),
            };
            foreach (var kv in all) Assert.AreEqual(0, Json(kv.Value()).GetProperty("unreadable_folders").GetInt32(), kv.Key);
            using (new Unlistable(P(@"r\locked")))
                foreach (var kv in all) Assert.AreEqual(1, Json(kv.Value()).GetProperty("unreadable_folders").GetInt32(), kv.Key);
        }

        [TestMethod]
        public void C4_FilesHeldByAnotherProgram_AreCounted()
        {
            Text(@"r\a.txt", "needle one"); string b = Text(@"r\b.txt", "needle two");
            var svc = Analysis();
            var roots = new List<string> { P("r") };
            using (new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.AreEqual(1, Json(svc.FindDuplicates(roots, minSizeBytes: 1)).GetProperty("unreadable_files").GetInt32(), "duplicates");
                Assert.AreEqual(1, Json(svc.GrepLocalFiles(roots, "needle", types: new List<string> { "txt" })).GetProperty("unreadable_files").GetInt32(), "grep");
                Assert.AreEqual(1, Json(svc.GrepLocalFiles(roots, "needle", types: new List<string> { "txt" }, groupByProject: true)).GetProperty("unreadable_files").GetInt32(), "grep by project");
            }
        }

        [TestMethod]
        public void C4_SortingList_SaysThatAFolderCouldNotBeRead()
        {
            Text(@"inbox\a.txt", "a");
            var svc = Analysis();
            Assert.AreEqual(0, Json(svc.SuggestSorting(new List<string> { P("inbox") })).GetProperty("unreadable_folders").GetInt32());
            using (new Unlistable(P("inbox")))
                Assert.AreEqual(1, Json(svc.SuggestSorting(new List<string> { P("inbox") })).GetProperty("unreadable_folders").GetInt32());
        }

        [TestMethod]
        public async Task C4_ListFolder_ALockedFolderIsAnError_NotAnEmptyList()
        {
            Text(@"locked\b.txt", "b"); Text("cfg.json", "{}");
            using (var server = new LocalMcpServer(new LocalMcpServerOptions
            {
                ConfigPath = P("cfg.json"), IndexDbPath = P("idx.db"), ContentDbPath = P("c.db"),
                AuditLogPath = P("audit.jsonl"), DisableAutoScan = true, DisableWatchers = true,
            }))
            {
                string call = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "list_folder", arguments = new { path = P("locked") } } });
                StringAssert.Contains(await server.HandleLineAsync(call), "b.txt");
                using (new Unlistable(P("locked")))
                {
                    string r = await server.HandleLineAsync(call);
                    Assert.IsFalse(r.Contains("total_count"), r);
                    StringAssert.Contains(r, "isError\":true");
                }
            }
        }

        [TestMethod]
        public void C4_Pipeline_CountsFoldersItCouldNotOpen()
        {
            Text(@"in\a.txt", "one"); Text(@"in\locked\b.txt", "two");
            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            using (var e = new PipelineEngine(guard, null, new LocalAnalysisService(cfg, guard, null),
                new PipelineCheckpointStore(P("_store"), guard.PrivatePaths), new PipelinePresetStore(P(@"_p.json")),
                new SandboxedExtractClient(forceInProcess: true), ownsExtractor: true))
            using (new Unlistable(P(@"in\locked")))
            {
                object args = new { roots = new[] { P("in") }, stages = new[] { new { name = "s", min_size_bytes = 1 } } };
                var r = Json(e.Handle(Json(args), false, null, CancellationToken.None));
                Assert.AreEqual(1, r.GetProperty("unreadable_folders").GetInt32());
                var again = Json(e.Handle(Json(new { action = "refine", run_id = r.GetProperty("run_id").GetString(), stages = new[] { new { name = "s", min_size_bytes = 2 } } }), false, null, CancellationToken.None));
                Assert.AreEqual(1, again.GetProperty("unreadable_folders").GetInt32(), "kept with the run");
            }
        }

        /// <summary>A ZIP without the locked subfolder looked complete, and the user could have removed the originals.</summary>
        [TestMethod]
        public void C4_Archive_SaysThatAFolderIsMissingInTheZip()
        {
            Text(@"src\a.txt", "a"); Text(@"src\locked\b.txt", "b");
            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            using (var planner = new LocalOperationPlanner(cfg, guard, null))
            {
                var plan = planner.PlanArchive(new[] { P("src") }, P("out.zip"));
                Assert.IsTrue(plan.CanExecute, string.Join("; ", plan.BlockedReasons));
                Assert.IsTrue(planner.TryTakePlan(plan.PlanId, plan.ConfirmToken, out var taken, out _));
                using (new Unlistable(P(@"src\locked")))
                {
                    var r = new LocalOperationExecutor(cfg, guard, null, P("_audit.jsonl")).Execute(taken, null, CancellationToken.None);
                    Assert.IsFalse(r.Ok, "an incomplete ZIP is not a success");
                    StringAssert.Contains(string.Join("; ", r.Errors), "locked");
                }
            }
        }

        /// <summary>A second "update references" would write its backups over the originals kept by the first one.</summary>
        [TestMethod]
        public void C4_DamagedReferenceBackup_BlocksARetry_AndUndoReportsIt()
        {
            Text(@"Tool\run.py", "print(1)"); Directory.CreateDirectory(P("dest"));
            string ini = Text(@"User\a.ini", "a=" + P(@"Tool\run.py"));
            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            var ex = new LocalOperationExecutor(cfg, guard, null, P("_audit.jsonl"));
            var updater = new LocalReferenceUpdater(guard, new LocalAnalysisService(cfg, guard, null), ex, P("_bak"));
            using (var planner = new LocalOperationPlanner(cfg, guard, null))
            {
                var plan = planner.PlanMoveOrCopy("move", new[] { P("Tool") }, P("dest"));
                Assert.IsTrue(planner.TryTakePlan(plan.PlanId, plan.ConfirmToken, out var taken, out _), string.Join("; ", plan.BlockedReasons));
                string op = ex.Execute(taken, null, CancellationToken.None).OpId;
                Assert.IsTrue(updater.RestoreReferences(op).Ok, "nothing updated yet: nothing to report");
                Assert.AreEqual(1, updater.UpdateReferences(op).Updated);

                string manifest = Directory.GetFiles(P("_bak"), "manifest.json", SearchOption.AllDirectories).Single();
                byte[] good = File.ReadAllBytes(manifest);
                File.WriteAllText(manifest, "{ damaged");
                var again = updater.UpdateReferences(op);
                Assert.IsFalse(again.Ok);
                StringAssert.Contains(again.Summary, manifest);
                var back = updater.RestoreReferences(op);
                Assert.IsFalse(back.Ok);
                StringAssert.Contains(back.Summary, manifest);

                File.WriteAllBytes(manifest, good);
                using (new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.None))
                    Assert.IsFalse(updater.RestoreReferences(op).Ok, "in use");
                Assert.IsTrue(ex.UndoOperation(op).Ok);
                Assert.AreEqual(1, updater.RestoreReferences(op).Updated, "works again once the file can be read");
                Assert.AreEqual("a=" + P(@"Tool\run.py"), File.ReadAllText(ini));
            }
        }
    }
}
