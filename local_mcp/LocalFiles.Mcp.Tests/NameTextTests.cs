using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using LocalFiles.Mcp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LocalFiles.Mcp.Tests
{
    /// <summary>The text Skippy reads to suggest a better name.</summary>
    [TestClass]
    public class NameTextTests
    {
        private string _root;
        private LocalAnalysisService _analysis;

        [TestInitialize]
        public void Start()
        {
            _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "_lfm_names_" + Guid.NewGuid().ToString("N").Substring(0, 10));
            Directory.CreateDirectory(_root);
            var cfg = new LocalMcpConfig();
            _analysis = new LocalAnalysisService(cfg, new LocalPathGuard(cfg), null);
        }

        [TestCleanup]
        public void End() { try { Directory.Delete(_root, true); } catch { } }

        private static JsonElement Json(object o) => JsonDocument.Parse(JsonSerializer.Serialize(o)).RootElement;

        [TestMethod]
        public void ReadForNames_GivesTheStart_OrTheReason()
        {
            string bill = Path.Combine(_root, "scan_1.txt"), key = Path.Combine(_root, "x.txt"), exe = Path.Combine(_root, "a.exe"), empty = Path.Combine(_root, "e.txt");
            File.WriteAllText(bill, "Electricity bill\r\n\r\n   March 2026 " + new string('z', 5000));
            File.WriteAllText(key, "-----BEGIN RSA PRIVATE KEY-----\nMIIEpAIBAAKCAQEA\n-----END RSA PRIVATE KEY-----");
            File.WriteAllText(exe, "MZ");
            File.WriteAllText(empty, "");
            string photo = Path.Combine(_root, "p.jpg");
            File.WriteAllText(photo, "not looked at here");
            var items = Json(_analysis.ReadForNames(new List<string> { bill, key, exe, empty, photo, Path.Combine(_root, "gone.txt") }, 300, inProcess: true)).GetProperty("items").EnumerateArray().ToList();
            string text = items[0].GetProperty("text").GetString();
            StringAssert.StartsWith(text, "Electricity bill March 2026 zzz");
            Assert.AreEqual(300, text.Length);
            Assert.AreEqual("secret,unsupported,empty,picture,missing", string.Join(",", items.Skip(1).Select(i => i.GetProperty("reason").GetString())));
            Assert.IsTrue(items.Skip(1).All(i => i.GetProperty("text").ValueKind == JsonValueKind.Null));

            var cfg = new LocalMcpConfig { PrivatePaths = new List<string> { _root } };
            var closed = new LocalAnalysisService(cfg, new LocalPathGuard(cfg), null);
            Assert.AreEqual("private", Json(closed.ReadForNames(new List<string> { bill }, 300, inProcess: true)).GetProperty("items")[0].GetProperty("reason").GetString());
            Assert.AreEqual("private", Json(closed.ReadForNames(new List<string> { Path.Combine(_root, "gone.txt") }, 300, inProcess: true)).GetProperty("items")[0].GetProperty("reason").GetString(), "not told whether it exists");
        }

        [TestMethod]
        public void ReadForNames_ChecksShortTexts_LockedFiles_AndRecognizedPictures()
        {
            string shortKey = Path.Combine(_root, "k.txt"), locked = Path.Combine(_root, "l.txt"), after = Path.Combine(_root, "n.txt"), photo = Path.Combine(_root, "p.jpg");
            File.WriteAllText(shortKey, "pwd=Ab12cd");
            File.WriteAllText(locked, "locked by another program");
            File.WriteAllText(after, "read all the same: this one");
            File.WriteAllText(photo, "x");
            string hidden = Path.Combine(_root, "Hidden");
            var cfg = new LocalMcpConfig { PrivatePaths = new List<string> { hidden } };
            var analysis = new LocalAnalysisService(cfg, new LocalPathGuard(cfg), null);
            var recognized = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>(photo, "Router\r\npassword: hunter22"),
                new KeyValuePair<string, string>(photo, "Water   invoice, saved in " + hidden + "\\a.pdf"),
                new KeyValuePair<string, string>(Path.Combine(hidden, "q.jpg"), "Water invoice"),
            };
            using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var items = Json(analysis.ReadForNames(new List<string> { shortKey, locked, after }, 300, true, default, recognized)).GetProperty("items").EnumerateArray().ToList();
                Assert.AreEqual("secret,unreadable,,secret,,private", string.Join(",", items.Select(i => i.GetProperty("reason").GetString())));
                StringAssert.StartsWith(items[4].GetProperty("text").GetString(), "Water invoice, saved in ");
                Assert.IsFalse(items[4].GetProperty("text").GetString().Contains("Hidden"), items[4].GetProperty("text").GetString());
            }
        }
    }
}
