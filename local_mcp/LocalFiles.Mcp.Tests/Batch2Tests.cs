using System.Text;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LocalFiles.Mcp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LocalFiles.Mcp.Tests
{
    [TestClass]
    public class Batch2Tests
    {
        [TestMethod]
        public async Task BUG05_BUG06_ProjectsExcludeLibrary_NameContainsOr()
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "_LocalFilesMcpB2_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string proj = Path.Combine(root, "demo");
            string vault = Path.Combine(root, "Vault");
            Directory.CreateDirectory(Path.Combine(proj, ".git"));
            Directory.CreateDirectory(Path.Combine(vault, ".obsidian"));
            try
            {
                File.WriteAllText(Path.Combine(proj, "pyproject.toml"), "[project]\nname='demo'\n");
                File.WriteAllText(Path.Combine(vault, "note.md"), "# n");
                File.WriteAllText(Path.Combine(root, "N2 Kanji.txt"), "x");
                File.WriteAllText(Path.Combine(root, "Sample JLPT N3 Grammar.txt"), "x");
                File.WriteAllText(Path.Combine(root, "other.txt"), "x");
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var index = new LocalIndexService(Path.Combine(root, "idx.db"), cfg, guard))
                {
                    await index.ScanRootsAsync(new[] { root }, CancellationToken.None);
                    var roots = new List<string> { root };

                    Assert.AreEqual("library", index.TryGetProjectType(vault), "test setup: vault must be a library unit");
                    var projects = index.SearchLocal(new LocalSearchQuery { Roots = roots, Kind = "projects" });
                    Assert.AreEqual(1, projects.TotalCount, "kind=projects must exclude library folders");
                    var libs = index.SearchLocal(new LocalSearchQuery { Roots = roots, Kind = "projects", ProjectType = "library" });
                    Assert.AreEqual(1, libs.TotalCount, "explicit project_type=library still finds it");

                    var or = index.SearchLocal(new LocalSearchQuery { Roots = roots, Kind = "files", NameContains = "N2|N3|日本語" });
                    Assert.AreEqual(2, or.TotalCount, "| must mean OR");
                    var andOr = index.SearchLocal(new LocalSearchQuery { Roots = roots, Kind = "files", NameContains = "JLPT Grammar|zzz" });
                    Assert.AreEqual(1, andOr.TotalCount, "space inside an OR group means AND");
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void Classifier_UsesSourceCounts_ForGitOnlyAndMixed()
        {
            string root = Path.Combine(Path.GetTempPath(), "cls_" + Guid.NewGuid().ToString("N"));
            try
            {
                string duck = Path.Combine(root, "DuckDB"); Directory.CreateDirectory(duck);
                foreach (var n in new[] { "a.py", "b.py", "c.py" }) File.WriteAllText(Path.Combine(duck, n), "x");
                Assert.AreEqual("python", LocalIndexService.RefineBySourceCounts(duck, ("git", 9)).Type);

                string alg = Path.Combine(root, "Algorithms"); Directory.CreateDirectory(alg);
                foreach (var n in new[] { "A.cs", "B.cs" }) File.WriteAllText(Path.Combine(alg, n), "x");
                Assert.AreEqual("csharp", LocalIndexService.RefineBySourceCounts(alg, ("mixed", 3)).Type);

                string mu = Path.Combine(root, "mupdf"); Directory.CreateDirectory(Path.Combine(mu, "source"));
                for (int i = 0; i < 7; i++) File.WriteAllText(Path.Combine(mu, "source", $"f{i}.c"), "x");
                File.WriteAllText(Path.Combine(mu, "Bind.cs"), "x");
                for (int i = 0; i < 9; i++) File.WriteAllText(Path.Combine(mu, $"p{i}.py"), "x");
                Assert.AreEqual("cpp", LocalIndexService.RefineBySourceCounts(mu, ("mixed", 3)).Type);

                string bal = Path.Combine(root, "Bal"); Directory.CreateDirectory(bal);
                File.WriteAllText(Path.Combine(bal, "a.cs"), "x"); File.WriteAllText(Path.Combine(bal, "a.cpp"), "x");
                Assert.AreEqual("mixed", LocalIndexService.RefineBySourceCounts(bal, ("mixed", 3)).Type);

                string empty = Path.Combine(root, "Empty"); Directory.CreateDirectory(empty);
                Assert.AreEqual("git", LocalIndexService.RefineBySourceCounts(empty, ("git", 9)).Type);
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void ScriptFolder_BlocksLooseMoves_AllowsFolderMove_WarnsOnFlatten()
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "_LocalFilesMcpSG_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string cvt = Path.Combine(root, "CVT");
            string single = Path.Combine(root, "Misc");
            string dest = Path.Combine(root, "orphan files");
            Directory.CreateDirectory(cvt); Directory.CreateDirectory(single); Directory.CreateDirectory(dest);
            try
            {
                foreach (var n in new[] { "model.py", "dataset.py", "train.py" }) File.WriteAllText(Path.Combine(cvt, n), "x");
                File.WriteAllText(Path.Combine(cvt, "notes.txt"), "x");
                File.WriteAllText(Path.Combine(single, "tool.py"), "x");
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var planner = new LocalOperationPlanner(cfg, guard, null))
                {
                    var p1 = planner.PlanMoveOrCopy("move", new[] { Path.Combine(cvt, "model.py"), Path.Combine(single, "tool.py"), Path.Combine(cvt, "notes.txt") }, dest);
                    Assert.AreEqual("blocked", p1.Items.Single(i => i.Source.EndsWith("model.py")).Status, "script in a 3+ script folder");
                    Assert.AreEqual("ok", p1.Items.Single(i => i.Source.EndsWith("tool.py")).Status, "lone script is movable");
                    Assert.AreEqual("ok", p1.Items.Single(i => i.Source.EndsWith("notes.txt")).Status, "non-code files are movable");

                    Assert.AreEqual("ok", planner.PlanMoveOrCopy("move", new[] { cvt }, dest).Items.Single().Status, "whole folder is movable");
                    Assert.AreEqual("ok", planner.PlanMoveOrCopy("copy", new[] { Path.Combine(cvt, "model.py") }, dest).Items.Single().Status, "copy is allowed");

                    // Flatten warning: same file name from 3 folders.
                    var srcs = new List<string>();
                    foreach (var f in new[] { "A", "B", "C" })
                    {
                        string d = Path.Combine(root, f); Directory.CreateDirectory(d);
                        string fp = Path.Combine(d, "readme.txt"); File.WriteAllText(fp, f); srcs.Add(fp);
                    }
                    var p2 = planner.PlanMoveOrCopy("move", srcs, dest);
                    Assert.IsTrue(p2.Warnings.Any(w => w.Contains("preserve_folders")), string.Join(" | ", p2.Warnings));
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public async System.Threading.Tasks.Task OrphanScripts_Grep_And_SearchBreakdown()
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "_LocalFilesMcpOR_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string ws = Path.Combine(root, "ws");
            void W(string rel, string text) { string f = Path.Combine(ws, rel); Directory.CreateDirectory(Path.GetDirectoryName(f)); File.WriteAllText(f, text); }
            try
            {
                W(@"Proj\pyproject.toml", "[project]");
                W(@"Proj\main.py", "print(1)");
                W(@"CVT\model.py", "class M: pass");
                W(@"CVT\dataset.py", "class D: pass");
                W(@"CVT\train.py", "from model import M\nimport dataset\n");
                W(@"Loose\helper.py", "def h(): pass");
                W(@"Loose\runner.py", "import helper\nif __name__ == '__main__':\n    helper.h()\n");
                W(@"Lone\old.py", "print('old')");
                W(@"Conf\settings.txt", "password = hunter2\nmode = fast\n");

                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var index = new LocalIndexService(Path.Combine(root, "idx.db"), cfg, guard))
                {
                    await index.ScanRootsAsync(new[] { ws }, System.Threading.CancellationToken.None);
                    var analysis = new LocalAnalysisService(cfg, guard, index);

                    var json = System.Text.Json.JsonSerializer.Serialize(analysis.FindOrphanScripts(new List<string> { ws }, 100, includeScriptGroups: true));
                    var doc = System.Text.Json.JsonDocument.Parse(json).RootElement;
                    string StatusOf(string name) => doc.GetProperty("items").EnumerateArray()
                        .First(i => i.GetProperty("name").GetString() == name).GetProperty("status").GetString();
                    Assert.AreEqual(6, doc.GetProperty("total_scripts").GetInt32(), json); // Proj\main.py excluded
                    Assert.AreEqual("orphan", StatusOf("runner.py"));
                    Assert.AreEqual("orphan", StatusOf("old.py"));
                    Assert.AreEqual("imported", StatusOf("helper.py"));
                    Assert.AreEqual("imported", StatusOf("model.py"));
                    Assert.AreEqual("script_group", StatusOf("train.py"));
                    Assert.AreEqual(2, doc.GetProperty("orphan_count").GetInt32());
                    Assert.IsTrue(doc.GetProperty("items").EnumerateArray().First(i => i.GetProperty("name").GetString() == "runner.py").GetProperty("is_entrypoint").GetBoolean());

                    var orphansOnly = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(
                        analysis.FindOrphanScripts(new List<string> { ws }))).RootElement;
                    Assert.AreEqual(2, orphansOnly.GetProperty("items").GetArrayLength());

                    var g = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(
                        analysis.GrepLocalFiles(new List<string> { ws }, "import helper"))).RootElement;
                    Assert.AreEqual(1, g.GetProperty("total_count").GetInt32());
                    Assert.AreEqual("runner.py", g.GetProperty("items")[0].GetProperty("name").GetString());
                    var sec = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(
                        analysis.GrepLocalFiles(new List<string> { ws }, "password"))).RootElement;
                    Assert.IsFalse(sec.GetProperty("items")[0].GetProperty("text").GetString().Contains("hunter2"), "secret must be hidden");

                    var res = index.SearchLocal(new LocalSearchQuery { Roots = new List<string> { ws }, Kind = "files", Types = new List<string> { "PY" }, Limit = 2 });
                    Assert.IsTrue(res.ProjectFilesExcluded);
                    Assert.AreEqual(6, res.TotalCount);
                    Assert.AreEqual(6, res.FolderBreakdown.Sum(kv => kv.Value), "breakdown covers all matches, not just the page");
                    Assert.AreEqual(3, res.FolderBreakdown.First().Value); // CVT
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void MoveImpact_FindsReferences_Venv_AndBlocksAppData()
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string root = Path.Combine(docs, "_LocalFilesMcpMI_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string proj = Path.Combine(root, "ToolA");
            string user = Path.Combine(root, "UserOfToolA");
            string dest = Path.Combine(root, "Moved");
            Directory.CreateDirectory(Path.Combine(proj, "venv"));
            Directory.CreateDirectory(user);
            Directory.CreateDirectory(dest);
            try
            {
                File.WriteAllText(Path.Combine(proj, "venv", "pyvenv.cfg"), "home = C:\\Python313");
                File.WriteAllText(Path.Combine(proj, "run.py"), "print(1)");
                File.WriteAllText(Path.Combine(user, "setup.iss"), "[Files]\nSource: \"" + proj + "\\bin\\*\"\n");
                File.WriteAllText(Path.Combine(user, "conf.json"), "{\"p\": \"" + proj.Replace("\\", "/") + "/run.py\"}");
                File.WriteAllText(Path.Combine(user, "other.json"), "{\"p\": \"" + proj.Replace("\\", "/") + "Extra/x\"}"); // prefix only, not a reference

                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var planner = new LocalOperationPlanner(cfg, guard, null))
                {
                    var plan = planner.PlanMoveOrCopy("move", new[] { proj }, dest);
                    Assert.AreEqual("ok", plan.Items.Single().Status);
                    new LocalAnalysisService(cfg, guard, null).AddMoveImpact(plan);
                    var locs = plan.Impact.Select(r => Path.GetFileName(r.Location) + ":" + r.Kind).ToList();
                    CollectionAssert.Contains(locs, "setup.iss:file", string.Join(", ", locs));
                    CollectionAssert.Contains(locs, "conf.json:file");
                    CollectionAssert.Contains(locs, "pyvenv.cfg:venv");
                    CollectionAssert.DoesNotContain(locs, "other.json:file", "a longer folder name is not a reference");
                    Assert.AreEqual(2, plan.Impact.Single(r => r.Location.EndsWith("setup.iss")).Line);
                    Assert.IsTrue(plan.Warnings[0].Contains("参照"), plan.Warnings[0]);

                    Assert.IsTrue(LocalOperationPlanner.IsAppDataFolder(Path.Combine(docs, "Camtasia"), out _));
                    Assert.IsTrue(LocalOperationPlanner.IsAppDataFolder(Path.Combine(docs, "camtasia", "Presets"), out _));
                    Assert.IsFalse(LocalOperationPlanner.IsAppDataFolder(Path.Combine(docs, "CamtasiaProjects"), out _));
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void UpdateReferences_RewritesBacksUp_AndUndoRestores()
        {
            var map = new List<(string Old, string New)> { (@"C:\x\Tool", @"C:\y\Tool") };
            string t = LocalReferenceUpdater.ReplacePaths("a=C:\\x\\Tool\\bin b=c:/x/Tool/run c=C:\\\\x\\\\Tool d=C:\\x\\ToolBox e=\"C:\\x\\Tool\"", map, out int c);
            Assert.AreEqual("a=C:\\y\\Tool\\bin b=C:/y/Tool/run c=C:\\\\y\\\\Tool d=C:\\x\\ToolBox e=\"C:\\y\\Tool\"", t);
            Assert.AreEqual(4, c);

            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string root = Path.Combine(docs, "_LocalFilesMcpUR_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string proj = Path.Combine(root, "ToolA");
            string user = Path.Combine(root, "UserOfToolA");
            string dest = Path.Combine(root, "Moved");
            Directory.CreateDirectory(proj); Directory.CreateDirectory(user); Directory.CreateDirectory(dest);
            try
            {
                File.WriteAllText(Path.Combine(proj, "run.py"), "print(1)");
                string iss = Path.Combine(user, "setup.iss");
                string sjis = "; 日本語\r\nSource: \"" + proj + "\\bin\\*\"\r\n";
                File.WriteAllBytes(iss, Encoding.GetEncoding(932).GetBytes(sjis)); // Shift-JIS, no BOM
                string json = Path.Combine(user, "conf.json");
                File.WriteAllText(json, "{\"p\": \"" + proj.Replace("\\", "/") + "/run.py\"}", new UTF8Encoding(true));
                string lnk = Path.Combine(user, "tool.lnk");
                var shellType = Type.GetTypeFromProgID("WScript.Shell");
                object shell = Activator.CreateInstance(shellType);
                object sc = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                sc.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { Path.Combine(proj, "run.py") });
                sc.GetType().InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { proj });
                sc.GetType().InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, sc, null);

                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var planner = new LocalOperationPlanner(cfg, guard, null))
                {
                    var executor = new LocalOperationExecutor(cfg, guard, null, Path.Combine(root, "audit.jsonl"));
                    var updater = new LocalReferenceUpdater(guard, new LocalAnalysisService(cfg, guard, null), executor, Path.Combine(root, "_bak"));
                    var plan = planner.PlanMoveOrCopy("move", new[] { proj }, dest);
                    Assert.IsTrue(planner.TryTakePlan(plan.PlanId, plan.ConfirmToken, out var taken, out _));
                    var ex = executor.Execute(taken, null, CancellationToken.None);
                    Assert.IsTrue(ex.Ok, string.Join("; ", ex.Errors));
                    string moved = Path.Combine(dest, "ToolA");

                    var r = updater.UpdateReferences(ex.OpId);
                    Assert.IsTrue(r.Ok, string.Join("; ", r.Errors));
                    Assert.AreEqual(2, r.Updated, string.Join(", ", r.UpdatedLocations)); // the .lnk is not in a scanned shortcut folder
                    Assert.AreEqual(sjis.Replace(proj, moved), Encoding.GetEncoding(932).GetString(File.ReadAllBytes(iss)));
                    var jb = File.ReadAllBytes(json);
                    Assert.AreEqual(0xEF, jb[0], "BOM kept");
                    StringAssert.Contains(Encoding.UTF8.GetString(jb), moved.Replace("\\", "/") + "/run.py");
                    Assert.IsTrue(updater.UpdateReferences(ex.OpId).Summary.Contains("既に"), "second run refused");

                    var rec = updater.UpdateShortcut(lnk, Path.Combine(root, "lnk.bak"), new List<(string, string)> { (proj, moved) });
                    Assert.AreEqual(2, rec.Replacements);
                    object sc2 = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                    Assert.AreEqual(moved, (string)sc2.GetType().InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.GetProperty, null, sc2, null));

                    File.AppendAllText(json, " "); // edited after the update: must be left alone
                    var undo = executor.UndoOperation(ex.OpId);
                    Assert.IsTrue(undo.Reversed > 0);
                    var back = updater.RestoreReferences(ex.OpId);
                    Assert.AreEqual(1, back.Updated);
                    Assert.AreEqual(1, back.Skipped.Count);
                    Assert.AreEqual(sjis, Encoding.GetEncoding(932).GetString(File.ReadAllBytes(iss)));
                    Assert.AreEqual(0, updater.RestoreReferences(ex.OpId).Updated, "restore runs once");
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void OrganizationProfile_NeverOrganize_NewFolderWarning_Defaults()
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string code = Path.Combine(docs, "Code");
            var prof = OrganizationProfile.CreateDefault();
            Assert.IsNotNull(prof.NewFolderWarning(Path.Combine(code, "C#")), "C# is not the profile's CSharp");
            Assert.IsNull(prof.NewFolderWarning(Path.Combine(code, "CSharp")));
            Assert.IsNull(prof.NewFolderWarning(Path.Combine(code, "Installers")));
            Assert.IsNull(prof.NewFolderWarning(Path.Combine(docs, "Archive", "2026")));
            Assert.IsNotNull(prof.NewFolderWarning(Path.Combine(docs, "Archive", "old stuff")));
            Assert.IsNotNull(prof.NewFolderWarning(Path.Combine(docs, "Misc")), "new top-level folder in Documents");
            Assert.IsNull(prof.NewFolderWarning(Path.Combine(code, "Python", "NewTool")), "inside a language folder: free");
            CollectionAssert.AreEqual(new[] { "code", "installers", "libraries", "data", "images", "archive" }, prof.Destinations.Select(d => d.Name).ToArray(), "a personal PC: no job or estimate folders");

            string root = Path.Combine(docs, "_LocalFilesMcpOP_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string keep = Path.Combine(root, "Keep");
            string other = Path.Combine(root, "Other");
            Directory.CreateDirectory(Path.Combine(keep, "sub"));
            Directory.CreateDirectory(other);
            try
            {
                File.WriteAllText(Path.Combine(keep, "sub", "a.txt"), "a");
                File.WriteAllText(Path.Combine(other, "b.txt"), "b");
                var p = new OrganizationProfile { NeverOrganize = new List<string> { keep } };
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var planner = new LocalOperationPlanner(cfg, guard, null) { ProfileSource = () => p })
                {
                    // Moving out of, moving a parent of, or moving into a never-organize folder: blocked.
                    Assert.AreEqual("blocked", planner.PlanMoveOrCopy("move", new[] { Path.Combine(keep, "sub", "a.txt") }, other).Items.Single().Status);
                    Assert.AreEqual("blocked", planner.PlanMoveOrCopy("move", new[] { keep }, other).Items.Single().Status);
                    Assert.IsFalse(planner.PlanMoveOrCopy("copy", new[] { Path.Combine(other, "b.txt") }, keep).CanExecute);
                    // Copying out is fine; renaming inside is blocked.
                    Assert.AreEqual("ok", planner.PlanMoveOrCopy("copy", new[] { Path.Combine(keep, "sub", "a.txt") }, other).Items.Single().Status);
                    Assert.AreEqual("blocked", planner.PlanRename(new[] { (Path.Combine(keep, "sub", "a.txt"), "c.txt") }).Items.Single().Status);
                    Assert.AreEqual("ok", planner.PlanRename(new[] { (Path.Combine(other, "b.txt"), "c.txt") }).Items.Single().Status);
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void SelectiveApproval_ExcludedItemsSkip_BlockedMustBeExcluded()
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string root = Path.Combine(docs, "_LocalFilesMcpSA_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string src = Path.Combine(root, "src");
            string dest = Path.Combine(root, "dest");
            string keep = Path.Combine(root, "keep");
            Directory.CreateDirectory(src); Directory.CreateDirectory(dest); Directory.CreateDirectory(keep);
            try
            {
                foreach (var n in new[] { "a.txt", "b.txt", "c.txt" }) File.WriteAllText(Path.Combine(src, n), n);
                File.WriteAllText(Path.Combine(keep, "k.txt"), "k");
                var p = new OrganizationProfile { NeverOrganize = new List<string> { keep } };
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var planner = new LocalOperationPlanner(cfg, guard, null) { ProfileSource = () => p })
                {
                    var executor = new LocalOperationExecutor(cfg, guard, null, Path.Combine(root, "audit.jsonl"));
                    var sources = new[] { "a.txt", "b.txt", "c.txt" }.Select(n => Path.Combine(src, n)).Concat(new[] { Path.Combine(keep, "k.txt") }).ToArray();
                    var plan = planner.PlanMoveOrCopy("move", sources, dest);
                    Assert.IsFalse(plan.CanExecute, "one blocked item");
                    int blocked = plan.Items.FindIndex(i => i.Status == "blocked");
                    int b = plan.Items.FindIndex(i => i.Source.EndsWith("b.txt"));
                    Assert.IsFalse(planner.TryTakePlan(plan.PlanId, plan.ConfirmToken, new[] { b }, out _, out string err1), "blocked left checked");
                    StringAssert.Contains(err1, "ブロック");
                    Assert.IsFalse(planner.TryTakePlan(plan.PlanId, plan.ConfirmToken, Enumerable.Range(0, plan.Items.Count).ToList(), out _, out _), "nothing selected");
                    Assert.IsTrue(planner.TryTakePlan(plan.PlanId, plan.ConfirmToken, new[] { blocked, b }, out var taken, out string err));
                    var res = executor.Execute(taken, null, CancellationToken.None);
                    Assert.IsTrue(res.Ok, string.Join("; ", res.Errors));
                    Assert.IsTrue(File.Exists(Path.Combine(dest, "a.txt")));
                    Assert.IsTrue(File.Exists(Path.Combine(src, "b.txt")), "unchecked item stays");
                    Assert.IsTrue(File.Exists(Path.Combine(dest, "c.txt")));
                    Assert.IsTrue(File.Exists(Path.Combine(keep, "k.txt")));
                    Assert.IsFalse(planner.TryTakePlan(plan.PlanId, plan.ConfirmToken, null, out _, out _), "plan runs once");
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void PlanOrganize_Buckets_OneExecute_OneUndo()
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string root = Path.Combine(docs, "_LocalFilesMcpPO_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string inbox = Path.Combine(root, "inbox");
            string other = Path.Combine(root, "other");
            string code = Path.Combine(root, "Code");
            Directory.CreateDirectory(inbox); Directory.CreateDirectory(other);
            Directory.CreateDirectory(Path.Combine(code, "Python")); Directory.CreateDirectory(Path.Combine(code, "Cpp"));
            try
            {
                File.WriteAllText(Path.Combine(inbox, "a.py"), "1");
                File.WriteAllText(Path.Combine(inbox, "b.cpp"), "2");
                File.WriteAllText(Path.Combine(inbox, "same.txt"), "3");
                File.WriteAllText(Path.Combine(other, "same.txt"), "4");
                var prof = new OrganizationProfile
                {
                    Destinations = new List<ProfileDestination> { new ProfileDestination { Name = "code", Pattern = Path.Combine(code, "{language}") } },
                    LanguageFolders = new Dictionary<string, string> { ["python"] = "Python", ["cpp"] = "Cpp" },
                };
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var planner = new LocalOperationPlanner(cfg, guard, null) { ProfileSource = () => prof })
                {
                    var executor = new LocalOperationExecutor(cfg, guard, null, Path.Combine(root, "audit.jsonl"));
                    var buckets = new List<OrganizeBucket>
                    {
                        new OrganizeBucket { Name = "Python", Sources = { Path.Combine(inbox, "a.py"), Path.Combine(inbox, "same.txt") }, ProfileDestination = "code", Values = { ["language"] = "python" } },
                        new OrganizeBucket { Name = "C++", Sources = { Path.Combine(inbox, "b.cpp"), Path.Combine(other, "same.txt") }, ProfileDestination = "code", Values = { ["language"] = "Cpp" } },
                        new OrganizeBucket { Name = "Again", Sources = { Path.Combine(inbox, "a.py") }, DestinationDir = Path.Combine(code, "Cpp") },
                    };
                    var plan = planner.PlanOrganize("move", buckets);
                    Assert.AreEqual(0, plan.BlockedReasons.Count, string.Join("; ", plan.BlockedReasons));
                    Assert.AreEqual(5, plan.Items.Count);
                    var dup = plan.Items.Last();
                    Assert.AreEqual("blocked", dup.Status, "a.py is in two buckets");
                    Assert.AreEqual(4, plan.Items.Count(i => i.Status == "ok"), "same.txt goes to different folders: both fine");
                    Assert.AreEqual(Path.Combine(code, "Python", "a.py"), plan.Items[0].Destination);
                    Assert.AreEqual("C++", plan.Items[2].Bucket);

                    var bad = planner.PlanOrganize("move", new List<OrganizeBucket> { new OrganizeBucket { Name = "x", Sources = { Path.Combine(inbox, "a.py") }, ProfileDestination = "code", Values = { ["language"] = "rust" } } });
                    StringAssert.Contains(bad.BlockedReasons.Single(), "rust");

                    Assert.IsTrue(planner.TryTakePlan(plan.PlanId, plan.ConfirmToken, new[] { plan.Items.Count - 1 }, out var taken, out string err), err);
                    var ex = executor.Execute(taken, null, CancellationToken.None);
                    Assert.IsTrue(ex.Ok, string.Join("; ", ex.Errors));
                    Assert.IsTrue(File.Exists(Path.Combine(code, "Python", "a.py")));
                    Assert.IsTrue(File.Exists(Path.Combine(code, "Cpp", "b.cpp")));
                    Assert.IsTrue(File.Exists(Path.Combine(code, "Cpp", "same.txt")));
                    var undo = executor.UndoOperation(ex.OpId);
                    Assert.AreEqual(4, undo.Reversed, undo.Summary);
                    Assert.IsTrue(File.Exists(Path.Combine(inbox, "a.py")) && File.Exists(Path.Combine(other, "same.txt")));
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void PlanOrganize_ProfileAndTypedDestinations_CreateUpTo3Levels()
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string root = Path.Combine(docs, "_LocalFilesMcpPA_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(root);
            try
            {
                string f = Path.Combine(root, "old.zip");
                File.WriteAllText(f, "z");
                var prof = new OrganizationProfile { Destinations = new List<ProfileDestination> { new ProfileDestination { Name = "archive", Pattern = Path.Combine(root, "Archive", "{year}") } } };
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var planner = new LocalOperationPlanner(cfg, guard, null) { ProfileSource = () => prof })
                {
                    var executor = new LocalOperationExecutor(cfg, guard, null, Path.Combine(root, "audit.jsonl"));
                    // U12: the user's own layout (Photo-App\code) with Photo-App missing.
                    var typed = planner.PlanOrganize("move", new List<OrganizeBucket> {
                        new OrganizeBucket { Name = "code", Sources = { f }, DestinationDir = Path.Combine(root, "Photo-App", "code") } });
                    Assert.IsTrue(typed.CanExecute, string.Join("; ", typed.BlockedReasons));
                    Assert.IsTrue(typed.Warnings.Any(w => w.Contains("新規作成") && w.Contains("Photo-App")), "new folders are listed");
                    var tooDeep = planner.PlanOrganize("move", new List<OrganizeBucket> { new OrganizeBucket { Name = "t", Sources = { f }, DestinationDir = Path.Combine(root, "A", "B", "C", "D") } });
                    Assert.IsFalse(tooDeep.CanExecute, "4 missing levels stay blocked");
                    var plan = planner.PlanOrganize("move", new List<OrganizeBucket> { new OrganizeBucket { Name = "a", Sources = { f }, ProfileDestination = "archive", Values = { ["year"] = "2025" } } });
                    Assert.IsTrue(plan.CanExecute, string.Join("; ", plan.BlockedReasons));
                    Assert.IsTrue(planner.TryTakePlan(plan.PlanId, plan.ConfirmToken, out var taken, out _));
                    var ex = executor.Execute(taken, null, CancellationToken.None);
                    Assert.IsTrue(ex.Ok, string.Join("; ", ex.Errors));
                    Assert.IsTrue(File.Exists(Path.Combine(root, "Archive", "2025", "old.zip")));
                    executor.UndoOperation(ex.OpId);
                    Assert.IsTrue(File.Exists(f));
                    Assert.IsFalse(Directory.Exists(Path.Combine(root, "Archive")), "created folders removed on undo");
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void VersionBase_StripsVersionAndCopyMarkers()
        {
            string b = LocalAnalysisService.VersionBase("見積書");
            foreach (var n in new[] { "見積書_v2", "見積書 (1)", "見積書 - コピー", "見積書のコピー", "見積書_最終版", "見積書_20261210", "見積書 ver1.3", "見積書_final", "コピー ～ 見積書", "見積書_v2_最終", "見積書_R6.12.10" })
                Assert.AreEqual(b, LocalAnalysisService.VersionBase(n), n);
            Assert.AreEqual(LocalAnalysisService.VersionBase("NAS_Database"), LocalAnalysisService.VersionBase("NAS_Database_backup_20261210"));
            Assert.AreNotEqual(b, LocalAnalysisService.VersionBase("請求書"));
            Assert.AreNotEqual(LocalAnalysisService.VersionBase("Chapter1"), LocalAnalysisService.VersionBase("Chapter2"), "plain trailing digits are not versions");
        }

        [TestMethod]
        public void EmptyTree_OnlyEmptyFolders_HiddenFileIsNotEmpty()
        {
            string root = Path.Combine(Path.GetTempPath(), "_LocalFilesMcpET_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(Path.Combine(root, "a", "b", "c"));
            Directory.CreateDirectory(Path.Combine(root, "h", "x"));
            try
            {
                Assert.IsTrue(LocalOperationPlanner.IsLiveEmptyTree(Path.Combine(root, "a")));
                string hidden = Path.Combine(root, "h", "x", "desktop.ini");
                File.WriteAllText(hidden, "");
                File.SetAttributes(hidden, FileAttributes.Hidden);
                Assert.IsFalse(LocalOperationPlanner.IsLiveEmptyTree(Path.Combine(root, "h")), "a hidden file deep inside counts");
                Assert.IsFalse(LocalOperationPlanner.IsLiveEmptyTree(root));
            }
            finally { try { File.SetAttributes(Path.Combine(root, "h", "x", "desktop.ini"), FileAttributes.Normal); Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void MismatchWarning_CodeProjectIntoDataFolder()
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string root = Path.Combine(docs, "_LocalFilesMcpMM_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string proj = Path.Combine(root, "visionproj");
            Directory.CreateDirectory(proj);
            Directory.CreateDirectory(Path.Combine(root, "Data"));
            Directory.CreateDirectory(Path.Combine(root, "Code"));
            File.WriteAllText(Path.Combine(proj, "package.json"), "{}");
            string zip = Path.Combine(root, "photos.zip"); File.WriteAllText(zip, "z");
            try
            {
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var planner = new LocalOperationPlanner(cfg, guard, null))
                {
                    var bad = planner.PlanMoveOrCopy("move", new[] { proj }, Path.Combine(root, "Data"));
                    Assert.IsTrue(bad.Warnings.Any(w => w.Contains("コードのプロジェクト")), string.Join("; ", bad.Warnings));
                    var good = planner.PlanMoveOrCopy("move", new[] { proj }, Path.Combine(root, "Code"));
                    Assert.IsFalse(good.Warnings.Any(w => w.Contains("コードのプロジェクト")));
                    var dataIntoCode = planner.PlanMoveOrCopy("move", new[] { zip }, Path.Combine(root, "Code"));
                    Assert.IsTrue(dataIntoCode.Warnings.Any(w => w.Contains("コード用フォルダ")), string.Join("; ", dataIntoCode.Warnings));
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void PlanOrganize_ArchiveFromTwoFolders_KeepsParentFolderNames()
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string root = Path.Combine(docs, "_LocalFilesMcpKP_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(Path.Combine(root, "modelA"));
            Directory.CreateDirectory(Path.Combine(root, "modelB"));
            string a = Path.Combine(root, "modelA", "training.log"), b = Path.Combine(root, "modelB", "training.log");
            File.WriteAllText(a, "a"); File.WriteAllText(b, "b");
            try
            {
                var prof = new OrganizationProfile { Destinations = new List<ProfileDestination> { new ProfileDestination { Name = "archive", Pattern = Path.Combine(root, "Archive", "{year}") } } };
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var planner = new LocalOperationPlanner(cfg, guard, null) { ProfileSource = () => prof })
                {
                    var plan = planner.PlanOrganize("move", new List<OrganizeBucket> { new OrganizeBucket { Name = "old", Sources = { a, b }, ProfileDestination = "archive", Values = { ["year"] = "2025" } } });
                    Assert.IsTrue(plan.CanExecute, string.Join("; ", plan.BlockedReasons));
                    var dests = plan.Items.Select(i => i.Destination).ToList();
                    CollectionAssert.Contains(dests, Path.Combine(root, "Archive", "2025", "modelA", "training.log"));
                    CollectionAssert.Contains(dests, Path.Combine(root, "Archive", "2025", "modelB", "training.log"));
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void ListOperations_SearchesByFile_AndShowsUndoOrder()
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string root = Path.Combine(docs, "_LocalFilesMcpHI_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(Path.Combine(root, "A")); Directory.CreateDirectory(Path.Combine(root, "B")); Directory.CreateDirectory(Path.Combine(root, "C"));
            string f = Path.Combine(root, "A", "report_history.pdf");
            File.WriteAllText(f, "x");
            try
            {
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var planner = new LocalOperationPlanner(cfg, guard, null))
                {
                    var executor = new LocalOperationExecutor(cfg, guard, null, Path.Combine(root, "audit.jsonl"));
                    string Move(string src, string dst)
                    {
                        var plan = planner.PlanMoveOrCopy("move", new[] { src }, dst);
                        Assert.IsTrue(planner.TryTakePlan(plan.PlanId, plan.ConfirmToken, out var taken, out _));
                        var ex = executor.Execute(taken, null, CancellationToken.None);
                        Assert.IsTrue(ex.Ok, string.Join("; ", ex.Errors));
                        return ex.OpId;
                    }
                    string op1 = Move(f, Path.Combine(root, "B"));
                    string op2 = Move(Path.Combine(root, "B", "report_history.pdf"), Path.Combine(root, "C"));
                    var ops = executor.ListOperations("report_history", 10);
                    Assert.AreEqual(2, ops.Count);
                    Assert.AreEqual(op2, ops[0].Entry.OpId, "newest first");
                    Assert.IsNull(ops[0].BlockedBy, "the newest move can be undone");
                    Assert.AreEqual(op2, ops[1].BlockedBy, "the older move waits for the newer one");
                    Assert.AreEqual(0, executor.ListOperations("no_such_file_xyz", 10).Count);
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void RuleMatcher_SortsTopLevelFiles_SkipsNewAndPartial()
        {
            string root = Path.Combine(Path.GetTempPath(), "_LocalFilesMcpRU_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(Path.Combine(root, "sub"));
            var old = DateTime.Now.AddDays(-3);
            foreach (string n in new[] { "a.pdf", "b.DOCX", "c.zip", "~$b.docx", "z.crdownload", "sub\\inner.pdf" })
            {
                string f = Path.Combine(root, n); File.WriteAllText(f, "x"); File.SetLastWriteTime(f, old);
            }
            File.WriteAllText(Path.Combine(root, "fresh.pdf"), "x");   // modified just now
            try
            {
                var rule = new OrganizeRule
                {
                    Name = "t", Source = root, MinAgeMinutes = 60,
                    Buckets = new List<RuleBucket>
                    {
                        new RuleBucket { Name = "docs", Extensions = new List<string> { "pdf", "docx" }, Destination = Path.Combine(root, "Docs") },
                        new RuleBucket { Name = "zips", Extensions = new List<string> { ".zip" }, Destination = Path.Combine(root, "Archive", "{year}") },
                    },
                };
                var m = RuleMatcher.Match(rule, DateTime.UtcNow);
                CollectionAssert.AreEquivalent(new[] { "a.pdf", "b.DOCX" }, m[0].Files.Select(f => f.Name).ToArray());
                CollectionAssert.AreEquivalent(new[] { "c.zip" }, m[1].Files.Select(f => f.Name).ToArray());
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void SuggestSorting_ListsLooseFiles_SkipsShortcutsAndLocks()
        {
            string root = Path.Combine(Path.GetTempPath(), "_LocalFilesMcpSO_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(Path.Combine(root, "sub"));
            foreach (string n in new[] { "setup.exe", "photo.jpg", "~$doc.docx", "app.lnk", "sub\\inner.pdf" })
                File.WriteAllText(Path.Combine(root, n), "x");
            try
            {
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                var json = System.Text.Json.JsonSerializer.Serialize(new LocalAnalysisService(cfg, guard, null).SuggestSorting(new List<string> { root }));
                using (var doc = System.Text.Json.JsonDocument.Parse(json))
                {
                    var names = doc.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()).ToList();
                    CollectionAssert.AreEquivalent(new[] { "setup.exe", "photo.jpg" }, names, "top-level files only; no ~$ lock files or shortcuts");
                    var exe = doc.RootElement.GetProperty("items").EnumerateArray().First(i => i.GetProperty("name").GetString() == "setup.exe");
                    Assert.IsFalse(string.IsNullOrEmpty(exe.GetProperty("reason").GetString()));
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void TagStore_TagsFollowRename_AllOfSearch_Remove()
        {
            string root = Path.Combine(Path.GetTempPath(), "_LocalFilesMcpTG_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(Path.Combine(root, "moved"));
            string a = Path.Combine(root, "plan_A.pdf"), b = Path.Combine(root, "plan_B.pdf");
            File.WriteAllText(a, "a"); File.WriteAllText(b, "b");
            try
            {
                var store = new TagStore(Path.Combine(root, "tags.db"));
                Assert.AreEqual(3, store.SetTags(new[] { a, b }, new[] { "案件2024-031" }, false) + store.SetTags(new[] { a }, new[] { "#構造" }, false));
                string keyA = TagStore.FileKey(a);
                string a2 = Path.Combine(root, "moved", "plan_A_rev2.pdf");
                File.Move(a, a2);
                // Resolver stands in for the index: finds the file by its key.
                Func<string, string> resolve = key => Directory.EnumerateFiles(root, "*.pdf", SearchOption.AllDirectories).FirstOrDefault(f => TagStore.FileKey(f) == key);
                var both = store.Find(new[] { "案件2024-031", "構造" }, resolve);
                Assert.AreEqual(1, both.Count);
                if (keyA.StartsWith("id:")) Assert.AreEqual(a2, both[0].Path, "the tag follows the renamed file");
                Assert.AreEqual(2, store.Find(new[] { "案件2024-031" }, resolve).Count);
                CollectionAssert.AreEquivalent(new[] { "案件2024-031", "構造" }, store.ListTags().Select(t => t.Tag).ToArray());
                store.SetTags(new[] { b }, new[] { "案件2024-031" }, remove: true);
                Assert.AreEqual(1, store.Find(new[] { "案件2024-031" }, resolve).Count);
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void ReviewFixes_TagCase_ReservedParents_PartialFiles()
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "_LocalFilesMcpRF_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(root);
            string f = Path.Combine(root, "a.pdf"); File.WriteAllText(f, "x");
            string bigTmp = Path.Combine(root, "fine_tune_dataset_part_01.tmp"); File.WriteAllBytes(bigTmp, new byte[8192]);
            string smallTmp = Path.Combine(root, "x.tmp"); File.WriteAllText(smallTmp, "t");
            string qb = Path.Combine(root, "movie.mkv.!qB"); File.WriteAllText(qb, "q");
            try
            {
                var store = new TagStore(Path.Combine(root, "tags.db"));
                store.SetTags(new[] { f }, new[] { "Urgent" }, false);
                store.SetTags(new[] { f }, new[] { "urgent" }, false);
                Assert.AreEqual(1, store.ListTags().Single().Count, "Urgent and urgent are one tag");

                Assert.IsFalse(RuleMatcher.IsPartialOrLock(new FileInfo(bigTmp)), "a large .tmp can be real data");
                Assert.IsTrue(RuleMatcher.IsPartialOrLock(new FileInfo(smallTmp)));
                Assert.IsTrue(RuleMatcher.IsPartialOrLock(new FileInfo(qb)));

                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var planner = new LocalOperationPlanner(cfg, guard, null))
                {
                    var plan = planner.PlanMoveOrCopy("move", new[] { f }, Path.Combine(root, "CON", "code"), allowProfileParents: true);
                    Assert.IsFalse(plan.CanExecute);
                    Assert.IsTrue(plan.BlockedReasons.Any(r => r.Contains("CON")), string.Join("; ", plan.BlockedReasons));
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public async Task ContentBlind_ReadTextPreviewRefused_OnlyWhenFlagged()
        {
            string root = Path.Combine(Path.GetTempPath(), "_LocalFilesMcpCB_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(root);
            string f = Path.Combine(root, "meeting_note.txt");
            File.WriteAllText(f, "給与 300,000 円");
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
                    string Req(int id, bool blind) => System.Text.Json.JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0", id, method = "tools/call",
                        @params = new { name = "read_text_preview", arguments = new { path = f, content_blind = blind } },
                    });
                    string blocked = await server.HandleLineAsync(Req(2, true));
                    StringAssert.Contains(blocked, "\"isError\":true", blocked);
                    Assert.IsFalse(blocked.Contains("300,000"), "no file text in the refusal");
                    string open = await server.HandleLineAsync(Req(3, false));
                    StringAssert.Contains(open, "300,000", open);
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void ServerMessages_EnglishWithLangOption_JapaneseByDefault()
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "_LocalFilesMcpLG_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(root);
            string f = Path.Combine(root, "a.pdf"); File.WriteAllText(f, "x");
            var cfg = new LocalMcpConfig();
            var guard = new LocalPathGuard(cfg);
            try
            {
                using (var planner = new LocalOperationPlanner(cfg, guard, null))
                {
                    var jp = planner.PlanMoveOrCopy("move", new[] { f }, Path.Combine(root, "CON", "x"), allowProfileParents: true);
                    Assert.IsTrue(jp.BlockedReasons.Any(r => r.Contains("予約名")), string.Join("; ", jp.BlockedReasons));
                    L.English = true;
                    var en = planner.PlanMoveOrCopy("move", new[] { f }, Path.Combine(root, "CON", "x"), allowProfileParents: true);
                    Assert.IsTrue(en.BlockedReasons.Any(r => r.Contains("Windows reserved names") && r.Contains("CON")), string.Join("; ", en.BlockedReasons));
                    Assert.AreEqual("Never-organize folder.", L.T("整理しないフォルダです。 / Never-organize folder."), "bilingual fallback uses the English half");
                }
            }
            finally { L.English = false; try { Directory.Delete(root, true); } catch { } }
        }

        // ---- More tests ----

        [TestMethod]
        public void Dashboard_EmptyFolders_SkipsNeverOrganizeAndProjects()
        {
            string root = Path.Combine(Path.GetTempPath(), "_LocalFilesMcpDB_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            foreach (string d in new[] { "empty1", "nested\\inner\\deeper", "never", "proj", "full" })
                Directory.CreateDirectory(Path.Combine(root, d));
            File.WriteAllText(Path.Combine(root, "full", "keep.txt"), "x");
            try
            {
                var prof = new OrganizationProfile { NeverOrganize = new List<string> { Path.Combine(root, "never") } };
                string proj = Path.Combine(root, "proj");
                int n = LocalMcpServer.CountEmptyFolders(new[] { root }, prof, _ => false, d => string.Equals(d, proj, StringComparison.OrdinalIgnoreCase));
                Assert.AreEqual(2, n, "empty1 and the top of the nested empty chain; never-organize, project and non-empty folders are not counted");
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public async Task English_PreviewRefusal_RuleAndTagMessages()
        {
            string root = Path.Combine(Path.GetTempPath(), "_LocalFilesMcpEN_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(root);
            string f = Path.Combine(root, "meeting_note.txt");
            File.WriteAllText(f, "給与 300,000 円");
            L.English = true;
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
                    string Call(int id, string name, object args) => System.Text.Json.JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method = "tools/call", @params = new { name, arguments = args } });
                    string Text(string resp) => System.Text.Json.JsonDocument.Parse(resp).RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString();

                    string preview = Text(await server.HandleLineAsync(Call(2, "read_text_preview", new { path = f, content_blind = true })));
                    StringAssert.Contains(preview, "Content-blind mode");
                    Assert.IsFalse(preview.Contains("本文非送信") || preview.Contains("300,000"), preview);

                    string rule = Text(await server.HandleLineAsync(Call(3, "plan_rule", new { name = "__no_such_rule__" })));
                    StringAssert.Contains(rule, "was not found");
                    StringAssert.Contains(rule, "__no_such_rule__");

                    // remove = true on an untagged file: changes nothing in the tag database, only checks the message.
                    string tag = Text(await server.HandleLineAsync(Call(4, "tag_files", new { paths = new[] { f }, tags = new[] { "_en_test" }, remove = true })));
                    StringAssert.Contains(tag, "Removed tags from 1 files.");
                }
                Assert.AreEqual("Folder", L.T("フォルダ"), "search_tags folder type");
            }
            finally { L.English = false; try { Directory.Delete(root, true); } catch { } }
        }
    }
}
