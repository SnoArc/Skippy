using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RagServer
{
    /// <summary>
    /// Fast, low-memory HuggingFace tokenizer.json Unigram (SentencePiece) tokenizer with compact flat-array Trie + Viterbi DP,
    /// NFKC/whitespace normalization, Metaspace pre-tokenization (prepend or never), and UTF-8 byte fallback.
    /// Supports both intfloat/multilingual-e5-small (XLM-R Unigram) and hotchpotch/japanese-reranker-xsmall-v2 (Unigram + byte_fallback).
    /// </summary>
    internal sealed class UnigramTokenizer
    {
        private sealed class BuildNode
        {
            public Dictionary<char, BuildNode> Next;
            public int TokenId = -1;
            public float Score;
        }

        private struct FlatNode
        {
            public int EdgeStart;
            public int EdgeCount;
            public int TokenId;
            public float Score;
        }

        private const char Metaspace = '\u2581'; // '▁'
        private static readonly Regex MultiSpaceRx = new Regex(@" {2,}", RegexOptions.Compiled);

        private readonly FlatNode[] _nodes;
        private readonly char[] _edgeChars;
        private readonly int[] _edgeTargets;
        private readonly int _unkId;
        private readonly bool _byteFallback;
        private readonly int[] _byteTokenIds;
        private readonly bool _normalizeNfkc;
        private readonly bool _collapseSpaces;
        private readonly bool _prependMetaspace;
        private readonly bool _splitOnMetaspace;
        private readonly double _unkScore;

        public int BosId { get; }
        public int EosId { get; }
        public int PadId { get; }

        private UnigramTokenizer(
            int unkId, int bosId, int eosId, int padId,
            bool byteFallback, bool normalizeNfkc, bool collapseSpaces, bool prependMetaspace, bool splitOnMetaspace,
            List<(string Piece, float Score)> vocab)
        {
            _unkId = unkId;
            BosId = bosId;
            EosId = eosId;
            PadId = padId;
            _byteFallback = byteFallback;
            _normalizeNfkc = normalizeNfkc;
            _collapseSpaces = collapseSpaces;
            _prependMetaspace = prependMetaspace;
            _splitOnMetaspace = splitOnMetaspace;
            _byteTokenIds = byteFallback ? new int[256] : null;
            if (_byteTokenIds != null)
                for (int i = 0; i < 256; i++) _byteTokenIds[i] = _unkId;

            var root = new BuildNode();
            int totalNodes = 1;
            int totalEdges = 0;
            float minScore = 0f;

            for (int id = 0; id < vocab.Count; id++)
            {
                string piece = vocab[id].Piece;
                float score = vocab[id].Score;
                if (score < minScore) minScore = score;

                if (_byteFallback && piece.Length == 6 && piece[0] == '<' && piece[1] == '0' && piece[2] == 'x' && piece[5] == '>')
                {
                    if (int.TryParse(piece.Substring(3, 2), System.Globalization.NumberStyles.HexNumber, null, out int b) && b >= 0 && b < 256)
                    {
                        _byteTokenIds[b] = id;
                        continue;
                    }
                }
                if (score == 0f && piece.Length >= 3 && piece[0] == '<' && piece[piece.Length - 1] == '>')
                    continue;
                if (string.IsNullOrEmpty(piece)) continue;

                var node = root;
                for (int k = 0; k < piece.Length; k++)
                {
                    char c = piece[k];
                    if (node.Next == null) node.Next = new Dictionary<char, BuildNode>(2);
                    if (!node.Next.TryGetValue(c, out var child))
                    {
                        child = new BuildNode();
                        node.Next[c] = child;
                        totalNodes++;
                        totalEdges++;
                    }
                    node = child;
                }
                if (node.TokenId < 0 || score > node.Score)
                {
                    node.TokenId = id;
                    node.Score = score;
                }
            }
            _unkScore = minScore - 10.0;

            // Flatten into compact struct/primitive arrays (eliminates ~250k Dictionary heap objects -> ~150 MB RAM saved!)
            _nodes = new FlatNode[totalNodes];
            _edgeChars = new char[totalEdges];
            _edgeTargets = new int[totalEdges];

            var queue = new BuildNode[totalNodes];
            queue[0] = root;
            int qHead = 0, qTail = 1, edgePos = 0;
            while (qHead < qTail)
            {
                int curIdx = qHead;
                var bn = queue[qHead++];
                int eStart = edgePos;
                int eCount = bn.Next?.Count ?? 0;
                if (eCount > 0)
                {
                    var pairs = new KeyValuePair<char, BuildNode>[eCount];
                    int p = 0;
                    foreach (var kv in bn.Next) pairs[p++] = kv;
                    Array.Sort(pairs, (a, b) => a.Key.CompareTo(b.Key));
                    for (int i = 0; i < eCount; i++)
                    {
                        int childIdx = qTail++;
                        queue[childIdx] = pairs[i].Value;
                        _edgeChars[edgePos] = pairs[i].Key;
                        _edgeTargets[edgePos] = childIdx;
                        edgePos++;
                    }
                }
                _nodes[curIdx] = new FlatNode
                {
                    EdgeStart = eStart,
                    EdgeCount = eCount,
                    TokenId = bn.TokenId,
                    Score = bn.Score,
                };
            }
        }

        public static UnigramTokenizer LoadFromTokenizerJson(string tokenizerJsonPath, int padIdOverride = -1)
        {
            using (var fs = File.OpenRead(tokenizerJsonPath))
            using (var doc = JsonDocument.Parse(fs))
            {
                var root = doc.RootElement;
                var model = root.GetProperty("model");
                string mtype = model.GetProperty("type").GetString();
                if (!string.Equals(mtype, "Unigram", StringComparison.OrdinalIgnoreCase))
                    throw new NotSupportedException($"Expected Unigram tokenizer.json, got '{mtype}'.");

                int unkId = model.TryGetProperty("unk_id", out var u) && u.ValueKind == JsonValueKind.Number ? u.GetInt32() : 0;
                bool byteFallback = model.TryGetProperty("byte_fallback", out var bf) && bf.ValueKind == JsonValueKind.True;

                var vocabEl = model.GetProperty("vocab");
                var vocab = new List<(string, float)>(vocabEl.GetArrayLength());
                int bosId = 0, eosId = 2, padId = 1;
                int idx = 0;
                foreach (var entry in vocabEl.EnumerateArray())
                {
                    string piece = entry[0].GetString() ?? "";
                    float score = (float)entry[1].GetDouble();
                    vocab.Add((piece, score));
                    if (piece == "<s>") bosId = idx;
                    else if (piece == "</s>") eosId = idx;
                    else if (piece == "<pad>") padId = idx;
                    idx++;
                }
                if (padIdOverride >= 0) padId = padIdOverride;

                bool normalizeNfkc = false;
                bool collapseSpaces = false;
                if (root.TryGetProperty("normalizer", out var norm) && norm.ValueKind == JsonValueKind.Object)
                {
                    string normJson = norm.GetRawText();
                    if (normJson.IndexOf("Precompiled", StringComparison.OrdinalIgnoreCase) >= 0
                        || normJson.IndexOf("NFKC", StringComparison.OrdinalIgnoreCase) >= 0)
                        normalizeNfkc = true;
                    if (normJson.IndexOf(" {2,}", StringComparison.Ordinal) >= 0)
                        collapseSpaces = true;
                }

                bool prependMetaspace = true;
                bool splitOnMetaspace = true;
                if (root.TryGetProperty("pre_tokenizer", out var pt) && pt.ValueKind == JsonValueKind.Object)
                {
                    if (pt.TryGetProperty("prepend_scheme", out var ps) && ps.ValueKind == JsonValueKind.String)
                        prependMetaspace = !string.Equals(ps.GetString(), "never", StringComparison.OrdinalIgnoreCase);
                    else if (pt.TryGetProperty("add_prefix_space", out var aps))
                        prependMetaspace = aps.ValueKind == JsonValueKind.True;
                    if (pt.TryGetProperty("split", out var sp))
                        splitOnMetaspace = sp.ValueKind == JsonValueKind.True;
                }

                return new UnigramTokenizer(unkId, bosId, eosId, padId, byteFallback, normalizeNfkc, collapseSpaces, prependMetaspace, splitOnMetaspace, vocab);
            }
        }

        private int FindChild(int nodeIdx, char c)
        {
            int lo = _nodes[nodeIdx].EdgeStart;
            int count = _nodes[nodeIdx].EdgeCount;
            if (count == 0) return -1;
            if (count <= 8)
            {
                int end = lo + count;
                for (int i = lo; i < end; i++)
                    if (_edgeChars[i] == c) return _edgeTargets[i];
                return -1;
            }
            int hi = lo + count - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                char mc = _edgeChars[mid];
                if (mc == c) return _edgeTargets[mid];
                if (mc < c) lo = mid + 1;
                else hi = mid - 1;
            }
            return -1;
        }

        public List<int> EncodeRaw(string text)
        {
            var ids = new List<int>();
            if (string.IsNullOrEmpty(text)) return ids;

            string s = text;
            if (_normalizeNfkc)
            {
                s = RagFiles.Nfkc(s);
                var sb = new StringBuilder(s.Length);
                for (int i = 0; i < s.Length; i++)
                {
                    char c = s[i];
                    sb.Append(char.IsWhiteSpace(c) ? ' ' : c);
                }
                s = sb.ToString();
            }
            if (_collapseSpaces)
                s = MultiSpaceRx.Replace(s, " ");
            if (_normalizeNfkc)
                s = s.Trim();
            if (s.Length == 0) return ids;

            if (_splitOnMetaspace)
            {
                int i = 0;
                while (i < s.Length)
                {
                    int sp = s.IndexOf(' ', i);
                    string seg;
                    if (sp < 0) { seg = s.Substring(i); i = s.Length; }
                    else { seg = s.Substring(i, sp - i); i = sp + 1; }
                    if (seg.Length == 0) continue;
                    string piece = (_prependMetaspace || ids.Count > 0) ? (Metaspace + seg) : seg;
                    ViterbiEncode(piece, ids);
                }
            }
            else
            {
                string replaced = s.Replace(' ', Metaspace);
                if (_prependMetaspace && (replaced.Length == 0 || replaced[0] != Metaspace))
                    replaced = Metaspace + replaced;
                ViterbiEncode(replaced, ids);
            }
            return ids;
        }

        public long[] EncodeSingle(string text, int maxLength = 512)
        {
            var raw = EncodeRaw(text);
            int maxBody = Math.Max(0, maxLength - 2);
            int len = Math.Min(raw.Count, maxBody);
            var outIds = new long[len + 2];
            outIds[0] = BosId;
            for (int i = 0; i < len; i++) outIds[i + 1] = raw[i];
            outIds[len + 1] = EosId;
            return outIds;
        }

        public long[] EncodePair(string textA, string textB, int maxLength = 512)
        {
            var a = EncodeRaw(textA);
            var b = EncodeRaw(textB);
            int maxBody = Math.Max(0, maxLength - 4);
            int lenA = a.Count, lenB = b.Count;
            while (lenA + lenB > maxBody)
            {
                if (lenA > lenB) lenA--;
                else lenB--;
            }
            var outIds = new long[lenA + lenB + 4];
            int k = 0;
            outIds[k++] = BosId;
            for (int i = 0; i < lenA; i++) outIds[k++] = a[i];
            outIds[k++] = EosId;
            outIds[k++] = BosId;
            for (int i = 0; i < lenB; i++) outIds[k++] = b[i];
            outIds[k++] = EosId;
            return outIds;
        }

        private void ViterbiEncode(string s, List<int> output)
        {
            int n = s.Length;
            if (n == 0) return;

            var bestScore = new double[n + 1];
            var bestPrev = new int[n + 1];
            var bestToken = new int[n + 1];
            for (int i = 1; i <= n; i++) bestScore[i] = double.NegativeInfinity;
            bestScore[0] = 0.0;

            for (int i = 0; i < n; i++)
            {
                if (double.IsNegativeInfinity(bestScore[i])) continue;
                double baseScore = bestScore[i];
                bool matchedAny = false;

                int nodeIdx = 0;
                for (int j = i; j < n; j++)
                {
                    nodeIdx = FindChild(nodeIdx, s[j]);
                    if (nodeIdx < 0) break;
                    int tid = _nodes[nodeIdx].TokenId;
                    if (tid >= 0)
                    {
                        matchedAny = true;
                        double cand = baseScore + _nodes[nodeIdx].Score;
                        if (cand > bestScore[j + 1])
                        {
                            bestScore[j + 1] = cand;
                            bestPrev[j + 1] = i;
                            bestToken[j + 1] = tid;
                        }
                    }
                }

                if (!matchedAny)
                {
                    int step = (char.IsHighSurrogate(s[i]) && i + 1 < n && char.IsLowSurrogate(s[i + 1])) ? 2 : 1;
                    double cand = baseScore + _unkScore;
                    if (cand > bestScore[i + step])
                    {
                        bestScore[i + step] = cand;
                        bestPrev[i + step] = i;
                        bestToken[i + step] = -1;
                    }
                }
            }

            var spans = new List<(int Start, int End, int Tok)>();
            int pos = n;
            while (pos > 0)
            {
                int prev = bestPrev[pos];
                spans.Add((prev, pos, bestToken[pos]));
                pos = prev;
            }

            bool prevWasUnk = false;
            for (int idx = spans.Count - 1; idx >= 0; idx--)
            {
                var sp = spans[idx];
                if (sp.Tok >= 0)
                {
                    output.Add(sp.Tok);
                    prevWasUnk = false;
                }
                else if (_byteFallback)
                {
                    byte[] utf8 = Encoding.UTF8.GetBytes(s.Substring(sp.Start, sp.End - sp.Start));
                    for (int b = 0; b < utf8.Length; b++)
                        output.Add(_byteTokenIds[utf8[b]]);
                    prevWasUnk = false;
                }
                else
                {
                    if (!prevWasUnk) output.Add(_unkId);
                    prevWasUnk = true;
                }
            }
        }
    }
}
