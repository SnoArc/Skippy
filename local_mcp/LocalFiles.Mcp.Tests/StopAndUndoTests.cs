using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using LocalFiles.Mcp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LocalFiles.Mcp.Tests
{
    /// <summary>A4 (forced stop during a copy) and B4 (partly failed or stopped Undo).</summary>
    [TestClass]
    public class StopAndUndoTests
    {
        private string _root;
        private string _audit;

        [TestInitialize]
        public void Init()
        {
            _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "_lfm_b4_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_root);
            _audit = Path.Combine(_root, "audit.jsonl");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, true); } catch { }
        }

        private string P(params string[] parts) => Path.Combine(new[] { _root }.Concat(parts).ToArray());

        private string Write(string text, params string[] parts)
        {
            string p = P(parts);
            Directory.CreateDirectory(Path.GetDirectoryName(p));
            File.WriteAllText(p, text);
            return p;
        }

        private static long Ms(string path) => new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds();

        /// <summary>What the log holds after a forced stop: the header and one step, no final record.</summary>
        private LocalOperationExecutor Crashed(string type, LocalAuditItem step, List<string> createdDirs = null, DateTime? startUtc = null)
        {
            string time = (startUtc ?? DateTime.UtcNow.AddMinutes(-1)).ToString("o");
            var head = new LocalAuditEntry { OpId = "loc_crash", TimestampUtc = time, OperationType = type, State = "in_progress" };
            var rec = new LocalAuditEntry { OpId = "loc_crash", TimestampUtc = time, OperationType = type, State = "in_progress", RecordKind = "step", Step = step, CreatedDirs = createdDirs, Items = null };
            File.WriteAllLines(_audit, new[] { JsonSerializer.Serialize(head), JsonSerializer.Serialize(rec) });
            return Executor();
        }

        private LocalOperationExecutor Executor()
        {
            var cfg = new LocalMcpConfig();
            return new LocalOperationExecutor(cfg, new LocalPathGuard(cfg), null, _audit);
        }

        private static LocalPlan Take(LocalOperationPlanner planner, LocalPlan plan)
        {
            Assert.IsTrue(planner.TryTakePlan(plan.PlanId, plan.ConfirmToken, out var taken, out string err), err);
            return taken;
        }

        private string[] Partials() => Directory.GetFiles(_root, "~*", SearchOption.AllDirectories);

        [TestMethod]
        public void A4_FolderCopyStoppedByForce_UndoKeepsWhatTheUserAdded()
        {
            string a = Write("aaa", "src", "a.txt"), b = Write("bbb", "src", "sub", "b.txt"), c = Write("ccc", "src", "sub", "c.txt");
            foreach (string f in new[] { a, b, c })
            {
                string copy = f.Replace(P("src"), P("dst", "src"));
                Directory.CreateDirectory(Path.GetDirectoryName(copy));
                File.Copy(f, copy);
            }
            File.WriteAllText(P("dst", "src", "sub", "c.txt"), "edited by the user");
            Write("mine", "dst", "src", "mine.txt");
            string partial = LocalOperationExecutor.PartialPath(P("dst", "src", "sub", "d.txt"), "abcd1234");
            File.WriteAllText(partial, "half");

            var undo = Crashed("copy", new LocalAuditItem { Source = P("src"), Destination = P("dst", "src"), IsDirectory = true, PartialToken = "abcd1234", Phase = "intent" },
                new List<string> { P("dst") }).UndoOperation(null);

            Assert.IsTrue(undo.Ok, string.Join("; ", undo.Errors));
            Assert.AreEqual(2, undo.SkippedEdited);
            Assert.IsFalse(File.Exists(partial));
            Assert.IsFalse(File.Exists(P("dst", "src", "a.txt")));
            Assert.IsFalse(File.Exists(P("dst", "src", "sub", "b.txt")));
            Assert.AreEqual("edited by the user", File.ReadAllText(P("dst", "src", "sub", "c.txt")));
            Assert.AreEqual("mine", File.ReadAllText(P("dst", "src", "mine.txt")));
            Assert.AreEqual(3, Directory.GetFiles(P("src"), "*", SearchOption.AllDirectories).Length, "the source is untouched");
        }

        [TestMethod]
        public void A4_FileCopyStoppedByForce_RemovesLeftoverAndTheFolderMadeForIt()
        {
            string src = Write("complete", "src", "a.txt");
            string dst = P("dst", "2026", "a.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(dst));
            File.WriteAllText(LocalOperationExecutor.PartialPath(dst, "abcd1234"), "comp");
            var undo = Crashed("copy", new LocalAuditItem { Source = src, Destination = dst, SizeBytes = 8, DestModifiedUtcMs = Ms(src), PartialToken = "abcd1234", Phase = "intent" },
                new List<string> { P("dst"), P("dst", "2026") }).UndoOperation(null);
            Assert.IsTrue(undo.Ok, string.Join("; ", undo.Errors));
            Assert.AreEqual(1, undo.Reversed);
            Assert.IsFalse(Directory.Exists(P("dst")), "folders made for the copy are gone too");
            Assert.AreEqual("complete", File.ReadAllText(src));
        }

        [TestMethod]
        public void A4_ZipStoppedByForce_LeavesAZipTheUserMadeLater()
        {
            string zip = P("out.zip");
            File.WriteAllText(LocalOperationExecutor.PartialPath(zip, "abcd1234"), "half");
            File.WriteAllText(zip, "made by the user after the crash");
            var undo = Crashed("archive", new LocalAuditItem { Destination = zip, PartialToken = "abcd1234", Phase = "intent" }).UndoOperation(null);
            Assert.IsTrue(undo.Ok, string.Join("; ", undo.Errors));
            Assert.AreEqual(0, Partials().Length);
            Assert.IsTrue(File.Exists(zip));
        }

        [TestMethod]
        public void A4_ExtractStoppedByForce_LeavesFilesThatWereThereBefore()
        {
            Write("one", "in", "one.txt"); Write("two", "in", "sub", "two.txt"); Write("old", "in", "old.txt");
            ZipFile.CreateFromDirectory(P("in"), P("in.zip"));
            string old = Write("old", "ex", "old.txt");
            File.SetCreationTimeUtc(old, DateTime.UtcNow.AddDays(-2));
            Write("one", "ex", "one.txt");
            Directory.CreateDirectory(P("ex", "sub"));
            File.WriteAllText(LocalOperationExecutor.PartialPath(P("ex", "sub", "two.txt"), "abcd1234"), "t");
            var undo = Crashed("extract", new LocalAuditItem { Source = P("in.zip"), Destination = P("ex"), IsDirectory = true, PartialToken = "abcd1234", Phase = "intent" }).UndoOperation(null);
            Assert.IsTrue(undo.Ok, string.Join("; ", undo.Errors));
            Assert.IsTrue(File.Exists(old), "was there before the extract");
            Assert.IsFalse(File.Exists(P("ex", "one.txt")));
            Assert.IsFalse(Directory.Exists(P("ex", "sub")));
            Assert.AreEqual(0, Partials().Length);
        }

        [TestMethod]
        public void A4_CancelledCopy_LeavesNothing_AndNormalCopyHasNoLeftover()
        {
            Directory.CreateDirectory(P("src")); Directory.CreateDirectory(P("dst"));
            File.WriteAllBytes(P("src", "big.bin"), new byte[5 * 1024 * 1024]);
            var when = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(P("src", "big.bin"), when);
            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            var ex = Executor();
            using (var planner = new LocalOperationPlanner(cfg, guard, null))
            using (var cts = new CancellationTokenSource())
            {
                var r = ex.Execute(Take(planner, planner.PlanMoveOrCopy("copy", new[] { P("src", "big.bin") }, P("dst"))), p => { if (p.BytesDone > 1024 * 1024) cts.Cancel(); }, cts.Token);
                Assert.IsTrue(r.Cancelled);
                Assert.AreEqual(0, Directory.GetFileSystemEntries(P("dst")).Length);

                r = ex.Execute(Take(planner, planner.PlanMoveOrCopy("copy", new[] { P("src", "big.bin") }, P("dst"))), null, CancellationToken.None);
                Assert.IsTrue(r.Ok, string.Join("; ", r.Errors));
                Assert.AreEqual(1, Directory.GetFileSystemEntries(P("dst")).Length);
                Assert.AreEqual(when, File.GetLastWriteTimeUtc(P("dst", "big.bin")));
                Assert.IsTrue(ex.UndoOperation(r.OpId).Ok);
                Assert.AreEqual(0, Directory.GetFileSystemEntries(P("dst")).Length);
            }
        }

        [TestMethod]
        public void A4_RestoreSource_IgnoresAHalfFileFromAnEarlierTry()
        {
            string copy = Write("the only complete copy", "dst", "a.txt");
            Directory.CreateDirectory(P("src"));
            var res = new LocalUndoResult();
            Assert.IsTrue(LocalOperationExecutor.RestoreSingleSource(copy, P("src", "a.txt"), res), string.Join("; ", res.Errors));
            Assert.AreEqual("the only complete copy", File.ReadAllText(P("src", "a.txt")));
            Assert.AreEqual(0, Partials().Length);
        }

        [TestMethod]
        public void B4_PartlyFailedUndo_RestoresOnlyReferencesOfFilesThatAreBack()
        {
            string a = P("ToolA"), b = P("ToolB"), dest = P("Moved");
            Write("print(1)", "ToolA", "run.py"); Write("print(2)", "ToolB", "run.py"); Directory.CreateDirectory(dest);
            string Both(string x, string y) => "a=" + x + "\\run.py\r\nb=" + y + "\\run.py\r\n";
            string both = Write(Both(a, b), "User", "both.ini"), onlyB = Write("b=" + b + "\\run.py", "User", "b.ini"), onlyA = Write("a=" + a + "\\run.py", "User", "a.ini");
            string na = Path.Combine(dest, "ToolA"), nb = Path.Combine(dest, "ToolB");

            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            var ex = Executor();
            var updater = new LocalReferenceUpdater(guard, new LocalAnalysisService(cfg, guard, null), ex, P("_bak"));
            using (var planner = new LocalOperationPlanner(cfg, guard, null))
            {
                var r = ex.Execute(Take(planner, planner.PlanMoveOrCopy("move", new[] { a, b }, dest)), null, CancellationToken.None);
                Assert.IsTrue(r.Ok, string.Join("; ", r.Errors));
                Assert.AreEqual(3, updater.UpdateReferences(r.OpId).Updated);
                Assert.AreEqual(Both(na, nb), File.ReadAllText(both));

                Write("in the way", "ToolB", "other.txt");   // ToolB cannot go back
                var undo = ex.UndoOperation(r.OpId);
                Assert.AreEqual(1, undo.Reversed); Assert.AreEqual(1, undo.Failed);
                var back = updater.RestoreReferences(r.OpId);
                Assert.IsTrue(back.Ok, string.Join("; ", back.Errors));
                Assert.AreEqual(Both(a, nb), File.ReadAllText(both), "only ToolA is back");
                Assert.AreEqual("b=" + nb + "\\run.py", File.ReadAllText(onlyB));
                Assert.AreEqual("a=" + a + "\\run.py", File.ReadAllText(onlyA));

                Directory.Delete(b, true);                   // the user clears the way and repeats the Undo
                undo = ex.UndoOperation(r.OpId);
                Assert.IsTrue(undo.Ok, string.Join("; ", undo.Errors));
                back = updater.RestoreReferences(r.OpId);
                Assert.AreEqual(2, back.Updated);
                Assert.AreEqual(0, back.Skipped.Count, string.Join("; ", back.Skipped));
                Assert.AreEqual(Both(a, b), File.ReadAllText(both));
                Assert.AreEqual("b=" + b + "\\run.py", File.ReadAllText(onlyB));
            }
        }

        [TestMethod]
        public void B4_StoppedUndo_CanBeRepeated()
        {
            var files = Enumerable.Range(1, 4).Select(i => Write("x" + i, "src", "f" + i + ".txt")).ToArray();
            Directory.CreateDirectory(P("dst"));
            var cfg = new LocalMcpConfig();
            var ex = Executor();
            using (var planner = new LocalOperationPlanner(cfg, new LocalPathGuard(cfg), null))
            using (var cts = new CancellationTokenSource())
            {
                var r = ex.Execute(Take(planner, planner.PlanMoveOrCopy("move", files, P("dst"))), null, CancellationToken.None);
                Assert.IsTrue(r.Ok, string.Join("; ", r.Errors));
                var undo = ex.UndoOperation(r.OpId, false, p => { if (p.Done == 1) cts.Cancel(); }, cts.Token);
                Assert.IsTrue(undo.Cancelled);
                Assert.AreEqual(2, undo.Reversed);
                Assert.AreEqual("partially_undone", ex.FindAuditEntry(r.OpId).State);
                undo = ex.UndoOperation(r.OpId);
                Assert.IsTrue(undo.Ok, undo.Summary + string.Join("; ", undo.Errors));
                Assert.AreEqual(2, undo.Reversed);
                Assert.IsTrue(files.All(File.Exists));
            }
        }
    }
}
