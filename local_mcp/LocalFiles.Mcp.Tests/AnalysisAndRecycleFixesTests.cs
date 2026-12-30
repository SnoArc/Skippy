using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using LocalFiles.Mcp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LocalFiles.Mcp.Tests
{
    [TestClass]
    public class AnalysisAndRecycleFixesTests
    {
        private static string NewTempDir()
        {
            string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string d = Path.Combine(baseDir, "_lfm_fix17_" + Guid.NewGuid().ToString("N").Substring(0, 10));
            Directory.CreateDirectory(d);
            return d;
        }

        [TestMethod]
        public void AnalyzeDiskUsage_ReturnsByExtensionWithCompressibility_AndSubfolderUnindexedIsZero()
        {
            string root = NewTempDir();
            try
            {
                File.WriteAllBytes(Path.Combine(root, "scan1.png"), new byte[4096]);
                File.WriteAllBytes(Path.Combine(root, "scan2.png"), new byte[8192]);
                File.WriteAllText(Path.Combine(root, "data.json"), new string('A', 6000));
                File.WriteAllBytes(Path.Combine(root, "runtime.dll"), new byte[5000]);
                File.WriteAllBytes(Path.Combine(root, "drawing.pdf"), new byte[3000]);

                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                var analysis = new LocalAnalysisService(cfg, guard, null);

                string json = JsonSerializer.Serialize(analysis.AnalyzeDiskUsage(root, depth: 2, topFiles: 10));
                using (var doc = JsonDocument.Parse(json))
                {
                    var r = doc.RootElement;
                    Assert.IsFalse(r.GetProperty("root_is_volume").GetBoolean(), "Temp subfolder is not a volume root.");
                    Assert.AreEqual(0L, r.GetProperty("unindexed_or_excluded_bytes").GetInt64(), "Subfolder scan must not report whole-drive remainder as unindexed_or_excluded_bytes.");

                    var exts = r.GetProperty("by_extension").EnumerateArray().ToList();
                    Assert.IsTrue(exts.Count >= 4, "Expected at least 4 extensions in by_extension.");

                    var png = exts.First(e => e.GetProperty("ext").GetString() == "PNG");
                    Assert.AreEqual(2L, png.GetProperty("file_count").GetInt64());
                    Assert.AreEqual("already_compressed", png.GetProperty("compressibility").GetString());

                    var js = exts.First(e => e.GetProperty("ext").GetString() == "JSON");
                    Assert.AreEqual("high", js.GetProperty("compressibility").GetString());

                    var dll = exts.First(e => e.GetProperty("ext").GetString() == "DLL");
                    Assert.AreEqual("moderate", dll.GetProperty("compressibility").GetString());

                    var pdf = exts.First(e => e.GetProperty("ext").GetString() == "PDF");
                    Assert.AreEqual("already_compressed", pdf.GetProperty("compressibility").GetString());
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void FindDuplicates_RespectsNeverOrganize_ReportsSkippedProjectOrApp_AndSupportsOptIn()
        {
            string root = NewTempDir();
            string dbDir = NewTempDir();
            try
            {
                string normalDir = Path.Combine(root, "Docs");
                string neverDir = Path.Combine(root, "NeverTouch");
                string appA = Path.Combine(root, "Code", "ImgProj", "dist", "PipelineApp");
                string appB = Path.Combine(root, "Code", "ImgProj", "Executable", "v2", "PipelineApp");
                Directory.CreateDirectory(normalDir);
                Directory.CreateDirectory(neverDir);
                Directory.CreateDirectory(Path.Combine(appA, "_internal"));
                Directory.CreateDirectory(Path.Combine(appB, "_internal"));

                byte[] docBytes = Enumerable.Range(0, 4096).Select(i => (byte)(i % 251)).ToArray();
                File.WriteAllBytes(Path.Combine(normalDir, "plan.pdf"), docBytes);
                File.WriteAllBytes(Path.Combine(normalDir, "plan (2).pdf"), docBytes);

                byte[] neverBytes = Enumerable.Range(0, 4096).Select(i => (byte)((i * 7) % 251)).ToArray();
                File.WriteAllBytes(Path.Combine(neverDir, "keep.dat"), neverBytes);
                File.WriteAllBytes(Path.Combine(neverDir, "keep_copy.dat"), neverBytes);

                // Two PyInstaller-like bundles (*.exe + _internal\) containing identical DLLs
                byte[] dllBytes = Enumerable.Range(0, 8192).Select(i => (byte)((i * 13) % 251)).ToArray();
                File.WriteAllBytes(Path.Combine(appA, "PipelineApp.exe"), new byte[] { (byte)'M', (byte)'Z', 0, 0 });
                File.WriteAllBytes(Path.Combine(appA, "_internal", "phi.dll"), dllBytes);
                File.WriteAllBytes(Path.Combine(appB, "PipelineApp.exe"), new byte[] { (byte)'M', (byte)'Z', 0, 0 });
                File.WriteAllBytes(Path.Combine(appB, "_internal", "phi.dll"), dllBytes);

                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var idx = new LocalIndexService(Path.Combine(dbDir, "index.db"), cfg, guard))
                {
                    idx.ScanRootsAsync(new[] { root }, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                    var analysis = new LocalAnalysisService(cfg, guard, idx)
                    {
                        NeverOrganizeOverride = p => LocalPathGuard.IsSameOrDescendant(neverDir, p),
                    };

                    // Default run: excludes neverOrganize AND excludes app/build interiors, reporting skipped_project_or_app!
                    string defJson = JsonSerializer.Serialize(analysis.FindDuplicates(new List<string> { root }, minSizeBytes: 100));
                    using (var doc = JsonDocument.Parse(defJson))
                    {
                        var r = doc.RootElement;
                        Assert.AreEqual(1, r.GetProperty("group_count").GetInt32(), "Only Docs/plan.pdf group should be returned by default: " + defJson);
                        Assert.IsTrue(r.GetProperty("skipped_never_organize").GetInt32() >= 1, "NeverOrganize folder must be skipped and counted.");
                        Assert.IsTrue(r.GetProperty("skipped_project_or_app").GetInt32() >= 2, "App/build DLLs must be counted in skipped_project_or_app: " + defJson);
                        Assert.IsTrue(r.GetProperty("skipped_project_or_app_bytes").GetInt64() >= 16384L);
                        string note = r.GetProperty("skip_note").GetString() ?? "";
                        StringAssert.Contains(note, "include_projects_and_apps: true");
                        Assert.IsFalse(string.IsNullOrEmpty(r.GetProperty("duplicate_snapshot_id").GetString()));
                        Assert.AreEqual(1, r.GetProperty("total_duplicate_files").GetInt32());
                    }

                    // Opt-in includeProjectsAndApps=true: finds the identical phi.dll across dist & Executable too!
                    string optJson = JsonSerializer.Serialize(analysis.FindDuplicates(new List<string> { root }, minSizeBytes: 100, includeProjectsAndApps: true));
                    using (var doc = JsonDocument.Parse(optJson))
                    {
                        var r = doc.RootElement;
                        Assert.AreEqual(2, r.GetProperty("group_count").GetInt32(), "With includeProjectsAndApps=true, phi.dll duplicate must be found: " + optJson);
                        Assert.AreEqual(0, r.GetProperty("skipped_project_or_app").GetInt32());
                        StringAssert.Contains(optJson, "phi.dll");
                        Assert.IsFalse(optJson.Contains("keep_copy.dat"), "neverOrganize must remain excluded even with includeProjectsAndApps=true.");
                    }
                }
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
                try { Directory.Delete(dbDir, true); } catch { }
            }
        }

        [TestMethod]
        public void DuplicateSnapshot_ResolvesTargetsAndKeptCopies_ForPlanRecycle()
        {
            string root = NewTempDir();
            try
            {
                string subA = Path.Combine(root, "SubA");
                string subB = Path.Combine(root, "SubB");
                Directory.CreateDirectory(subA);
                Directory.CreateDirectory(subB);

                byte[] b1 = Enumerable.Range(0, 2048).Select(i => (byte)(i % 199)).ToArray();
                byte[] b2 = Enumerable.Range(0, 3072).Select(i => (byte)((i * 5) % 199)).ToArray();
                string g1Keep = Path.Combine(subA, "report.pdf");
                string g1Dup = Path.Combine(subA, "report (2).pdf");
                string g2Keep = Path.Combine(subB, "sheet.pdf");
                string g2Dup = Path.Combine(subB, "sheet (2).pdf");
                File.WriteAllBytes(g1Keep, b1);
                File.WriteAllBytes(g1Dup, b1);
                File.WriteAllBytes(g2Keep, b2);
                File.WriteAllBytes(g2Dup, b2);

                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                var analysis = new LocalAnalysisService(cfg, guard, null);
                var planner = new LocalOperationPlanner(cfg, guard, null);

                string json = JsonSerializer.Serialize(analysis.FindDuplicates(new List<string> { root }, minSizeBytes: 100));
                string snapId;
                using (var doc = JsonDocument.Parse(json))
                    snapId = doc.RootElement.GetProperty("duplicate_snapshot_id").GetString();

                // Full snapshot resolves both copies and both kept originals
                Assert.IsTrue(LocalAnalysisService.TryResolveDuplicateSnapshot(snapId, null, null, out var allTargets, out var allKeeps, out string err), err);
                Assert.AreEqual(2, allTargets.Count);
                Assert.AreEqual(2, allKeeps.Count);
                Assert.IsFalse(allTargets.Any(p => string.Equals(p, g1Keep, StringComparison.OrdinalIgnoreCase)));
                Assert.IsFalse(allTargets.Any(p => string.Equals(p, g2Keep, StringComparison.OrdinalIgnoreCase)));

                var plan = planner.PlanRecycle(allTargets, keepPaths: allKeeps);
                Assert.IsTrue(plan.CanExecute, string.Join("; ", plan.BlockedReasons.Concat(plan.Items.Select(i => i.Reason))));
                Assert.AreEqual(2, plan.ActionableCount);

                // folder_prefix filter restricts to SubA only
                Assert.IsTrue(LocalAnalysisService.TryResolveDuplicateSnapshot(snapId, null, subA, out var subATargets, out var subAKeeps, out err), err);
                Assert.AreEqual(1, subATargets.Count);
                Assert.AreEqual(g1Dup, subATargets[0], true);
                Assert.AreEqual(1, subAKeeps.Count);
                Assert.AreEqual(g1Keep, subAKeeps[0], true);
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void PlanRecycle_DisposableBuildOutput_RequiresOptIn_AndRealAppsStayBlocked()
        {
            string root = NewTempDir();
            try
            {
                // 1. Disposable PyInstaller build output under Code\Image Processing\dist\PipelineApp (no .git or pyproject.toml)
                string imgProj = Path.Combine(root, "Code", "Image Processing");
                string buildOut = Path.Combine(imgProj, "dist", "PipelineApp");
                Directory.CreateDirectory(Path.Combine(buildOut, "_internal"));
                File.WriteAllText(Path.Combine(imgProj, "CLAUDE.md"), "# dev project");
                File.WriteAllBytes(Path.Combine(buildOut, "PipelineApp.exe"), new byte[1024]);
                File.WriteAllBytes(Path.Combine(buildOut, "_internal", "lib.dll"), new byte[2048]);

                // 2. Real standalone portable app (NOT in a build output folder or dev tree)
                string realApp = Path.Combine(root, "Tools", "CoolPortableApp");
                Directory.CreateDirectory(Path.Combine(realApp, "_internal"));
                File.WriteAllBytes(Path.Combine(realApp, "CoolApp.exe"), new byte[1024]);
                File.WriteAllBytes(Path.Combine(realApp, "_internal", "core.dll"), new byte[2048]);

                // 3. Strong game marker (UnityPlayer.dll) even inside a dist\ folder must NEVER be treated as disposable
                string unityBuild = Path.Combine(root, "Code", "GameProj", "dist", "MyGame");
                Directory.CreateDirectory(unityBuild);
                File.WriteAllBytes(Path.Combine(unityBuild, "MyGame.exe"), new byte[1024]);
                File.WriteAllBytes(Path.Combine(unityBuild, "UnityPlayer.dll"), new byte[1024]);

                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                var planner = new LocalOperationPlanner(cfg, guard, null);

                // Default (allowBuildOutputs=false): buildOut is blocked with explicit hint & recycle wording
                var pDefault = planner.PlanRecycle(new[] { buildOut });
                Assert.IsFalse(pDefault.CanExecute, "Build output should remain protected by default.");
                Assert.AreEqual(1, pDefault.BlockedCount);
                StringAssert.Contains(pDefault.Items[0].Reason, "allow_build_outputs: true");

                // Opt-in (allowBuildOutputs=true): buildOut IS recyclable (goes to Recycle Bin with real size)
                var pOptIn = planner.PlanRecycle(new[] { buildOut }, allowBuildOutputs: true);
                Assert.IsTrue(pOptIn.CanExecute, string.Join("; ", pOptIn.BlockedReasons.Concat(pOptIn.Items.Select(i => i.Reason))));
                Assert.AreEqual(1, pOptIn.ActionableCount);
                Assert.AreEqual(3072L, pOptIn.TotalBytes);

                // Real portable app stays blocked EVEN with allowBuildOutputs=true
                var pRealApp = planner.PlanRecycle(new[] { realApp }, allowBuildOutputs: true);
                Assert.IsFalse(pRealApp.CanExecute, "Standalone portable app must NEVER be unlocked by allow_build_outputs.");

                // Strong game marker stays blocked EVEN inside Code\...\dist\ with allowBuildOutputs=true
                var pUnity = planner.PlanRecycle(new[] { unityBuild }, allowBuildOutputs: true);
                Assert.IsFalse(pUnity.CanExecute, "Strong game fingerprint (UnityPlayer.dll) must NEVER be unlocked by allow_build_outputs.");
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void LocalPathGuard_OtherUserProfilesAreLevelBProtected()
        {
            var guard = new LocalPathGuard(new LocalMcpConfig());
            string usersDir = Path.GetDirectoryName(guard.UserProfile);
            Assert.IsFalse(string.IsNullOrEmpty(usersDir));

            string otherDownloads = Path.Combine(usersDir, "OtherWindowsAccount_Test", "Downloads", "installer.exe");
            string otherAppData = Path.Combine(usersDir, "OtherWindowsAccount_Test", "AppData", "Roaming", "Autodesk", "a.log");
            string publicDocs = Path.Combine(usersDir, "Public", "Documents", "shared.txt");
            string defaultProfile = Path.Combine(usersDir, "Default", "NTUSER.DAT");
            string myDocsFile = Path.Combine(guard.UserProfile, "Documents", "my_report.pdf");

            Assert.IsTrue(guard.IsLevelBProtected(otherDownloads, out _, blockAncestors: false), "Other user's Downloads must be Level B protected.");
            Assert.IsTrue(guard.IsLevelBProtected(otherAppData, out _, blockAncestors: false), "Other user's AppData must be Level B protected.");
            Assert.IsTrue(guard.IsLevelBProtected(publicDocs, out _, blockAncestors: false), "Public profile must be Level B protected.");
            Assert.IsTrue(guard.IsLevelBProtected(defaultProfile, out _, blockAncestors: false), "Default profile must be Level B protected.");
            Assert.IsFalse(guard.IsLevelBProtected(myDocsFile, out _, blockAncestors: false), "Current user's Documents must remain accessible.");
            Assert.IsFalse(guard.IsLevelBProtected(usersDir, out _, blockAncestors: false), "Walking through C:\\Users to reach current user must be allowed.");
            Assert.IsTrue(guard.IsLevelBProtected(usersDir, out _, blockAncestors: true), "Moving/deleting C:\\Users itself must remain blocked.");
        }

        private static byte[] MakeMinimalPeBytes()
        {
            var pe = new byte[256];
            pe[0] = (byte)'M'; pe[1] = (byte)'Z';
            pe[0x3C] = 0x80; // e_lfanew = 128
            pe[0x80] = (byte)'P'; pe[0x81] = (byte)'E'; pe[0x82] = 0; pe[0x83] = 0;
            return pe;
        }

        [TestMethod]
        public void FindCleanupCandidates_SkipsToolchainBinariesAndInternalArchives()
        {
            string root = NewTempDir();
            try
            {
                // 1. Poppler-style CLI toolchain: *.exe + *.dll with ZoneId=3 propagated from zip extraction
                string popplerBin = Path.Combine(root, "poppler", "Library", "bin");
                Directory.CreateDirectory(popplerBin);
                string pdfInfo = Path.Combine(popplerBin, "pdfinfo.exe");
                File.WriteAllBytes(pdfInfo, MakeMinimalPeBytes());
                Win32SafeOps.WriteZoneIdentifier(pdfInfo, Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n"));
                File.WriteAllBytes(Path.Combine(popplerBin, "poppler.dll"), new byte[128]);

                // 2. App-internal NLTK zip + sibling extracted folder inside _internal\
                string nltkDir = Path.Combine(root, "PipelineApp", "_internal", "nltk_data", "tokenizers");
                Directory.CreateDirectory(Path.Combine(nltkDir, "punkt"));
                string punktZip = Path.Combine(nltkDir, "punkt.zip");
                File.WriteAllBytes(punktZip, new byte[256]);
                File.SetLastWriteTimeUtc(punktZip, DateTime.UtcNow.AddDays(-10));
                File.WriteAllBytes(Path.Combine(root, "PipelineApp", "PipelineApp.exe"), MakeMinimalPeBytes());

                // 3. Build output logs / empty dirs & vendored thirdparty logs must be skipped
                string buildLogDir = Path.Combine(root, "MyProj", "x64", "Debug");
                string buildEmptyDir = Path.Combine(root, "MyProj", "bin", "Release", "publish");
                string thirdPartyDir = Path.Combine(root, "MyProj", "thirdparty", "libjpeg");
                Directory.CreateDirectory(buildLogDir);
                Directory.CreateDirectory(buildEmptyDir);
                Directory.CreateDirectory(thirdPartyDir);
                string buildLog = Path.Combine(buildLogDir, "libmupdf.log");
                string vendorLog = Path.Combine(thirdPartyDir, "change.log");
                File.WriteAllText(buildLog, "build log");
                File.WriteAllText(vendorLog, "vendor changelog");
                File.SetLastWriteTimeUtc(buildLog, DateTime.UtcNow.AddDays(-60));
                File.SetLastWriteTimeUtc(vendorLog, DateTime.UtcNow.AddDays(-60));

                // 4. Legitimate standalone downloaded installer in a normal folder (MUST still be detected)
                string dlDir = Path.Combine(root, "MyDownloads");
                Directory.CreateDirectory(dlDir);
                string realSetup = Path.Combine(dlDir, "RealTool_Setup.exe");
                File.WriteAllBytes(realSetup, MakeMinimalPeBytes());
                Win32SafeOps.WriteZoneIdentifier(realSetup, Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n"));

                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                var analysis = new LocalAnalysisService(cfg, guard, null);

                string json = JsonSerializer.Serialize(analysis.FindCleanupCandidates(new List<string> { root }));
                Assert.IsFalse(json.Contains("pdfinfo.exe"), "Toolchain CLI binary next to DLLs must not be flagged as installer: " + json);
                Assert.IsFalse(json.Contains("punkt.zip"), "Archive inside _internal must not be flagged as cleanup candidate: " + json);
                Assert.IsFalse(json.Contains("libmupdf.log"), "Build log inside x64\\Debug must be skipped: " + json);
                Assert.IsFalse(json.Contains("change.log"), "Vendor file inside thirdparty must be skipped: " + json);
                Assert.IsFalse(json.Contains("publish"), "Empty folder inside bin\\Release must be skipped: " + json);
                StringAssert.Contains(json, "RealTool_Setup.exe", "Legitimate standalone downloaded installer must still be detected.");
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void FindDuplicates_SkipsBuildOutputSubpathsWithoutIndex_AndIncludesWithOptIn()
        {
            string root = NewTempDir();
            try
            {
                string binDebug = Path.Combine(root, "Code", "MyApp", "bin", "Debug");
                string outBuild = Path.Combine(root, "Code", "MyApp", "out", "build");
                Directory.CreateDirectory(binDebug);
                Directory.CreateDirectory(outBuild);
                byte[] dll = Enumerable.Range(0, 4096).Select(i => (byte)((i * 17) % 251)).ToArray();
                File.WriteAllBytes(Path.Combine(binDebug, "OpenXml.dll"), dll);
                File.WriteAllBytes(Path.Combine(outBuild, "OpenXml.dll"), dll);

                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                var analysis = new LocalAnalysisService(cfg, guard, null);

                string defJson = JsonSerializer.Serialize(analysis.FindDuplicates(new List<string> { root }, minSizeBytes: 100));
                using (var doc = JsonDocument.Parse(defJson))
                {
                    Assert.AreEqual(0, doc.RootElement.GetProperty("group_count").GetInt32(), "Build outputs must be skipped by default: " + defJson);
                    Assert.IsTrue(doc.RootElement.GetProperty("skipped_project_or_app").GetInt32() >= 2);
                }

                string optJson = JsonSerializer.Serialize(analysis.FindDuplicates(new List<string> { root }, minSizeBytes: 100, includeProjectsAndApps: true));
                using (var doc = JsonDocument.Parse(optJson))
                {
                    Assert.AreEqual(1, doc.RootElement.GetProperty("group_count").GetInt32(), "Build outputs must be found when opt-in is true: " + optJson);
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void ProjectBuiltInstallerFile_AndSkippedBuildAncestorIndexCheck_WorkTogether()
        {
            string root = NewTempDir();
            string dbDir = NewTempDir();
            try
            {
                string proj = Path.Combine(root, "Code", "SampleApp");
                string outInst = Path.Combine(proj, "out", "installer");
                string srcDir = Path.Combine(proj, "src");
                Directory.CreateDirectory(outInst);
                Directory.CreateDirectory(srcDir);
                File.WriteAllText(Path.Combine(proj, "CMakeLists.txt"), "project(SampleApp)");
                string setupExe = Path.Combine(outInst, "SampleApp_Setup.exe");
                string srcFile = Path.Combine(srcDir, "main.cpp");
                File.WriteAllBytes(setupExe, MakeMinimalPeBytes());
                File.WriteAllText(srcFile, "int main() { return 0; }");

                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var idx = new LocalIndexService(Path.Combine(dbDir, "index.db"), cfg, guard))
                {
                    idx.ScanRootsAsync(new[] { root }, System.Threading.CancellationToken.None).GetAwaiter().GetResult();

                    // Even though ShouldSkipDirectory skipped out\, ancestor lookup recognizes setupExe is inside project!
                    Assert.IsTrue(idx.IsPathInsideProjectOrApp(setupExe), "File inside skipped out\\ build dir must still be recognized as inside project.");
                    Assert.IsFalse(idx.IsPathInsideProjectOrApp(proj), "Project root itself must remain movable/recyclable as a unit.");

                    // Disposable build output check allows setupExe with opt-in, NEVER src\main.cpp!
                    Assert.IsTrue(guard.IsDisposableBuildOutput(setupExe, out _));
                    Assert.IsFalse(guard.IsDisposableBuildOutput(srcFile, out _));

                    var planner = new LocalOperationPlanner(cfg, guard, idx);
                    var pDefault = planner.PlanRecycle(new[] { setupExe });
                    Assert.IsFalse(pDefault.CanExecute);
                    StringAssert.Contains(pDefault.Items[0].Reason, "allow_build_outputs: true");

                    var pAllowed = planner.PlanRecycle(new[] { setupExe }, allowBuildOutputs: true);
                    Assert.IsTrue(pAllowed.CanExecute, string.Join("; ", pAllowed.BlockedReasons.Concat(pAllowed.Items.Select(i => i.Reason))));

                    var pSrc = planner.PlanRecycle(new[] { srcFile }, allowBuildOutputs: true);
                    Assert.IsFalse(pSrc.CanExecute, "Source file inside project must NEVER be recyclable even with allow_build_outputs.");
                }
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
                try { Directory.Delete(dbDir, true); } catch { }
            }
        }

        [TestMethod]
        public void AddMoveImpact_EnglishModeUsesEnglishWarnings()
        {
            string root = NewTempDir();
            bool prevEn = L.English;
            try
            {
                L.English = true;
                string target = Path.Combine(root, "RefTarget");
                string dst = Path.Combine(root, "Moved");
                Directory.CreateDirectory(target);
                Directory.CreateDirectory(dst);
                File.WriteAllText(Path.Combine(target, "data.csv"), "a,b\n1,2\n");
                string pyRef = Path.Combine(root, "build_reference_db.py");
                File.WriteAllText(pyRef, $"PATH = r\"{target}\"\n");

                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                var planner = new LocalOperationPlanner(cfg, guard, null);
                var analysis = new LocalAnalysisService(cfg, guard, null);

                var plan = planner.PlanMoveOrCopy("move", new[] { target }, dst);
                analysis.AddMoveImpact(plan);

                Assert.IsTrue(plan.Impact.Count >= 1, "Reference in build_reference_db.py should be detected.");
                Assert.IsTrue(plan.Warnings.Count >= 1);
                string w = plan.Warnings[0];
                StringAssert.Contains(w, "reference(s) may break", "English warning expected: " + w);
                Assert.IsFalse(w.Contains("移動すると壊れる"), "Japanese warning must not leak in English mode: " + w);
            }
            finally
            {
                L.English = prevEn;
                try { Directory.Delete(root, true); } catch { }
            }
        }

        [TestMethod]
        public void SearchLocal_IncludeProjectFilesFlag_ExposesProjectInstallers()
        {
            using (var d1 = JsonDocument.Parse("{\"include_project_files\": true}"))
                Assert.AreEqual(false, LocalMcpServer.ResolveExcludeProjectFiles(d1.RootElement));
            using (var d2 = JsonDocument.Parse("{\"include_project_files\": false}"))
                Assert.AreEqual(true, LocalMcpServer.ResolveExcludeProjectFiles(d2.RootElement));
            using (var d3 = JsonDocument.Parse("{}"))
                Assert.IsNull(LocalMcpServer.ResolveExcludeProjectFiles(d3.RootElement));

            string root = NewTempDir();
            string dbDir = NewTempDir();
            try
            {
                string proj = Path.Combine(root, "Code", "ToolProj");
                string distDir = Path.Combine(proj, "Output");
                Directory.CreateDirectory(distDir);
                File.WriteAllText(Path.Combine(proj, "pyproject.toml"), "[project]\nname='tool'\n");
                string setup = Path.Combine(distDir, "ToolProj_Setup.exe");
                File.WriteAllBytes(setup, MakeMinimalPeBytes());

                var cfg = new LocalMcpConfig();
                var guard = new LocalPathGuard(cfg);
                using (var idx = new LocalIndexService(Path.Combine(dbDir, "index.db"), cfg, guard))
                {
                    idx.ScanRootsAsync(new[] { root }, System.Threading.CancellationToken.None).GetAwaiter().GetResult();

                    // Default excludes project interior files
                    var resDefault = idx.SearchLocal(new LocalSearchQuery
                    {
                        Roots = new List<string> { root },
                        Kind = "files",
                        Types = new List<string> { "EXE" },
                        NameContains = "setup",
                    });
                    Assert.IsTrue(resDefault.ProjectFilesExcluded);
                    Assert.AreEqual(0, resDefault.TotalCount, "Project installer should be hidden by default.");

                    // include_project_files: true (ExcludeProjectFiles = false) finds it!
                    var resIncl = idx.SearchLocal(new LocalSearchQuery
                    {
                        Roots = new List<string> { root },
                        Kind = "files",
                        Types = new List<string> { "EXE" },
                        NameContains = "setup",
                        ExcludeProjectFiles = false,
                    });
                    Assert.IsFalse(resIncl.ProjectFilesExcluded);
                    Assert.AreEqual(1, resIncl.TotalCount, "Project installer must appear when include_project_files is true.");
                    Assert.AreEqual("ToolProj_Setup.exe", resIncl.Items[0].Name);
                }
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
                try { Directory.Delete(dbDir, true); } catch { }
            }
        }
    }
}
