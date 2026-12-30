using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace LocalFiles.Mcp
{
    /// <summary>
    /// U14 phase 3: server messages in the UI language. Japanese is the source text; English comes from
    /// <see cref="MessagesEn.Table"/>. Skippy starts the server with <c>--lang en</c> when its UI is English.
    /// Folder names, profile destinations and document-type categories are never translated.
    /// </summary>
    public static class L
    {
        public static bool English { get; set; }

        private static readonly Regex AsciiTail = new Regex(@"^[\x20-\x7E‐-‧←-⇿]+$", RegexOptions.Compiled);

        /// <summary>Plain message.</summary>
        public static string T(string jp)
        {
            if (!English || string.IsNullOrEmpty(jp)) return jp;
            if (MessagesEn.Table.TryGetValue(jp, out string en)) return en;
            // Already-bilingual messages ("日本語 / English"): show the English half.
            int i = jp.LastIndexOf(" / ", StringComparison.Ordinal);
            if (i > 0 && AsciiTail.IsMatch(jp.Substring(i + 3))) return jp.Substring(i + 3);
            return jp;
        }

        /// <summary>Message with placeholders ({0}, {1:N0} …), formatted after translation.</summary>
        public static string F(string jpFormat, params object[] args)
        {
            string fmt = T(jpFormat);
            try { return string.Format(CultureInfo.CurrentCulture, fmt, args); }
            catch (FormatException) { return string.Format(CultureInfo.CurrentCulture, jpFormat, args); }
        }
    }
}
