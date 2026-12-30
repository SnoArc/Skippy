using System;
using System.IO;
using LocalFiles.Mcp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LocalFiles.Mcp.Tests
{
    [TestClass]
    public class FixesGuardTests
    {
        [TestMethod]
        public void Config_InvalidJson_FailsClosed()
        {
            string f = Path.Combine(Path.GetTempPath(), "lf_cfg_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                File.WriteAllText(f, "{ \"privatePaths\": [ \"C:\\\\x\" ");   // truncated JSON
                var cfg = LocalMcpConfig.Load(f);
                Assert.IsFalse(cfg.IsValid);
                Assert.IsNotNull(cfg.LoadError);
            }
            finally { File.Delete(f); }
        }

        [TestMethod]
        public void Config_SingleBackslashPaths_AreRepairedNotMangled()
        {
            string f = Path.Combine(Path.GetTempPath(), "lf_cfg_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                File.WriteAllText(f, "{ \"privatePaths\": [ \"C:\\Users\\new\\temp\" ] }");
                var cfg = LocalMcpConfig.Load(f);
                Assert.IsTrue(cfg.IsValid, cfg.LoadError);
                Assert.IsTrue(cfg.WasRepaired);
                Assert.AreEqual(@"C:\Users\new\temp", cfg.PrivatePaths[0]);
            }
            finally { File.Delete(f); }
        }

        [TestMethod]
        public void Config_MissingFile_IsValidDefaults()
        {
            var cfg = LocalMcpConfig.Load(Path.Combine(Path.GetTempPath(), "does_not_exist_" + Guid.NewGuid().ToString("N") + ".json"));
            Assert.IsTrue(cfg.IsValid);
        }

        [TestMethod]
        public void DottedEraShorthand_RejectsRevisionNumbers()
        {
            Assert.IsTrue(TextFolding.IsDottedEraTokenDateLike("8", "04"));
            Assert.IsTrue(TextFolding.IsDottedEraTokenDateLike("08", "10"));
            Assert.IsFalse(TextFolding.IsDottedEraTokenDateLike("2", "10"), "R2.10 is a drawing revision");
            Assert.IsFalse(TextFolding.IsDottedEraTokenDateLike("8", "4"));
        }

        [TestMethod]
        public void GoModuleCache_IsLevelBProtected_WhileGoSrcIsNot()
        {
            var guard = new LocalPathGuard(new LocalMcpConfig());
            if (string.IsNullOrEmpty(guard.UserProfile)) return;

            string modFile = Path.Combine(guard.UserProfile, "go", "pkg", "mod", "cache", "goid@v0.0.0");
            Assert.IsTrue(guard.IsLevelBProtected(modFile, out _, blockAncestors: false),
                "Go module cache under %USERPROFILE%\\go\\pkg must be Level B protected");

            string srcFile = Path.Combine(guard.UserProfile, "go", "src", "myapp", "main.go");
            Assert.IsFalse(guard.IsLevelBProtected(srcFile, out _, blockAncestors: false),
                "User Go source under %USERPROFILE%\\go\\src must remain accessible");
        }
    }
}
