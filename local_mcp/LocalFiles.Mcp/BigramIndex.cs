using System;
using System.Collections.Generic;
using System.Text;

namespace LocalFiles.Mcp
{
    /// <summary>
    /// Extracts distinct adjacent 2-character word pairs (bigrams) for FTS5's ascii tokenizer
    /// so 2-character Japanese terms (e.g. 青葉, 見積, 図面, 2階) match instantly with exact counts,
    /// without a word list.
    /// </summary>
    internal static class BigramIndex
    {
        public static bool IsWordChar(int codePoint)
        {
            if (codePoint > 0x7F) return codePoint > 0xFFFF || !char.IsWhiteSpace((char)codePoint);
            return (codePoint >= '0' && codePoint <= '9') ||
                   (codePoint >= 'a' && codePoint <= 'z') ||
                   (codePoint >= 'A' && codePoint <= 'Z');
        }

        public static string ExtractUnique(string normalized)
        {
            if (string.IsNullOrEmpty(normalized)) return string.Empty;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var sb = new StringBuilder();
            int prevStart = -1, prevLen = 0;
            bool prevWord = false;

            for (int i = 0; i < normalized.Length;)
            {
                int len = char.IsHighSurrogate(normalized[i]) && i + 1 < normalized.Length && char.IsLowSurrogate(normalized[i + 1]) ? 2 : 1;
                int cp = len == 2 ? char.ConvertToUtf32(normalized[i], normalized[i + 1]) : normalized[i];
                bool word = len == 2 || (IsWordChar(cp) && !char.IsSurrogate(normalized[i]));

                if (word && prevWord)
                {
                    string pair = normalized.Substring(prevStart, prevLen + len);
                    if (seen.Add(pair))
                    {
                        if (sb.Length > 0) sb.Append(' ');
                        sb.Append(pair);
                    }
                }
                prevStart = i;
                prevLen = len;
                prevWord = word;
                i += len;
            }
            return sb.ToString();
        }
    }
}
