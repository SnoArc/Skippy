using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Outline;
using UglyToad.PdfPig.Outline.Destinations;
using UglyToad.PdfPig.Writer;

namespace LocalFiles.Mcp.Tests
{
    // Pipeline guide v3 Phase 1 spike: PdfPig on real drawing PDFs (page size, 伏図 text, vector count, images, speed)
    // and lossless page assembly with bookmarks. Runs only when PIPELINE_SPIKE_LIST points to "path<TAB>pages" lines;
    // writes PIPELINE_SPIKE_OUT (JSON) and an assembled PDF next to it. Compared with the same measurements in PyMuPDF.
    [TestClass]
    public class PipelineSpikeTests
    {
        [TestMethod, TestCategory("Spike")]
        public void Spike_PdfPig_InspectAndAssemble()
        {
            string list = Environment.GetEnvironmentVariable("PIPELINE_SPIKE_LIST");
            string outJson = Environment.GetEnvironmentVariable("PIPELINE_SPIKE_OUT");
            if (string.IsNullOrEmpty(list) || !File.Exists(list) || string.IsNullOrEmpty(outJson)) Assert.Inconclusive("spike input not set");

            var entries = File.ReadAllLines(list, Encoding.UTF8).Where(l => l.Contains('\t'))
                .Select(l => (Path: l.Split('\t')[0], Pages: l.Split('\t')[1].Split(',').Select(int.Parse).ToList())).ToList();
            var pagesOut = new List<object>();
            var files = new List<object>();
            var total = Stopwatch.StartNew();
            foreach (var e in entries)
            {
                var sw = Stopwatch.StartNew();
                string error = null;
                int pageCount = 0;
                try
                {
                    using (var doc = PdfDocument.Open(e.Path))
                    {
                        pageCount = doc.NumberOfPages;
                        for (int p = 1; p <= pageCount; p++)
                        {
                            var page = doc.GetPage(p);
                            string text = (page.Text ?? "").Normalize(NormalizationForm.FormKC);
                            string compact = new string(text.Where(c => !char.IsWhiteSpace(c)).ToArray());
                            int vectors = 0;
                            foreach (var path in page.Paths)
                                foreach (var sub in path)
                                    vectors += sub.Commands.Count(c => !(c is PdfSubpath.Move));
                            pagesOut.Add(new
                            {
                                file = Path.GetFileName(e.Path),
                                page = p,
                                width = Math.Round(page.Width, 1),
                                height = Math.Round(page.Height, 1),
                                rotation = page.Rotation.Value,
                                has_text = compact.Length > 0,
                                found = compact.Contains("伏図"),
                                vectors,
                                images = page.NumberOfImages,
                            });
                        }
                    }
                }
                catch (Exception ex) { error = ex.GetType().Name + ": " + ex.Message; }
                files.Add(new { file = Path.GetFileName(e.Path), pages = pageCount, ms = sw.ElapsedMilliseconds, error });
            }
            long inspectMs = total.ElapsedMilliseconds;

            // Assembly: the baseline pages of these files into one PDF, one bookmark per source file.
            string outPdf = Path.ChangeExtension(outJson, ".pdfpig_assembled.pdf");
            var asw = Stopwatch.StartNew();
            string assembleError = null;
            int assembled = 0;
            try
            {
                var builder = new PdfDocumentBuilder();
                var nodes = new List<BookmarkNode>();
                var open = new List<PdfDocument>();
                try
                {
                    foreach (var e in entries)
                    {
                        PdfDocument doc;
                        try { doc = PdfDocument.Open(e.Path); } catch { continue; }
                        open.Add(doc);
                        int first = assembled + 1;
                        foreach (int p in e.Pages.Where(p => p >= 1 && p <= doc.NumberOfPages)) { builder.AddPage(doc, p); assembled++; }
                        nodes.Add(new DocumentBookmarkNode(Path.GetFileName(e.Path), 0,
                            new ExplicitDestination(first, ExplicitDestinationType.FitPage, ExplicitDestinationCoordinates.Empty), new List<BookmarkNode>()));
                    }
                    builder.Bookmarks = new Bookmarks(nodes);
                    File.WriteAllBytes(outPdf, builder.Build());
                }
                finally { foreach (var d in open) d.Dispose(); }
            }
            catch (Exception ex) { assembleError = ex.GetType().Name + ": " + ex.Message; }
            long assembleMs = asw.ElapsedMilliseconds;

            // Check the assembled file: page count, page sizes and text survive.
            int checkPages = 0, checkText = 0;
            bool hasBookmarks = false;
            if (assembleError == null)
                using (var doc = PdfDocument.Open(outPdf))
                {
                    checkPages = doc.NumberOfPages;
                    for (int p = 1; p <= checkPages; p++) if (!string.IsNullOrWhiteSpace(doc.GetPage(p).Text)) checkText++;
                    hasBookmarks = doc.TryGetBookmarks(out var bm) && bm.GetNodes().Any();
                }

            File.WriteAllText(outJson, JsonSerializer.Serialize(new
            {
                inspect_ms = inspectMs,
                files,
                pages = pagesOut,
                assemble = new { pages_requested = entries.Sum(x => x.Pages.Count), pages_written = assembled, ms = assembleMs, bytes = assembleError == null ? new FileInfo(outPdf).Length : 0, error = assembleError, check_pages = checkPages, check_pages_with_text = checkText, bookmarks = hasBookmarks },
            }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }
    }
}
