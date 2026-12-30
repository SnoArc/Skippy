using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RagServer;

namespace LocalFiles.Mcp.Tests
{
    [TestClass]
    public class RagServerTests
    {
        private static string FindRepoModelsDir()
        {
            string cur = AppDomain.CurrentDomain.BaseDirectory;
            for (int i = 0; i < 8 && !string.IsNullOrEmpty(cur); i++)
            {
                string cand = Path.Combine(cur, "backend", "models");
                if (File.Exists(Path.Combine(cand, "multilingual-e5-small", "model.onnx"))
                    && File.Exists(Path.Combine(cand, "japanese-reranker-xsmall-v2", "model.onnx")))
                    return cand;
                cur = Path.GetDirectoryName(cur);
            }
            return null;
        }

        private static JsonElement ToJson(object obj) =>
            JsonDocument.Parse(JsonSerializer.Serialize(obj, RagStore.CompactJson)).RootElement;

        [TestMethod]
        public void RagServer_FullCrudSearchTypoRedactionAndAutoMigration()
        {
            string modelsDir = FindRepoModelsDir();
            if (modelsDir == null)
                Assert.Inconclusive("ONNX models not present under backend/models; skipping ONNX integration test.");

            string root = Path.Combine(Path.GetTempPath(), "rag_test_" + Guid.NewGuid().ToString("N"));
            string shared = Path.Combine(root, "shared");
            string personal = Path.Combine(root, "personal");
            Directory.CreateDirectory(shared);
            Directory.CreateDirectory(personal);

            try
            {
                var store = new RagStore(shared, personal);
                using (var models = new OnnxRagModels(modelsDir))
                {
                    // 1. Create shared + personal sections
                    var addSec1 = ToJson(store.RunOp(ToJson(new { op = "add_section", title = "建築法規", scope = "shared" }), models));
                    Assert.IsTrue(addSec1.GetProperty("ok").GetBoolean());
                    string sidShared = addSec1.GetProperty("section").GetString();

                    var addSec2 = ToJson(store.RunOp(ToJson(new { op = "add_section", title = "C++ Notes", scope = "personal" }), models));
                    Assert.IsTrue(addSec2.GetProperty("ok").GetBoolean());
                    string sidPersonal = addSec2.GetProperty("section").GetString();
                    Assert.IsTrue(sidPersonal.StartsWith("p", StringComparison.Ordinal));

                    // 2. Add Japanese legal doc + English C++ doc + unrelated curry recipe
                    string md1 = Path.Combine(root, "law.md");
                    File.WriteAllText(md1,
                        "<!-- p.1 -->\n# 延焼のおそれのある部分\n隣地境界線、道路中心線又は同一敷地内の二以上の建築物相互の外壁間の中心線から、一階にあっては3m以下、二階以上にあっては5m以下の距離にある建築物の部分をいう。機密コードXYZ999。\n\n"
                        + "<!-- p.2 -->\n# カレーの作り方\n玉ねぎとにんじんを切って20分煮込み、カレールウを溶かします。\n",
                        Encoding.UTF8);
                    var rDoc1 = ToJson(store.RunOp(ToJson(new
                    {
                        op = "add_doc",
                        section = sidShared,
                        title = "建築基準法 第2条",
                        source_type = "pdf",
                        source = md1,
                        md_path = md1,
                    }), models));
                    Assert.IsTrue(rDoc1.GetProperty("ok").GetBoolean());
                    string docId1 = rDoc1.GetProperty("doc").GetString();
                    Assert.IsTrue(rDoc1.GetProperty("chunks").GetInt32() >= 2);

                    string md2 = Path.Combine(root, "cpp.md");
                    File.WriteAllText(md2,
                        "# constexpr in C++20\nIn C++20, constexpr functions can perform dynamic memory allocation with std::vector and std::string at compile time.\n",
                        Encoding.UTF8);
                    var rDoc2 = ToJson(store.RunOp(ToJson(new
                    {
                        op = "add_doc",
                        section = sidPersonal,
                        title = "C++20 Guide",
                        source_type = "md",
                        source = md2,
                        md_path = md2,
                    }), models));
                    Assert.IsTrue(rDoc2.GetProperty("ok").GetBoolean());
                    string docId2 = rDoc2.GetProperty("doc").GetString();

                    // 3. Hybrid Japanese search — relevant chunk ranked #1 with high calibrated score, curry filtered out
                    var selBoth = ToJson(new object[]
                    {
                        new { corpus = sidShared, all = true },
                        new { corpus = sidPersonal, all = true },
                    });
                    var resJp = ToJson(RagSearch.RagContext(store, models, new[] { "延焼のおそれのある部分の距離は？" }, selBoth, k: 4));
                    Assert.IsTrue(resJp.GetProperty("relevant").GetBoolean());
                    var jpChunks = resJp.GetProperty("parts")[0].GetProperty("chunks");
                    Assert.IsTrue(jpChunks.GetArrayLength() >= 1);
                    StringAssert.Contains(jpChunks[0].GetProperty("text").GetString(), "3m以下");
                    Assert.IsTrue(jpChunks[0].GetProperty("score").GetDouble() > 0.5, "Top Japanese hit should score high");

                    // 4. Typo/prefix resolution ("constexp" -> "constexpr") on personal C++ section
                    var resCpp = ToJson(RagSearch.RagContext(store, models, new[] { "How does constexp work in C++20?" }, selBoth, k: 4));
                    Assert.IsTrue(resCpp.GetProperty("relevant").GetBoolean());
                    var cppText = resCpp.GetProperty("parts").EnumerateArray()
                        .SelectMany(p => p.GetProperty("chunks").EnumerateArray())
                        .First().GetProperty("text").GetString();
                    StringAssert.Contains(cppText, "constexpr");

                    // 5. Off-topic query rejected cleanly below RAG_MIN_SCORE (0.10)
                    var resOff = ToJson(RagSearch.RagContext(store, models, new[] { "quantum entanglement black hole entropy" }, selBoth, k: 4));
                    Assert.IsFalse(resOff.GetProperty("relevant").GetBoolean(), "Off-topic query must not pass RAG_MIN_SCORE");

                    // 5b. Broad overview queries return representative chunks across ticked docs; topic-specific off-topic summary stays rejected
                    Assert.IsTrue(RagSearch.IsBroadOverviewQuery("Summarize the key points from the selected knowledge base documents"));
                    Assert.IsTrue(RagSearch.IsBroadOverviewQuery("選択した資料の要点をまとめてください"));
                    Assert.IsTrue(RagSearch.IsBroadOverviewQuery("What does this document cover?"));
                    Assert.IsFalse(RagSearch.IsBroadOverviewQuery("Summarize quantum entanglement"));
                    Assert.IsFalse(RagSearch.IsBroadOverviewQuery("カレーの作り方を要約して"));
                    Assert.IsFalse(RagSearch.IsBroadOverviewQuery("Tell me more about input and output in C++"));

                    var resOverview = ToJson(RagSearch.RagContext(store, models,
                        new[] { "Summarize the key points from the selected knowledge base documents" }, selBoth, k: 4));
                    Assert.IsTrue(resOverview.GetProperty("relevant").GetBoolean(), "Broad summary query must return representative chunks");
                    Assert.IsTrue(resOverview.GetProperty("parts").GetArrayLength() == 2);
                    Assert.IsTrue(resOverview.GetProperty("parts")[0].GetProperty("overview").GetBoolean());

                    var resOffSummary = ToJson(RagSearch.RagContext(store, models,
                        new[] { "Summarize quantum entanglement black hole entropy" }, selBoth, k: 4));
                    Assert.IsFalse(resOffSummary.GetProperty("relevant").GetBoolean(), "Topic-specific off-topic summary must still be rejected");

                    // 6. Redaction masking & unredaction
                    store.RunOp(ToJson(new { op = "redact", section = sidShared, text = "機密コードXYZ999" }), models);
                    var resMasked = ToJson(RagSearch.RagContext(store, models, new[] { "延焼のおそれのある部分" }, selBoth, k: 4));
                    string maskedText = resMasked.GetProperty("parts")[0].GetProperty("chunks")[0].GetProperty("text").GetString();
                    Assert.IsFalse(maskedText.Contains("XYZ999"), "Redacted text must be masked");
                    StringAssert.Contains(maskedText, "■■■■■■■■■■■");

                    store.RunOp(ToJson(new { op = "unredact", section = sidShared, texts = new[] { "機密コードXYZ999" } }), models);
                    var resUnmasked = ToJson(RagSearch.RagContext(store, models, new[] { "延焼のおそれのある部分" }, selBoth, k: 4));
                    StringAssert.Contains(resUnmasked.GetProperty("parts")[0].GetProperty("chunks")[0].GetProperty("text").GetString(), "機密コードXYZ999");

                    // 7. Auto-migration: delete vectors.bin (simulating legacy Chroma section) -> next search rebuilds vectors.bin automatically!
                    string vecFile = Path.Combine(store.SectionDir(sidShared), "vectors.bin");
                    Assert.IsTrue(File.Exists(vecFile));
                    File.Delete(vecFile);
                    var freshStore = new RagStore(shared, personal);
                    var resMigrated = ToJson(RagSearch.RagContext(freshStore, models, new[] { "延焼のおそれのある部分" }, selBoth, k: 4));
                    Assert.IsTrue(resMigrated.GetProperty("relevant").GetBoolean());
                    Assert.IsTrue(File.Exists(vecFile), "Missing vectors.bin must be auto-rebuilt on first search");

                    // 8. Check updates (same -> edit -> changed -> delete -> missing)
                    var chk1 = ToJson(RagExtract.CheckUpdates(store, sidShared, docId1));
                    Assert.AreEqual("same", chk1.GetProperty("docs")[0].GetProperty("status").GetString());
                    File.AppendAllText(md1, "\n追記あり\n", Encoding.UTF8);
                    var chk2 = ToJson(RagExtract.CheckUpdates(store, sidShared, docId1));
                    Assert.AreEqual("changed", chk2.GetProperty("docs")[0].GetProperty("status").GetString());
                    File.Delete(md1);
                    var chk3 = ToJson(RagExtract.CheckUpdates(store, sidShared, docId1));
                    Assert.AreEqual("missing", chk3.GetProperty("docs")[0].GetProperty("status").GetString());

                    // 9. Rename + delete doc + delete section
                    store.RunOp(ToJson(new { op = "rename_doc", section = sidPersonal, doc = docId2, title = "Modern C++20" }), models);
                    Assert.AreEqual("Modern C++20", store.LoadDocs(store.SectionDir(sidPersonal))[0].Title);
                    store.RunOp(ToJson(new { op = "delete_doc", section = sidPersonal, doc = docId2 }), models);
                    Assert.AreEqual(0, store.LoadDocs(store.SectionDir(sidPersonal)).Count);
                    var delSec = ToJson(store.RunOp(ToJson(new { op = "delete_section", section = sidPersonal }), models));
                    Assert.IsTrue(delSec.GetProperty("ok").GetBoolean());
                    Assert.IsTrue(delSec.GetProperty("removed").GetBoolean(), "Without ChromaDB locks, section folder deletes cleanly immediately");
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [TestMethod]
        public void RagExtract_HtmlJsonTextAndBrokenLayerDetection()
        {
            string root = Path.Combine(Path.GetTempPath(), "rag_ext_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                // HTML -> Markdown (strips nav/script, keeps code lang, tables, headings)
                string htmlPath = Path.Combine(root, "page.html");
                File.WriteAllText(htmlPath,
                    "<html><head><title>Guide | Docs</title></head><body>"
                    + "<nav>Skip Menu</nav><main><h1>Install</h1><p>Use <code>cmake</code>.</p>"
                    + "<pre class=\"language-c++\">int main() { return 0; }</pre>"
                    + "<table><tr><th>Key</th><th>Val</th></tr><tr><td>A</td><td>1</td></tr></table>"
                    + "</main></body></html>", Encoding.UTF8);
                var htmlRes = RagExtract.ExtractFile(htmlPath);
                string htmlMd = htmlRes["markdown"] as string;
                Assert.IsFalse(htmlMd.Contains("Skip Menu"));
                StringAssert.Contains(htmlMd, "# Install");
                StringAssert.Contains(htmlMd, "`cmake`");
                StringAssert.Contains(htmlMd, "```cpp");
                StringAssert.Contains(htmlMd, "| Key | Val |");

                // JSON -> Markdown table
                string jsonPath = Path.Combine(root, "items.json");
                File.WriteAllText(jsonPath, "[{\"name\":\"Beam\",\"size\":100},{\"name\":\"Column\",\"size\":200}]", Encoding.UTF8);
                var jsonRes = RagExtract.ExtractFile(jsonPath);
                StringAssert.Contains(jsonRes["markdown"] as string, "| name | size |");

                // Broken text layer heuristic
                Assert.IsFalse(RagExtract.BrokenTextLayer("通常の日本語の文章です。建築基準法第2条。", pages: 1));
                Assert.IsTrue(RagExtract.BrokenTextLayer(string.Concat(Enumerable.Repeat("m e m o o y e t t\n", 20)), pages: 2));
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }
    }
}
