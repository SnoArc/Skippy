using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalFiles.Mcp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LocalFiles.Mcp.Tests
{
    /// <summary>A7 (long checks: progress, Stop, other tools go on) and B3 (Stop for the loose-files scan).</summary>
    [TestClass]
    public class LongToolTests
    {
        private string _root;

        [TestInitialize]
        public void Init()
        {
            _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "_lfm_b5_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_root);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, true); } catch { }
        }

        private string BigFile(string rel, long bytes)
        {
            string p = Path.Combine(_root, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p));
            using (var fs = new FileStream(p, FileMode.Create)) fs.SetLength(bytes);
            return p;
        }

        private static string Call(int id, string tool, object args) =>
            JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method = "tools/call", @params = new { name = tool, arguments = args } });

        [TestMethod]
        public async Task A7_DuplicateCheck_SendsProgress_AnswersOthers_AndStops()
        {
            string keep = BigFile(@"keep\a.bin", 400L << 20), dup = BigFile(@"dup\a.bin", 400L << 20);
            File.WriteAllText(Path.Combine(_root, "cfg.json"), "{}");
            int interval = LocalMcpServer.RefreshHeartbeatIntervalMs;
            LocalMcpServer.RefreshHeartbeatIntervalMs = 50;
            try
            {
                using (var server = new LocalMcpServer(new LocalMcpServerOptions
                {
                    ConfigPath = Path.Combine(_root, "cfg.json"), IndexDbPath = Path.Combine(_root, "idx.db"), ContentDbPath = Path.Combine(_root, "c.db"),
                    AuditLogPath = Path.Combine(_root, "audit.jsonl"), DisableAutoScan = true, DisableWatchers = true,
                }))
                {
                    var frames = new ConcurrentQueue<JsonElement>();
                    var started = new TaskCompletionSource<bool>();
                    server.SendNotification = s =>
                    {
                        var p = JsonDocument.Parse(s).RootElement.GetProperty("params");
                        frames.Enqueue(p);
                        if (p.GetProperty("phase").GetString() == "compare") started.TrySetResult(true);
                    };
                    var args = new { targets = new[] { dup }, keep_paths = new[] { keep } };

                    var check = Task.Run(() => server.HandleLineAsync(Call(1, "plan_recycle", args)));
                    Assert.AreSame(started.Task, await Task.WhenAny(started.Task, Task.Delay(20000)), "the comparison reports progress");
                    string folder = await server.HandleLineAsync(Call(2, "list_folder", new { path = _root }));
                    Assert.IsFalse(check.IsCompleted, "list_folder answers while the check still runs");
                    StringAssert.Contains(folder, "keep");
                    // A second long tool waits for its turn, shows that it is alive, and can be stopped while waiting.
                    using (var cts = new CancellationTokenSource())
                    {
                        var waiting = Task.Run(() => server.HandleLineAsync(Call(3, "suggest_sorting", new { folders = new[] { _root } }), cts.Token));
                        await Task.Delay(200);
                        Assert.IsFalse(check.IsCompleted, "test file too small for this PC");
                        Assert.IsTrue(frames.Any(f => f.GetProperty("rpc_id").ToString() == "3"), "sign of life while waiting");
                        cts.Cancel();
                        Assert.AreSame(waiting, await Task.WhenAny(waiting, Task.Delay(2000)));
                        StringAssert.Contains(await waiting, "\"isError\":true");
                    }
                    string plan = await check;
                    StringAssert.Contains(plan, "\"isError\":false");
                    StringAssert.Contains(plan, "plan_id");
                    var last = frames.Last(f => f.GetProperty("phase").GetString() == "compare");
                    Assert.AreEqual(2, last.GetProperty("total").GetInt32());
                    Assert.AreEqual(800L << 20, last.GetProperty("bytes_total").GetInt64());

                    using (var cts = new CancellationTokenSource())
                    {
                        started = new TaskCompletionSource<bool>();
                        check = Task.Run(() => server.HandleLineAsync(Call(4, "plan_recycle", args), cts.Token));
                        await Task.WhenAny(started.Task, Task.Delay(20000));
                        cts.Cancel();
                        Assert.AreSame(check, await Task.WhenAny(check, Task.Delay(2000)), "Stop ends the check at once");
                        StringAssert.Contains(await check, "\"isError\":true");
                    }
                }
            }
            finally { LocalMcpServer.RefreshHeartbeatIntervalMs = interval; }
        }

        [TestMethod]
        public async Task B3_WholePcScan_StopsWhileReadingTheIndex()
        {
            for (int i = 0; i < 300; i++) BigFile($@"in\f{i}.txt", 1);
            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            using (var index = new LocalIndexService(Path.Combine(_root, "idx.db"), cfg, guard))
            {
                await index.ScanRootsAsync(new[] { Path.Combine(_root, "in") }, CancellationToken.None);
                var q = new LocalSearchQuery { Kind = "files" };
                Assert.AreEqual(300, index.ListAllMatchingHits(q, 1000).Count);
                using (var cts = new CancellationTokenSource())
                {
                    // Not stopped: a cancellable read gives the same rows.
                    Assert.AreEqual(300, index.ListAllMatchingHits(q, 1000, null, cts.Token).Count);
                    cts.Cancel();
                    Assert.ThrowsExactly<OperationCanceledException>(() => index.ListAllMatchingHits(q, 1000, null, cts.Token));
                    Assert.ThrowsExactly<OperationCanceledException>(() => index.ListAllMatchingPaths(q, 1000, out _, null, cts.Token));
                    Assert.ThrowsExactly<OperationCanceledException>(() => new LocalAnalysisService(cfg, guard, index).SuggestSorting(null, wholePc: true, ct: cts.Token));
                }
                Assert.AreEqual(300, index.ListAllMatchingHits(q, 1000).Count, "the index stays usable");
            }
        }

        [TestMethod]
        public void A7_B3_EveryPlannerStopsWhenAsked()
        {
            string a = BigFile(@"in\a.txt", 5), b = BigFile(@"in\b.txt", 5), dst = Path.Combine(_root, "dst");
            Directory.CreateDirectory(dst);
            BigFile(@"dst\a.txt", 5);
            string zip = Path.Combine(_root, "in.zip");
            ZipFile.CreateFromDirectory(Path.Combine(_root, "in"), zip);
            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            var analysis = new LocalAnalysisService(cfg, guard, null);
            var stop = new CancellationToken(true);
            using (var planner = new LocalOperationPlanner(cfg, guard, null))
            {
                var calls = new Dictionary<string, Action>
                {
                    ["move"] = () => planner.PlanMoveOrCopy("move", new[] { a }, dst, ct: stop),
                    ["copy"] = () => planner.PlanMoveOrCopy("copy", new[] { a }, dst, conflictMode: "skip_duplicates", ct: stop),
                    ["organize"] = () => planner.PlanOrganize("move", new List<OrganizeBucket> { new OrganizeBucket { Name = "x", DestinationDir = dst, Sources = new List<string> { a } } }, ct: stop),
                    ["rename"] = () => planner.PlanRename(new[] { (a, "c.txt") }, ct: stop),
                    ["recycle"] = () => planner.PlanRecycle(new[] { a }, ct: stop),
                    ["recycle duplicates"] = () => planner.PlanRecycle(new[] { a }, keepPaths: new[] { b }, ct: stop),
                    ["empty folders"] = () => planner.PlanRecycle(null, true, _root, ct: stop),
                    ["archive"] = () => planner.PlanArchive(new[] { a }, Path.Combine(_root, "out.zip"), stop),
                    ["extract"] = () => planner.PlanExtract(zip, Path.Combine(_root, "ex"), ct: stop),
                    ["loose files"] = () => analysis.SuggestSorting(new List<string> { Path.Combine(_root, "in") }, ct: stop),
                };
                foreach (var c in calls)
                {
                    bool stopped = false;
                    try { c.Value(); } catch (OperationCanceledException) { stopped = true; }
                    Assert.IsTrue(stopped, c.Key + " goes on after Stop");
                }
                // Not stopped: the same comparison still finds equal and different files.
                Assert.AreEqual(1, planner.PlanMoveOrCopy("copy", new[] { a }, dst, conflictMode: "skip_duplicates").SkippedCount);
                Assert.IsTrue(planner.PlanRecycle(new[] { a }, keepPaths: new[] { b }).CanExecute);
                File.WriteAllText(b, "other");
                Assert.AreEqual(1, planner.PlanRecycle(new[] { a }, keepPaths: new[] { b }).BlockedCount, "a different file is never treated as a duplicate");
            }
        }
    }
}
