using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace LocalFiles.Mcp
{
    /// <summary>The start of a file's text, for a better name. Read-only.</summary>
    public sealed partial class LocalAnalysisService
    {
        private static readonly HashSet<string> PictureExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".heic", ".heif", ".webp", ".gif", ".bmp", ".tif", ".tiff", ".dng", ".cr2", ".cr3", ".nef", ".arw", ".raf", ".orf", ".rw2",
        };

        private static readonly Dictionary<string, string> NameTextKinds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".pdf"] = "PDF", [".docx"] = "DOCX", [".docm"] = "DOCX", [".xlsx"] = "XLSX", [".xlsm"] = "XLSX", [".xls"] = "XLS",
            [".txt"] = "TXT", [".md"] = "MD", [".csv"] = "CSV", [".log"] = "TXT", [".html"] = "TXT", [".htm"] = "TXT", [".rtf"] = "TXT", [".eml"] = "TXT",
        };

        /// <summary>
        /// Per file: the first text, or why there is none: "private", "secret", "cloud", "missing", "picture" (a photo or a scan without text:
        /// Skippy may read it with the text recognition of Windows), "encrypted", "unsupported", "unreadable".
        /// </summary>
        /// <param name="recognized">Path and text of pictures that Skippy read itself: the text gets the same checks as that of a file.</param>
        public object ReadForNames(List<string> paths, int maxChars = 1500, bool inProcess = false, CancellationToken ct = default,
            List<KeyValuePair<string, string>> recognized = null)
        {
            maxChars = Math.Max(200, Math.Min(4000, maxChars));
            var items = new List<object>();
            void Add(string raw, string text, string reason)
            {
                if (reason == null && SecretContentScanner.ContainsSecret(text)) reason = "secret";
                if (reason != null) text = null;
                else
                {
                    text = _guard.RedactPrivatePathsInText(text, new PrivacyRedactor());   // before the cut: a path cut in two is not recognized
                    if (text.Length > maxChars) text = text.Substring(0, char.IsHighSurrogate(text[maxChars - 1]) ? maxChars - 1 : maxChars);
                }
                items.Add(new { path = raw, text, reason });
            }
            using (var extractor = new SandboxedExtractClient(forceInProcess: inProcess))
                foreach (string raw in (paths ?? new List<string>()).Take(40))
                {
                    ct.ThrowIfCancellationRequested();
                    string text = null, reason;
                    try { reason = NameText(raw, extractor, maxChars, ct, out text); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception) { reason = "unreadable"; }   // moved or locked meanwhile: the other files are still read
                    Add(raw, text, reason);
                }
            foreach (var r in (recognized ?? new List<KeyValuePair<string, string>>()).Take(100))
                Add(r.Key, OneLine(r.Value), NoNameText(r.Key, out _));
            return new { items };
        }

        private static string OneLine(string s) => Regex.Replace(s ?? "", @"\s+", " ").Trim();

        /// <summary>Why nothing of this file may be used, or null.</summary>
        private string NoNameText(string raw, out string canon)
        {
            // Private comes first: whether a private file exists is not told either.
            if (_guard.IsPrivatePath(raw ?? "")) { canon = null; return "private"; }
            if (!_guard.TryCanonicalize(raw, mustExist: true, out canon, out _, out _, out _)) return "missing";
            if (_guard.IsPrivatePath(canon, resolveLinks: true)) return "private";
            if (!File.Exists(Win32Native.ToLongPath(canon))) return "missing";
            if (IsHardlinkOfPrivatePath(canon)) return "private";
            return LocalContentIndexService.IsSecretFilename(canon) ? "secret" : null;
        }

        private string NameText(string raw, SandboxedExtractClient extractor, int maxChars, CancellationToken ct, out string text)
        {
            text = null;
            string no = NoNameText(raw, out string canon);
            if (no != null) return no;
            string ext = Path.GetExtension(canon);
            if (Win32Native.IsLiveCloudOnly(canon)) return "cloud";
            if (new FileInfo(Win32Native.ToLongPath(canon)).Length == 0) return "empty";
            if (PictureExts.Contains(ext)) return "picture";
            if (!NameTextKinds.TryGetValue(ext, out string kind)) return "unsupported";

            var r = extractor.Extract(new ExtractRequest { Path = canon, Ext = kind, MaxPages = 3, MaxChars = maxChars * 4 }, 15000, out bool timedOut, ct);
            text = OneLine(r?.Text);
            if (timedOut || r == null) return "unreadable";
            if (r.Status == "encrypted" || r.Status == "missing") return r.Status;
            if (r.Status == "cloud_only") return "cloud";
            if (text.Length >= 12) return null;
            if (kind == "PDF" && (r.Status == "ok" || r.Status == "no_text_layer")) return "picture";   // a scan
            return text.Length > 0 ? null : r.Status == "ok" ? "empty" : "unreadable";
        }
    }
}
