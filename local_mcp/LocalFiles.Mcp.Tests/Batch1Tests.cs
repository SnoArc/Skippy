using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using LocalFiles.Mcp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LocalFiles.Mcp.Tests
{
    [TestClass]
    public class Batch1Tests
    {
        private static string MakeDocx(string dir, string name, params string[] paragraphs)
        {
            string path = Path.Combine(dir, name);
            using (var fs = new FileStream(path, FileMode.Create))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?><w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>");
                foreach (var p in paragraphs) sb.Append("<w:p><w:r><w:t>").Append(p).Append("</w:t></w:r></w:p>");
                sb.Append("</w:body></w:document>");
                var e = zip.CreateEntry("word/document.xml");
                using (var w = new StreamWriter(e.Open(), new UTF8Encoding(false))) w.Write(sb.ToString());
                var ct = zip.CreateEntry("[Content_Types].xml");
                using (var w = new StreamWriter(ct.Open())) w.Write("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"/>");
            }
            return path;
        }

        [TestMethod]
        public void BUG01_Docx_ExtractsInSandboxedLowIntegrityWorker()
        {
            string dir = Path.Combine(Path.GetTempPath(), "b1_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string docx = MakeDocx(dir, "2026-11-19_開発打合せ_議事録.docx", "田中", "太郎", "議事録テスト");

                var inProc = ExtractWorker.ExtractFile(new ExtractRequest { Path = docx, Ext = "DOCX" });
                Assert.AreEqual("ok", inProc.Status, inProc.Error);
                StringAssert.Contains(inProc.Text, "議事録テスト");
                Assert.IsFalse(inProc.Text.Contains("田中太郎"), "paragraphs must not collapse: " + inProc.Text);

                using (var client = new SandboxedExtractClient())
                {
                    var res = client.Extract(new ExtractRequest { Path = docx, Ext = "DOCX" }, 20000, out bool timedOut);
                    Assert.IsFalse(timedOut);
                    Assert.AreEqual("ok", res.Status, "sandbox: " + res.Error + " / " + client.Status);
                    StringAssert.Contains(res.Text, "議事録テスト");
                }
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        [TestMethod]
        public void BUG02_InPlaceGroupBy_MovesDirectChildren_SkipsAlreadyGrouped()
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "_LocalFilesMcpB1_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(root);
            try
            {
                string a = Path.Combine(root, "a.pdf");
                File.WriteAllText(a, "%PDF-1.4");
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var planner = new LocalOperationPlanner(cfg, guard, null))
                {
                    var p1 = planner.PlanMoveOrCopy("move", new[] { a }, root, groupBy: "type");
                    string diag = string.Join(" | ", p1.BlockedReasons) + " || " + string.Join(" | ", p1.Items.Select(i => i.Source + "=" + i.Status + ":" + i.Reason));
                    Assert.AreEqual(1, p1.Items.Count, diag);
                    var it1 = p1.Items.Single(i => i.Source.EndsWith("a.pdf"));
                    Assert.AreEqual("ok", it1.Status, it1.Reason);
                    string groupDir = Path.GetDirectoryName(it1.Destination);
                    Assert.AreNotEqual(root.TrimEnd('\\'), groupDir.TrimEnd('\\'), "must go into a group subfolder");

                    Directory.CreateDirectory(groupDir);
                    string c = Path.Combine(groupDir, "c.pdf");
                    File.WriteAllText(c, "%PDF-1.4");
                    var p2 = planner.PlanMoveOrCopy("move", new[] { a, c }, root, groupBy: "type");
                    Assert.AreEqual("ok", p2.Items.Single(i => i.Source.EndsWith("a.pdf")).Status);
                    Assert.AreEqual("skip", p2.Items.Single(i => i.Source.EndsWith("c.pdf")).Status);
                    var p3 = planner.PlanMoveOrCopy("move", new[] { groupDir }, root, groupBy: "type");
                    Assert.IsTrue(p3.Items.Count == 1 && p3.Items[0].Status != "ok", "existing group folder must not be re-sorted: " + string.Join(" | ", p3.Items.Select(i => i.Status + ":" + i.Reason)));

                    // No group_by: items already inside destination are still skipped.
                    Assert.AreEqual("skip", planner.PlanMoveOrCopy("move", new[] { a }, root).Items.Single().Status);
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public async System.Threading.Tasks.Task BUG04_BroadRoot_ExcludesProjectInteriorFiles()
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "_LocalFilesMcpB4_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string proj = Path.Combine(root, "Code", "demo");
            Directory.CreateDirectory(Path.Combine(proj, ".git"));
            try
            {
                File.WriteAllText(Path.Combine(proj, "pyproject.toml"), "[project]\nname='demo'\n");
                File.WriteAllText(Path.Combine(proj, "budget.xlsx"), "x");
                File.WriteAllText(Path.Combine(root, "report.xlsx"), "x");
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var index = new LocalIndexService(Path.Combine(root, "idx.db"), cfg, guard))
                {
                    await index.ScanRootsAsync(new[] { root }, System.Threading.CancellationToken.None);
                    var broad = index.SearchLocal(new LocalSearchQuery { Roots = new System.Collections.Generic.List<string> { root }, Kind = "files", Types = new System.Collections.Generic.List<string> { "XLSX" } });
                    Assert.AreEqual(1, broad.TotalCount, "broad root must not return project-interior files");
                    var inProj = index.SearchLocal(new LocalSearchQuery { Roots = new System.Collections.Generic.List<string> { proj }, Kind = "files", Types = new System.Collections.Generic.List<string> { "XLSX" } });
                    Assert.AreEqual(1, inProj.TotalCount, "root inside a project still finds its files");
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public async System.Threading.Tasks.Task BUG02b_InPlaceGroupBy_SortsNestedProjects()
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "_LocalFilesMcpB2b_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string code = Path.Combine(root, "Code");
            string nested = Path.Combine(code, "Image Processing", "demo");
            string direct = Path.Combine(code, "tool");
            Directory.CreateDirectory(Path.Combine(nested, ".git"));
            Directory.CreateDirectory(Path.Combine(direct, ".git"));
            try
            {
                File.WriteAllText(Path.Combine(nested, "pyproject.toml"), "[project]\nname='demo'\n");
                File.WriteAllText(Path.Combine(direct, "pyproject.toml"), "[project]\nname='tool'\n");
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var index = new LocalIndexService(Path.Combine(root, "idx.db"), cfg, guard))
                using (var planner = new LocalOperationPlanner(cfg, guard, index))
                {
                    await index.ScanRootsAsync(new[] { root }, System.Threading.CancellationToken.None);
                    var plan = planner.PlanMoveOrCopy("move", new[] { nested, direct }, code, groupBy: "project_type");
                    string diag = string.Join(" | ", plan.Items.Select(i => i.Source + "=" + i.Status + ":" + i.Reason + "->" + i.Destination));
                    Assert.IsTrue(plan.CanExecute, diag);
                    var n = plan.Items.Single(i => i.Source.EndsWith("demo"));
                    var d = plan.Items.Single(i => i.Source.EndsWith("tool"));
                    Assert.AreEqual("ok", n.Status, diag);
                    Assert.AreEqual("ok", d.Status, diag);
                    Assert.AreEqual(Path.GetDirectoryName(n.Destination), Path.GetDirectoryName(d.Destination), "both go to the same language folder: " + diag);

                    // Once sorted, a project already in its language folder is skipped.
                    string sortedDir = Path.GetDirectoryName(d.Destination);
                    Directory.CreateDirectory(sortedDir);
                    Directory.Move(direct, d.Destination);
                    await index.ScanRootsAsync(new[] { root }, System.Threading.CancellationToken.None);
                    var again = planner.PlanMoveOrCopy("move", new[] { d.Destination }, code, groupBy: "project_type");
                    Assert.AreEqual("skip", again.Items.Single().Status, string.Join(" | ", again.Items.Select(i => i.Status + ":" + i.Reason)));
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }
    }
}
