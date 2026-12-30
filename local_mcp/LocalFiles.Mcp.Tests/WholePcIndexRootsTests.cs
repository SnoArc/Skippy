using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using LocalFiles.Mcp;

namespace LocalFiles.Mcp.Tests
{
    [TestClass]
    public class WholePcIndexRootsTests
    {
        // "This PC": the user profile, every other fixed drive whole, and on
        // the system drive only top-level folders that hold data (documents, no programs). Never all of C:\.
        [TestMethod]
        public void DefaultScanRoots_ProfileFirst_NoSystemDriveRoot_NoProgramFolders()
        {
            string dbDir = Path.Combine(Path.GetTempPath(), "skippy_roots_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dbDir);
            try
            {
                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var idx = new LocalIndexService(Path.Combine(dbDir, "index.db"), cfg, guard))
                {
                    var roots = idx.GetDefaultScanRoots();
                    Console.WriteLine("roots: " + string.Join(" | ", roots));
                    string sysDrive = Path.GetPathRoot(Environment.SystemDirectory);
                    Assert.IsTrue(string.Equals(LocalPathGuard.TrimTrailing(roots[0]), LocalPathGuard.TrimTrailing(guard.UserProfile), StringComparison.OrdinalIgnoreCase),
                        "the user's own folder is searched first");
                    Assert.IsFalse(roots.Any(r => string.Equals(LocalPathGuard.TrimTrailing(r), LocalPathGuard.TrimTrailing(sysDrive), StringComparison.OrdinalIgnoreCase)),
                        "never the whole system drive");
                    foreach (string r in roots.Where(r => LocalPathGuard.IsSameOrDescendant(sysDrive, r) && !LocalPathGuard.IsSameOrDescendant(guard.UserProfile, r)))
                        Assert.IsTrue(LocalIndexService.LooksLikeSystemDriveDataFolder(r), "only data folders on C:: " + r);
                    foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady
                        && !string.Equals(d.RootDirectory.FullName, sysDrive, StringComparison.OrdinalIgnoreCase)))
                        Assert.IsTrue(roots.Any(r => LocalPathGuard.IsSameOrDescendant(r, d.RootDirectory.FullName)), "other fixed drive not covered: " + d.Name);
                }
            }
            finally
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                try { Directory.Delete(dbDir, true); } catch { }
            }
        }

        [TestMethod]
        public void LooksLikeSystemDriveDataFolder_DataYes_ProgramsTempAndEmptyNo()
        {
            string tmp = Path.Combine(Path.GetTempPath(), "skippy_df_" + Guid.NewGuid().ToString("N"));
            try
            {
                string data = Path.Combine(tmp, "現場写真"); Directory.CreateDirectory(Path.Combine(data, "2025"));
                File.WriteAllText(Path.Combine(data, "2025", "report.pdf"), "x");
                string app = Path.Combine(tmp, "VendorApp"); Directory.CreateDirectory(Path.Combine(app, "bin"));
                File.WriteAllText(Path.Combine(app, "manual.pdf"), "x");
                File.WriteAllText(Path.Combine(app, "bin", "tool.dll"), "x");
                string setup = Path.Combine(tmp, "~SetupTemp"); Directory.CreateDirectory(setup);
                File.WriteAllText(Path.Combine(setup, "readme.txt"), "x");
                string empty = Path.Combine(tmp, "libs"); Directory.CreateDirectory(empty);

                Assert.IsTrue(LocalIndexService.LooksLikeSystemDriveDataFolder(data), "documents, no programs");
                Assert.IsFalse(LocalIndexService.LooksLikeSystemDriveDataFolder(app), "has a .dll: program folder");
                Assert.IsFalse(LocalIndexService.LooksLikeSystemDriveDataFolder(setup), "temp / setup folder");
                Assert.IsFalse(LocalIndexService.LooksLikeSystemDriveDataFolder(empty), "no documents");
            }
            finally { try { Directory.Delete(tmp, true); } catch { } }
        }

        // App-state JSON files are never loose files.
        [TestMethod]
        public void AppStateJson_IsNotLoose_UserJsonStill()
        {
            var guard = new LocalPathGuard(new LocalMcpConfig());
            string home = guard.UserProfile;
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            Console.WriteLine("Level A: " + string.Join(" | ", guard.LevelARoots));
            Assert.IsTrue(LocalAnalysisService.IsAppStateJson(Path.Combine(home, "seen_emails.json"), home, guard.LevelARoots), "profile root");
            Assert.IsTrue(LocalAnalysisService.IsAppStateJson(Path.Combine(home, "cache", "articles.json"), home, guard.LevelARoots), "~\\cache");
            Assert.IsTrue(LocalAnalysisService.IsAppStateJson(Path.Combine(home, "state", "processing_state.json"), home, guard.LevelARoots), "~\\state");
            Assert.IsTrue(LocalAnalysisService.IsAppStateJson(Path.Combine(docs, "Tool", "config", "app.json"), home, guard.LevelARoots), "config folder anywhere");
            Assert.IsTrue(LocalAnalysisService.IsAppStateJson(Path.Combine(docs, ".vscode", "settings.json"), home, guard.LevelARoots), "dot-folder");
            Assert.IsFalse(LocalAnalysisService.IsAppStateJson(Path.Combine(docs, "survey_results.json"), home, guard.LevelARoots), "a JSON in Documents can be loose");
            Assert.IsFalse(LocalAnalysisService.IsAppStateJson(Path.Combine(desktop, "export.json"), home, guard.LevelARoots), "a JSON on the Desktop can be loose");
            Assert.IsFalse(LocalAnalysisService.IsAppStateJson(Path.Combine(home, "notes.txt"), home, guard.LevelARoots), "only .json / .jsonl");
        }

        // Fix B (2026-12-21): images under Pictures, videos under Videos, music under Music are already in place.
        [TestMethod]
        public void MediaAlreadyInPlace_IsNotLoose()
        {
            string pics = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            string vids = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            Assert.IsTrue(LocalAnalysisService.IsAlreadyInPlaceMedia(Path.Combine(pics, "Screenshots", "Screenshot 1.png")), "screenshot in Pictures");
            Assert.IsTrue(LocalAnalysisService.IsAlreadyInPlaceMedia(Path.Combine(vids, "clip.mp4")), "video in Videos");
            Assert.IsFalse(LocalAnalysisService.IsAlreadyInPlaceMedia(Path.Combine(pics, "report.pdf")), "a PDF in Pictures can be loose");
            Assert.IsFalse(LocalAnalysisService.IsAlreadyInPlaceMedia(Path.Combine(docs, "photo.jpg")), "a photo in Documents can be loose");
        }

        // AI-model folders are one project unit, and loose = orphan: files inside a model folder or a script project
        // (code and the data beside it) are never offered as loose files.
        [TestMethod]
        public void ModelFoldersAreProjects_And_LooseFilesAreOrphansOnly()
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "_lfm_loose_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string dbDir = Path.Combine(Path.GetTempPath(), "skippy_loose_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dbDir);
            try
            {
                string model = Path.Combine(root, "qa-model");
                Directory.CreateDirectory(Path.Combine(model, "checkpoint-100"));
                File.WriteAllText(Path.Combine(model, "checkpoint-100", "config.json"), "{}");
                File.WriteAllText(Path.Combine(model, "checkpoint-100", "model.safetensors"), "x");
                File.WriteAllText(Path.Combine(model, "training_log.txt"), "log");
                string scripts = Path.Combine(root, "rag-tool");
                Directory.CreateDirectory(scripts);
                foreach (string n in new[] { "a.py", "b.py", "c.py" }) File.WriteAllText(Path.Combine(scripts, n), "print(1)");
                File.WriteAllText(Path.Combine(scripts, "qa_dataset.jsonl"), "{}");
                string misc = Path.Combine(root, "misc");
                Directory.CreateDirectory(misc);
                File.WriteAllText(Path.Combine(misc, "estimate.xlsx"), "x");

                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var idx = new LocalIndexService(Path.Combine(dbDir, "index.db"), cfg, guard))
                {
                    idx.ScanRootsAsync(new[] { root }, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                    var looseCandidates = idx.ListAllMatchingHits(new LocalSearchQuery { Roots = new List<string> { root }, Kind = "files", ExcludeProjectFiles = true }, 1000, null)
                        .Select(h => h.Name).ToList();
                    CollectionAssert.DoesNotContain(looseCandidates, "training_log.txt", "inside an AI-model folder");
                    CollectionAssert.DoesNotContain(looseCandidates, "model.safetensors");
                    CollectionAssert.Contains(looseCandidates, "estimate.xlsx");

                    var cache = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
                    Assert.IsTrue(ScriptGroups.IsUnderScriptProject(scripts, guard.LevelARoots, guard.UserProfile, cache), "3 scripts: a script project (its jsonl is not loose)");
                    Assert.IsFalse(ScriptGroups.IsUnderScriptProject(misc, guard.LevelARoots, guard.UserProfile, cache), "a plain folder: its files can be loose");
                }
            }
            finally
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                try { Directory.Delete(root, true); } catch { }
                try { Directory.Delete(dbDir, true); } catch { }
            }
        }
    }
}
