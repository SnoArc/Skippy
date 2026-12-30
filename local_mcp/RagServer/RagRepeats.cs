using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using HtmlAgilityPack;

namespace RagServer
{
    /// <summary>
    /// Menus, help texts and other blocks that are the same on every page of a site. A few pages of the same web folder are
    /// compared; what all of them have in common is left out of the import. Works on whole blocks of the page, never on single
    /// lines: a short label such as "Strokes:" is on every page too, but belongs to the value next to it.
    /// </summary>
    internal static class RagRepeats
    {
        private const int Samples = 5, MinSamples = 3;
        private const int MinChars = 40;              // a shorter block is a label, not a menu
        private const int MinRun = 5, MinRunChars = 60;   // or many small equal blocks in a row
        private const int MinLeft = 50;               // a page that is nearly empty afterwards is kept as it was

        private static readonly HashSet<string> Blocks = new HashSet<string>
        {
            "div", "section", "article", "main", "ul", "ol", "dl", "p", "li", "table", "blockquote", "center", "details", "fieldset", "figure",
        };

        // Not looked into: a piece of a sentence, a table or a program is never cut out.
        private static readonly HashSet<string> Whole = new HashSet<string> { "p", "li", "table", "pre", "blockquote", "dl" };

        private static string Text(HtmlNode n) => Regex.Replace(HtmlEntity.DeEntitize(n.InnerText), @"\s+", " ").Trim();

        /// <summary>Fingerprints of the blocks that all pages have. Empty when there are fewer than three different pages.</summary>
        public static HashSet<string> Common(IEnumerable<string> pages)
        {
            HashSet<string> common = null;
            var bodies = new HashSet<string>();
            foreach (string html in pages)
            {
                var body = RagExtract.PageBody(html, out _);
                if (!bodies.Add(RagStore.Sha256Utf8(Text(body)))) continue;   // the same page under two addresses says nothing
                var here = new HashSet<string>(body.Descendants().Where(n => Blocks.Contains(n.Name)).Select(Text).Where(t => t.Length > 0).Select(RagStore.Sha256Utf8));
                if (common == null) common = here; else common.IntersectWith(here);
            }
            return bodies.Count >= MinSamples ? common : new HashSet<string>();
        }

        /// <summary>Takes the common blocks out of a page. Headings stay unless they are inside such a block.</summary>
        public static void Remove(HtmlNode parent, HashSet<string> common)
        {
            var run = new List<HtmlNode>();
            int runChars = 0;
            void EndRun()
            {
                if (run.Count >= MinRun && runChars >= MinRunChars) foreach (var n in run) n.Remove();
                run.Clear();
                runChars = 0;
            }
            foreach (var c in parent.ChildNodes.ToList())
            {
                if (c.NodeType == HtmlNodeType.Comment) continue;
                string text = Text(c);
                if (text.Length == 0) continue;
                if (c.NodeType == HtmlNodeType.Element && Blocks.Contains(c.Name) && common.Contains(RagStore.Sha256Utf8(text)))
                {
                    if (text.Length >= MinChars) c.Remove();
                    else { run.Add(c); runChars += text.Length; }
                    continue;
                }
                EndRun();
                if (c.NodeType == HtmlNodeType.Element && !Whole.Contains(c.Name)) Remove(c, common);
            }
            EndRun();
        }

        /// <summary>The page without the common blocks, or null when hardly anything would be left.</summary>
        public static string Markdown(string html, HashSet<string> common)
        {
            string md = RagExtract.HtmlToMarkdown(html, common).Markdown;
            return md.Length >= MinLeft ? md : null;
        }

        /// <summary>Pages to compare with: from the same web folder, else from the same site, spread over the whole list.</summary>
        public static List<string> PickSamples(string url, IEnumerable<string> known)
        {
            var me = new Uri(url);
            string Folder(Uri u) => u.AbsolutePath.Substring(0, u.AbsolutePath.LastIndexOf('/') + 1);
            var site = known.Concat(new[] { url })
                .Select(k => Uri.TryCreate(k, UriKind.Absolute, out var u) ? u : null)
                .Where(u => u != null && (u.Scheme == "http" || u.Scheme == "https")
                    && string.Equals(u.Authority, me.Authority, StringComparison.OrdinalIgnoreCase)
                    && !u.AbsolutePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                .GroupBy(u => u.GetLeftPart(UriPartial.Query)).Select(g => g.First()).ToList();
            var near = site.Where(u => Folder(u) == Folder(me)).ToList();
            var from = near.Count >= MinSamples ? near : site;
            if (from.Count < MinSamples) return new List<string>();
            int n = Math.Min(Samples, from.Count);
            return Enumerable.Range(0, n).Select(i => from[(int)((long)i * (from.Count - 1) / (n - 1))].AbsoluteUri).ToList();
        }

        /// <summary>Where the documents of a section came from. A section that cannot be read only means fewer pages to compare.</summary>
        public static List<string> Sources(RagStore store, string sectionId)
        {
            if (string.IsNullOrEmpty(sectionId)) return new List<string>();
            try { return store.LoadDocs(store.SectionDir(sectionId)).Select(x => x.Source ?? "").ToList(); }
            catch (Exception ex) { Console.Error.WriteLine("[repeats] " + ex.Message); return new List<string>(); }
        }

        /// <summary>Command "repeats": reads the sample pages and writes the fingerprints to a file for "extract --repeats".</summary>
        public static object Learn(string url, IEnumerable<string> known, string outPath)
        {
            var samples = PickSamples(url, known);
            var pages = new List<string>();
            if (samples.Count > 0)
                using (var http = RagExtract.CreateHttpClient())
                    foreach (string s in samples)
                    {
                        if (pages.Count > 0) Thread.Sleep(500);
                        try { if (RagExtract.ReadHtml(http, s) is string html) pages.Add(html); }
                        catch { }   // one page less to compare with
                    }
            var common = Common(pages);
            File.WriteAllText(outPath, JsonSerializer.Serialize(common));
            return new { ok = true, samples = pages.Count, blocks = common.Count };
        }

        public static HashSet<string> Load(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            try { return JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(path)); }
            catch (JsonException) { return null; }
        }
    }
}
