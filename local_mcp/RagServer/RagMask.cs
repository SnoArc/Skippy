using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace RagServer
{
    /// <summary>
    /// 墨消し: hides the texts the user marked. They are marked in the rendered view, so the stored Markdown can hold the
    /// same text with ** marks, links, line breaks, table bars or a page mark in between: both sides are compared without them.
    /// The same rule is in src/RagMask.h (preview); tests/fixtures/ragmask/cases.json checks them.
    /// </summary>
    internal static class RagMask
    {
        private const char Block = '■';

        // Parts of the Markdown that the reader does not see as text.
        private static readonly Regex HiddenRx = new Regex(
            @"<!--[\s\S]*?-->"                                       // page marks
            + @"|^[ \t]*(?:```|~~~).*$"                              // code fences
            + @"|^[ \t]*\|?[ \t]*:?-{3,}:?[ \t]*(?:\|[ \t]*:?-{3,}:?[ \t]*)*\|?[ \t]*\r?$"   // table separators, rules
            + @"|^[ \t]*(?:>[ \t]*)*(?:[-*+]|[0-9]{1,3}[.)])[ \t]+"  // list markers
            + @"|\(p\.[0-9]{1,5}\)"                                  // page marks as the preview shows them
            + @"|(?<=\])\([^)\r\n]*\)",                              // link addresses
            RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.CultureInvariant);

        private static readonly Regex PageRx = new Regex(@"\(p\.[0-9]{1,5}\)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // The reader sees "&", the stored Markdown can hold "&amp;".
        private static readonly Regex EntityRx = new Regex(@"\G&(?:(amp)|(quot)|(apos|#39)|(lt|gt|nbsp));", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static bool IsMark(char c) =>
            char.IsWhiteSpace(c) || "*_`~#>|\\[]<".IndexOf(c) >= 0 || c == '\uFDD0' || c == '\uFDD1' || c == '\uFFFC' || c == '\u200B' || c == '\uFEFF';

        /// <param name="piece">The text is cut out of a longer one, so it can hold only a part of a hidden text.</param>
        public static string Apply(string text, IEnumerable<string> secrets, bool piece)
        {
            if (string.IsNullOrEmpty(text) || secrets == null) return text ?? "";
            var hide = new bool[text.Length];
            var hidden = HiddenRx.Matches(text);
            string plain = null;
            int[] at = null;

            foreach (string s in secrets)
            {
                if (string.IsNullOrEmpty(s)) continue;
                for (int i = text.IndexOf(s, StringComparison.Ordinal); i >= 0; i = text.IndexOf(s, i + 1, StringComparison.Ordinal))
                    for (int k = 0; k < s.Length; k++) hide[i + k] = true;

                if (plain == null) plain = Plain(text, hidden, out at);
                string p = Plain(s, PageRx.Matches(s), out _);
                if (p.Length < 2) continue;
                for (int i = plain.IndexOf(p, StringComparison.Ordinal); i >= 0; i = plain.IndexOf(p, i + 1, StringComparison.Ordinal))
                    for (int k = 0; k < p.Length; k++) hide[at[i + k]] = true;

                if (!piece) continue;
                // It can start or end in the middle of the hidden text, or lie inside it.
                int min = p.Length <= 6 ? 2 : 4;
                if (plain.Length >= min && plain.Length < p.Length && p.IndexOf(plain, StringComparison.Ordinal) >= 0)
                    foreach (int a in at) hide[a] = true;
                for (int n = Math.Min(p.Length - 1, plain.Length); n >= min; n--)
                    if (string.CompareOrdinal(plain, 0, p, p.Length - n, n) == 0) { for (int k = 0; k < n; k++) hide[at[k]] = true; break; }
                for (int n = Math.Min(p.Length - 1, plain.Length); n >= min; n--)
                    if (string.CompareOrdinal(plain, plain.Length - n, p, 0, n) == 0) { for (int k = 0; k < n; k++) hide[at[plain.Length - n + k]] = true; break; }
            }

            // The address of a link whose text is hidden can tell the same (mailto:…).
            foreach (Match m in hidden)
            {
                if (text[m.Index] != '(' || m.Index == 0 || text[m.Index - 1] != ']' || m.Length <= 2) continue;
                bool any = false;
                for (int i = m.Index - 2; i >= 0 && text[i] != '[' && text[i] != '\n' && !any; i--) any = hide[i];
                if (any) for (int i = m.Index + 1; i < m.Index + m.Length - 1; i++) hide[i] = true;
            }

            var chars = text.ToCharArray();
            for (int i = 0; i < chars.Length; i++) if (hide[i] && chars[i] != '\n' && chars[i] != '\r') chars[i] = Block;
            return new string(chars);
        }

        /// <summary>The text without layout; at[i] = position of character i in the original.</summary>
        private static string Plain(string text, MatchCollection hidden, out int[] at)
        {
            var pos = new List<int>(text.Length);
            var chars = new char[text.Length];
            int next = 0;
            for (int i = 0; i < text.Length; i++)
            {
                while (next < hidden.Count && hidden[next].Index + hidden[next].Length <= i) next++;
                if (next < hidden.Count && hidden[next].Index <= i) { i = hidden[next].Index + hidden[next].Length - 1; continue; }
                if (IsMark(text[i])) continue;
                if (text[i] == '&')
                {
                    var e = EntityRx.Match(text, i);
                    if (e.Success)
                    {
                        if (!e.Groups[4].Success)   // < > and the space are left out like other marks
                        {
                            chars[pos.Count] = e.Groups[1].Success ? '&' : e.Groups[2].Success ? '"' : '\'';
                            pos.Add(i);
                        }
                        i += e.Length - 1;
                        continue;
                    }
                }
                chars[pos.Count] = text[i];
                pos.Add(i);
            }
            at = pos.ToArray();
            return new string(chars, 0, pos.Count);
        }
    }
}
