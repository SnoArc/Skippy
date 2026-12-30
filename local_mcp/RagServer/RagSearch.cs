using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RagServer
{
    /// <summary>
    /// Native hybrid RAG search: Vector (ONNX multilingual-e5-small) + BM25 + Title/Breadcrumb boost
    /// + section-vocabulary typo resolution + follow-up history context + RRF fusion
    /// + ONNX CrossEncoder reranking (japanese-reranker-xsmall-v2) + redaction masking.
    /// Same results as the Python engine it replaced.
    /// </summary>
    internal static class RagSearch
    {
        public const double RagMinScore = 0.10;

        private static readonly HashSet<string> EnStopwords = new HashSet<string>(StringComparer.Ordinal)
        {
            "a", "an", "and", "are", "as", "at", "about", "be", "been", "being", "but", "by",
            "can", "could", "did", "do", "does", "explain", "for", "from", "give", "had", "has",
            "have", "how", "i", "if", "in", "into", "is", "it", "its", "me", "my", "of", "on",
            "or", "please", "should", "show", "tell", "that", "the", "their", "them", "there",
            "these", "they", "this", "those", "to", "us", "was", "we", "were", "what", "when",
            "where", "which", "who", "why", "will", "with", "would", "you", "your",
        };

        private static readonly Regex AsciiTokRx = new Regex(@"[a-z0-9_][a-z0-9_.\-]*", RegexOptions.Compiled);
        private static readonly Regex CjkRunRx = new Regex(@"[\u3040-\u30ff\u3400-\u9fffー々〆]+", RegexOptions.Compiled);
        private static readonly Regex VocabAsciiRx = new Regex(@"^[a-z0-9_][a-z0-9_.\-]{2,}$", RegexOptions.Compiled);
        private static readonly Regex QueryWordRx = new Regex(@"\b[A-Za-z][A-Za-z0-9_]{3,}\b", RegexOptions.Compiled);

        private static readonly Regex OverviewIntentRx = new Regex(
            @"(?:\b(?:summar(?:y|ize|ise|izing|ising)|overview|key\s+points?|main\s+(?:points?|topics?|ideas?)|takeaways?|outline|tl;?dr|recap|brief(?:ing)?)\b"
            + @"|\bwhat(?:'s|\s+is)\s+in\s+(?:this|these|the)\s+(?:doc|docs|document|documents|section|sections|file|files|knowledge)\b"
            + @"|\bwhat\s+do(?:es)?\s+(?:this|these|the)\s+(?:doc|docs|document|documents|section|sections|file|files)\s+(?:say|cover|contain|talk\s+about)\b"
            + @"|要約|まとめ|概要|要点|ポイント|全体像|何が書|どんな内容|内容を教え|内容を説明|ざっくり)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        internal static readonly Regex NamesDocumentsRx = new Regex(
            @"\b(?:docs?|documents?|sections?|files?|pages?|knowledge|everything|all)\b|資料|文書|ドキュメント|ファイル|セクション|ナレッジ|全体|すべて|全て|全部",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly HashSet<string> OverviewEnMetaWords = new HashSet<string>(StringComparer.Ordinal)
        {
            "summary", "summarize", "summarise", "summarizing", "summarising", "overview", "outline", "recap",
            "brief", "briefing", "tldr", "tl", "dr", "key", "main", "point", "points", "topic", "topics",
            "idea", "ideas", "takeaway", "takeaways", "selected", "checked", "current", "chosen",
            "knowledge", "base", "kb", "doc", "docs", "document", "documents", "section", "sections",
            "file", "files", "page", "pages", "all", "everything", "content", "contents", "info", "information",
            "say", "says", "cover", "covers", "contain", "contains", "talk", "talks", "list", "provide",
            "short", "quick", "high", "level", "general", "entire", "whole", "full",
        };

        private static readonly Regex OverviewJpStripRx = new Regex(
            @"選択(?:中|した|された)?|選んだ|チェック(?:した|済み)?|ナレッジベース|ナレッジ|ドキュメント|セクション|ファイル|資料|文書|"
            + @"全体像|全体|内容|要約|まとめ(?:て)?|概要|要点|ポイント|ざっくり|詳しく|簡潔(?:に)?|"
            + @"何が書(?:いて|かれ)?|どんな|教えて|説明(?:して)?|整理(?:して)?|一覧|"
            + @"この|その|これら|すべて|全て|全部|について|から|まで|って|して|ください|下さい|お願い(?:します)?|"
            + @"いる|ある|あるか|ですか|ますか|のか|[のをはがにでとやもへ、。！？\?\!\s\.\,\-\—\:\/\(\)（）「」『』]",
            RegexOptions.Compiled);

        /// <summary>
        /// True when the user is asking for a general summary / overview of whatever documents they ticked,
        /// with no specific domain/topic terms that should be filtered against a relevance threshold.
        /// </summary>
        internal static bool IsBroadOverviewQuery(string query)
        {
            if (string.IsNullOrWhiteSpace(query) || !OverviewIntentRx.IsMatch(query)) return false;
            string norm = RagFiles.Nfkc(query).ToLowerInvariant();
            foreach (Match m in AsciiTokRx.Matches(norm))
            {
                string w = m.Value;
                if (w.Length <= 1) continue;
                if (EnStopwords.Contains(w) || OverviewEnMetaWords.Contains(w)) continue;
                return false; // contains a specific English topic word (e.g. "Summarize quantum entanglement")
            }
            string strippedJp = OverviewJpStripRx.Replace(norm, "");
            foreach (Match m in CjkRunRx.Matches(strippedJp))
            {
                if (m.Value.Length > 0) return false; // contains a specific Japanese topic word (e.g. "カレーを要約")
            }
            return true;
        }

        private static List<RagChunk> SelectOverviewChunks(SectionCache sc, Func<ChunkMeta, bool> keep, int maxChunks)
        {
            var allowed = new List<(int Index, RagChunk Chunk)>();
            for (int i = 0; i < sc.Chunks.Count; i++)
                if (keep(sc.Chunks[i].Metadata)) allowed.Add((i, sc.Chunks[i]));
            if (allowed.Count <= maxChunks)
                return allowed.Select(x => x.Chunk).ToList();

            var pickedIndices = new HashSet<int>();
            var byDoc = new Dictionary<string, List<(int Index, RagChunk Chunk)>>(StringComparer.Ordinal);
            var docOrder = new List<string>();
            foreach (var item in allowed)
            {
                string did = item.Chunk.Metadata?.DocId ?? "";
                if (!byDoc.TryGetValue(did, out var list)) { byDoc[did] = list = new List<(int, RagChunk)>(); docOrder.Add(did); }
                list.Add(item);
            }
            // First guarantee the opening chunk of each selected document (up to maxChunks)
            foreach (string did in docOrder)
            {
                if (pickedIndices.Count >= maxChunks) break;
                pickedIndices.Add(byDoc[did][0].Index);
            }
            // Fill remaining slots evenly across all allowed chunks so the summary spans the full text
            int remaining = maxChunks - pickedIndices.Count;
            if (remaining > 0)
            {
                var rest = allowed.Where(x => !pickedIndices.Contains(x.Index)).ToList();
                if (rest.Count <= remaining)
                {
                    foreach (var r in rest) pickedIndices.Add(r.Index);
                }
                else
                {
                    for (int slot = 0; slot < remaining; slot++)
                    {
                        int pos = (int)Math.Round(slot * (rest.Count - 1.0) / Math.Max(1, remaining - 1));
                        pickedIndices.Add(rest[Math.Min(pos, rest.Count - 1)].Index);
                    }
                }
            }
            return allowed.Where(x => pickedIndices.Contains(x.Index)).Select(x => x.Chunk).ToList();
        }

        public static List<string> Tokenize(string text, bool dropStopwords = false)
        {
            var tokens = new List<string>();
            if (string.IsNullOrEmpty(text)) return tokens;

            string t = RagFiles.Nfkc(text).ToLowerInvariant();
            var words = new List<string>();
            foreach (Match m in AsciiTokRx.Matches(t)) words.Add(m.Value);
            if (dropStopwords && words.Count > 0)
            {
                var filtered = words.Where(w => !EnStopwords.Contains(w) && w.Length > 1).ToList();
                if (filtered.Count > 0) words = filtered;
            }
            tokens.AddRange(words);

            foreach (Match m in CjkRunRx.Matches(t))
            {
                string run = m.Value;
                if (run.Length == 1) tokens.Add(run);
                else for (int i = 0; i < run.Length - 1; i++) tokens.Add(run.Substring(i, 2));
            }
            return tokens;
        }

        public static void BuildBm25AndVocab(SectionCache sc)
        {
            int n = sc.Chunks.Count;
            var docs = new List<Dictionary<string, int>>(n);
            var df = new Dictionary<string, int>(StringComparer.Ordinal);
            var lens = new int[n];
            long totalLen = 0;

            for (int i = 0; i < n; i++)
            {
                var tf = new Dictionary<string, int>(StringComparer.Ordinal);
                var toks = Tokenize(sc.Chunks[i].EmbedText ?? sc.Chunks[i].Text ?? "", dropStopwords: false);
                lens[i] = toks.Count;
                totalLen += toks.Count;
                foreach (string tok in toks)
                    tf[tok] = tf.TryGetValue(tok, out int c) ? c + 1 : 1;
                foreach (string tok in tf.Keys)
                    df[tok] = df.TryGetValue(tok, out int d) ? d + 1 : 1;
                docs.Add(tf);
            }

            var idf = new Dictionary<string, double>(df.Count, StringComparer.Ordinal);
            var asciiVocab = new List<string>();
            var asciiDf = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var kv in df)
            {
                idf[kv.Key] = Math.Log(1.0 + (n - kv.Value + 0.5) / (kv.Value + 0.5));
                if (VocabAsciiRx.IsMatch(kv.Key))
                {
                    asciiVocab.Add(kv.Key);
                    asciiDf[kv.Key] = kv.Value;
                }
            }

            sc.Bm25Docs = docs;
            sc.Bm25Idf = idf;
            sc.Bm25Lens = lens;
            sc.Bm25AvgLen = n > 0 ? Math.Max(1.0, (double)totalLen / n) : 1.0;
            sc.AsciiVocab = asciiVocab;
            sc.AsciiDf = asciiDf;
        }

        /// <summary>Matches Python difflib.SequenceMatcher(None, a, b).ratio().</summary>
        internal static double SequenceMatcherRatio(string a, string b)
        {
            if (string.IsNullOrEmpty(a) && string.IsNullOrEmpty(b)) return 1.0;
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0.0;
            int matches = CountMatchingBlocks(a, 0, a.Length, b, 0, b.Length);
            return 2.0 * matches / (a.Length + b.Length);
        }

        private static int CountMatchingBlocks(string a, int aLo, int aHi, string b, int bLo, int bHi)
        {
            int bestI = aLo, bestJ = bLo, bestSize = 0;
            var j2len = new Dictionary<int, int>();
            for (int i = aLo; i < aHi; i++)
            {
                var next = new Dictionary<int, int>();
                for (int j = bLo; j < bHi; j++)
                {
                    if (a[i] == b[j])
                    {
                        int k = (j > bLo && j2len.TryGetValue(j - 1, out int prev) ? prev : 0) + 1;
                        next[j] = k;
                        if (k > bestSize)
                        {
                            bestI = i - k + 1;
                            bestJ = j - k + 1;
                            bestSize = k;
                        }
                    }
                }
                j2len = next;
            }
            if (bestSize == 0) return 0;
            int total = bestSize;
            if (aLo < bestI && bLo < bestJ) total += CountMatchingBlocks(a, aLo, bestI, b, bLo, bestJ);
            if (bestI + bestSize < aHi && bestJ + bestSize < bHi) total += CountMatchingBlocks(a, bestI + bestSize, aHi, b, bestJ + bestSize, bHi);
            return total;
        }

        public static string ResolveTypos(SectionCache sc, string query)
        {
            if (string.IsNullOrEmpty(query) || sc.AsciiVocab == null || sc.AsciiVocab.Count == 0) return query ?? "";
            var vocabSet = sc.AsciiDf;
            return QueryWordRx.Replace(query, m =>
            {
                string raw = m.Value;
                string low = raw.ToLowerInvariant();
                if (low.Length < 4 || EnStopwords.Contains(low) || vocabSet.ContainsKey(low))
                    return raw;

                // 1. Exact prefix match in this section's vocabulary (e.g. constexp -> constexpr)
                string bestPrefix = null;
                int bestDf = -1;
                foreach (string w in sc.AsciiVocab)
                {
                    if (w.StartsWith(low, StringComparison.Ordinal) && w.Length <= low.Length + 6)
                    {
                        int df = vocabSet[w];
                        if (bestPrefix == null || df > bestDf || (df == bestDf && w.Length < bestPrefix.Length))
                        {
                            bestPrefix = w;
                            bestDf = df;
                        }
                    }
                }
                if (bestPrefix != null) return bestPrefix;

                // 2. Close edit-distance typo match (ratio >= 0.80)
                var close = new List<(string Word, double Ratio, int Df)>();
                foreach (string w in sc.AsciiVocab)
                {
                    // Fast length upper bound: 2*min(len)/(lenA+lenB) < 0.80 cannot pass
                    int minL = Math.Min(low.Length, w.Length);
                    if (2.0 * minL / (low.Length + w.Length) < 0.80) continue;
                    double r = SequenceMatcherRatio(low, w);
                    if (r >= 0.80) close.Add((w, r, vocabSet[w]));
                }
                if (close.Count > 0)
                {
                    return close.OrderByDescending(x => x.Ratio).Take(3)
                                .OrderByDescending(x => x.Df)
                                .First().Word;
                }
                return raw;
            });
        }

        private static List<(string Id, double Score)> KeywordSearch(SectionCache sc, string query, int n, Func<ChunkMeta, bool> keep)
        {
            var qToks = Tokenize(query, dropStopwords: true);
            if (qToks.Count == 0 || sc.Chunks.Count == 0) return new List<(string, double)>();
            var q = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string t in qToks) q[t] = q.TryGetValue(t, out int c) ? c + 1 : 1;

            const double k1 = 1.5, b = 0.75;
            double avg = sc.Bm25AvgLen;
            var scored = new List<(string Id, double Score)>();
            for (int i = 0; i < sc.Chunks.Count; i++)
            {
                var c = sc.Chunks[i];
                if (!keep(c.Metadata)) continue;
                var d = sc.Bm25Docs[i];
                double len = sc.Bm25Lens[i];
                double s = 0.0;
                foreach (var kv in q)
                {
                    if (d.TryGetValue(kv.Key, out int tf) && sc.Bm25Idf.TryGetValue(kv.Key, out double idfVal))
                        s += idfVal * tf * (k1 + 1.0) / (tf + k1 * (1.0 - b + b * len / avg)) * kv.Value;
                }
                if (s > 0.0) scored.Add((c.Id, s));
            }
            scored.Sort((a, b2) => b2.Score.CompareTo(a.Score));
            return scored.Count > n ? scored.GetRange(0, n) : scored;
        }

        private static List<(string Id, double Score)> TitleSearch(SectionCache sc, string query, int n, Func<ChunkMeta, bool> keep)
        {
            var qTerms = new HashSet<string>(Tokenize(query, dropStopwords: true), StringComparer.Ordinal);
            if (qTerms.Count == 0 || sc.Chunks.Count == 0) return new List<(string, double)>();

            var scored = new List<(string Id, string DocId, double Score)>();
            for (int i = 0; i < sc.Chunks.Count; i++)
            {
                var c = sc.Chunks[i];
                if (!keep(c.Metadata)) continue;
                string bc = c.Metadata?.Breadcrumb ?? "";
                if (bc.Length == 0) continue;
                var bcTerms = new HashSet<string>(Tokenize(bc, dropStopwords: true), StringComparer.Ordinal);
                int overlap = 0;
                foreach (string qt in qTerms) if (bcTerms.Contains(qt)) overlap++;
                if (overlap == 0) continue;
                double ratio = (double)overlap / qTerms.Count;
                string docId = !string.IsNullOrEmpty(c.Metadata.DocId) ? c.Metadata.DocId : c.Id;
                double idxBonus = (c.Id.EndsWith("#0", StringComparison.Ordinal) || c.Id.EndsWith("#1", StringComparison.Ordinal)) ? 0.15 : 0.0;
                scored.Add((c.Id, docId, ratio + idxBonus));
            }
            scored.Sort((a, b2) => b2.Score.CompareTo(a.Score));

            var outList = new List<(string Id, double Score)>();
            var seenDocs = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var item in scored)
            {
                int cnt = seenDocs.TryGetValue(item.DocId, out int v) ? v : 0;
                if (cnt >= 2) continue;
                seenDocs[item.DocId] = cnt + 1;
                outList.Add((item.Id, item.Score));
                if (outList.Count >= n) break;
            }
            return outList;
        }

        private static List<(string Id, double Score)> VectorSearch(SectionCache sc, OnnxRagModels models, string query, int n, Func<ChunkMeta, bool> keep)
        {
            int count = sc.Chunks.Count;
            if (count == 0 || sc.VectorsFlat == null || sc.VectorsFlat.Length < count * OnnxRagModels.EmbeddingDim)
                return new List<(string, double)>();

            float[] qvec = models.EmbedOne("query: " + query);
            int dim = OnnxRagModels.EmbeddingDim;
            float[] flat = sc.VectorsFlat;
            var scored = new List<(string Id, double Score)>(count);

            for (int i = 0; i < count; i++)
            {
                if (!keep(sc.Chunks[i].Metadata)) continue;
                int off = i * dim;
                float dot = 0f;
                for (int d = 0; d < dim; d++) dot += qvec[d] * flat[off + d];
                scored.Add((sc.Chunks[i].Id, dot));
            }
            scored.Sort((a, b2) => b2.Score.CompareTo(a.Score));
            return scored.Count > n ? scored.GetRange(0, n) : scored;
        }

        private static string ShortTitle(string t)
        {
            if (string.IsNullOrEmpty(t) || t.Length <= 30) return t ?? "";
            foreach (string sep in new[] { " | ", "｜", " - " })
            {
                int idx = t.IndexOf(sep, StringComparison.Ordinal);
                if (idx >= 0) return t.Substring(0, idx).Trim();
            }
            return t;
        }

        /// <summary>
        /// Title, headings and text as the AI may see them. Hidden text can start in a heading and go on in the text below it,
        /// so they are looked at together, and every heading also as a piece (the rest can be in another chunk).
        /// </summary>
        internal static (string Title, string Heading, string Text) MaskHit(string sid, Dictionary<string, List<string>> redactions, string title, string heading, string text)
        {
            title = title ?? ""; heading = heading ?? ""; text = text ?? "";
            string Together(string above, string below, bool first)
            {
                string joined = RagStore.MaskText(sid, above + "\n" + below, redactions);   // every character keeps its place
                return first ? joined.Substring(0, above.Length) : joined.Substring(above.Length + 1);
            }
            string Both(string a, string b) => new string(a.Select((c, i) => c == '■' ? c : b[i]).ToArray());

            string maskedHeading = Both(string.Join(" > ", heading.Split(new[] { " > " }, StringSplitOptions.None).Select(h => RagStore.MaskText(sid, h, redactions))), Together(heading, text, true));
            string maskedTitle = Both(RagStore.MaskText(sid, title, redactions), Together(title, heading.Length > 0 ? heading : text, true));
            return (maskedTitle, maskedHeading, Both(RagStore.MaskText(sid, text, redactions), Together(heading, text, false)));
        }

        public static object RagContext(
            RagStore store, OnnxRagModels models,
            IReadOnlyList<string> queries, JsonElement selectionEl, int k = 6, string historyContext = "")
        {
            // Read per scope and only when selected: personal sections stay usable when the shared folder is not.
            var scopes = new Dictionary<string, (Dictionary<string, SectionEntry> Reg, Dictionary<string, List<string>> Red)>(StringComparer.Ordinal);
            string query = (queries != null && queries.Count > 0) ? (queries[0] ?? "") : "";
            var parts = new List<object>();
            int dropped = 0;

            if (selectionEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in selectionEl.EnumerateArray())
                {
                    string sid = RagStore.Str(entry, "corpus");
                    if (string.IsNullOrEmpty(sid)) continue;
                    string scope = RagStore.ScopeOfId(sid);
                    if (!scopes.TryGetValue(scope, out var data))
                        scopes[scope] = data = (store.LoadRegistry(scope).ToDictionary(x => x.Id, StringComparer.Ordinal), store.LoadRedactions(scope));
                    if (!data.Reg.TryGetValue(sid, out var sec)) continue;
                    var redactions = data.Red;
                    string dbDir = store.DirOf(sec);
                    if (!System.IO.File.Exists(System.IO.Path.Combine(dbDir, "chunks.jsonl"))) continue;

                    bool selectAll = entry.TryGetProperty("all", out var allEl) && allEl.ValueKind == JsonValueKind.True;
                    HashSet<string> allowedDocs = null;
                    Dictionary<string, HashSet<string>> allowedHeads = null;

                    var sc = store.GetOrLoadSection(dbDir, models);
                    if (!selectAll)
                    {
                        allowedDocs = new HashSet<string>(StringComparer.Ordinal);
                        if (entry.TryGetProperty("docs", out var dArr) && dArr.ValueKind == JsonValueKind.Array)
                            foreach (var d in dArr.EnumerateArray())
                                if (d.ValueKind == JsonValueKind.String) allowedDocs.Add(d.GetString());

                        allowedHeads = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                        if (entry.TryGetProperty("parts", out var pArr) && pArr.ValueKind == JsonValueKind.Array)
                        {
                            var partPairs = new List<(string DocId, string Prefix)>();
                            foreach (var p in pArr.EnumerateArray())
                                if (p.ValueKind == JsonValueKind.Array && p.GetArrayLength() >= 2)
                                    partPairs.Add((p[0].GetString() ?? "", p[1].GetString() ?? ""));
                            foreach (var c in sc.Chunks)
                            {
                                string cd = c.Metadata?.DocId ?? "";
                                string ch = c.Metadata?.Heading ?? "";
                                foreach (var pp in partPairs)
                                {
                                    if (cd == pp.DocId && (ch == pp.Prefix || ch.StartsWith(pp.Prefix + " > ", StringComparison.Ordinal)))
                                    {
                                        if (!allowedHeads.TryGetValue(pp.DocId, out var hs)) allowedHeads[pp.DocId] = hs = new HashSet<string>(StringComparer.Ordinal);
                                        hs.Add(ch);
                                    }
                                }
                            }
                        }
                        if (allowedDocs.Count == 0 && allowedHeads.Count == 0) continue;
                    }

                    Func<ChunkMeta, bool> keep = selectAll
                        ? (Func<ChunkMeta, bool>)(_ => true)
                        : (m =>
                        {
                            string did = m?.DocId ?? "";
                            if (allowedDocs.Contains(did)) return true;
                            return allowedHeads.TryGetValue(did, out var hs) && hs.Contains(m?.Heading ?? "");
                        });

                    var docsMap = store.LoadDocs(dbDir).ToDictionary(d => d.Id, StringComparer.Ordinal);
                    if (docsMap.Count == 0 || sc.Chunks.Count == 0) continue;

                    var keptChunks = new List<object>();
                    void AddChunkPayload(RagChunk chunk, double score)
                    {
                        var m = chunk.Metadata;
                        docsMap.TryGetValue(m.DocId ?? "", out var docInfo);
                        // The title, the headings and the address go to the AI too, so they are masked as well.
                        string Hide(string x) => RagStore.MaskText(sid, x, redactions, piece: false);
                        var (docTitle, heading, maskedText) = MaskHit(sid, redactions, docInfo?.Title, m.Heading, chunk.Text);
                        string crumb = Hide(string.Join(" > ", new[] { docTitle, heading }.Where(x => !string.IsNullOrEmpty(x))));
                        keptChunks.Add(new
                        {
                            id = chunk.Id,
                            score = Math.Round(score, 4),
                            doc_id = m.DocId,
                            doc_title = ShortTitle(docTitle),
                            heading,
                            page = m.Page,
                            source = Hide(docInfo?.Source ?? ""),
                            breadcrumb = crumb,
                            text = maskedText,
                        });
                    }

                    // "Summarize that" after a question is about its topic; "summarize the documents" is about the documents.
                    bool broad = IsBroadOverviewQuery(query), broadOverview = broad && (string.IsNullOrWhiteSpace(historyContext) || NamesDocumentsRx.IsMatch(query));
                    List<(RagChunk Chunk, double Score)> hits = null;
                    if (!broadOverview)
                    {
                        // Hidden words must not decide what is found: "is X in there?" would be answered by the hit itself.
                        hits = Retrieve(sc, models, query, k, pool: 35, keep: keep, historyContext: historyContext, seen: x => RagStore.MaskText(sid, x, redactions));
                        if (broad && !hits.Any(h => h.Score >= RagMinScore)) broadOverview = true;   // nothing about the topic here
                    }
                    if (broadOverview)
                    {
                        // Broad "summarize the selected documents" query: return representative chunks across the selected
                        // docs in reading order instead of letting the cross-encoder reject meta-queries below 0.10.
                        int maxOverview = Math.Max(k, 8);
                        foreach (var ch in SelectOverviewChunks(sc, keep, maxOverview))
                            AddChunkPayload(ch, 1.0);
                    }
                    else
                    {
                        var passed = new List<(RagChunk Chunk, double Score)>();
                        foreach (var h in hits)
                        {
                            if (h.Score < RagMinScore) { dropped++; continue; }
                            passed.Add(h);
                        }

                        // Expand immediately adjacent chunks sharing the exact same doc + heading so split sections
                        // (e.g. a 1-sentence tail chunk) never lose their preceding/following explanation.
                        int maxExpanded = Math.Max(k, 8);
                        var emittedIds = new HashSet<string>(StringComparer.Ordinal);
                        var orderedOut = new List<(RagChunk Chunk, double Score)>();
                        foreach (var h in passed)
                        {
                            if (emittedIds.Add(h.Chunk.Id))
                                orderedOut.Add(h);
                            string heading = h.Chunk.Metadata?.Heading ?? "";
                            string docId = h.Chunk.Metadata?.DocId ?? "";
                            if (string.IsNullOrEmpty(heading) || !sc.IdToIndex.TryGetValue(h.Chunk.Id, out int idx)) continue;
                            foreach (int delta in new[] { -1, 1 })
                            {
                                if (orderedOut.Count >= maxExpanded) break;
                                int ni = idx + delta;
                                if (ni < 0 || ni >= sc.Chunks.Count) continue;
                                var nb = sc.Chunks[ni];
                                if (!string.Equals(nb.Metadata?.DocId, docId, StringComparison.Ordinal)) continue;
                                if (!string.Equals(nb.Metadata?.Heading, heading, StringComparison.Ordinal)) continue;
                                if (!keep(nb.Metadata)) continue;
                                if (emittedIds.Add(nb.Id))
                                    orderedOut.Add((nb, h.Score * 0.95));
                            }
                        }

                        foreach (var item in orderedOut)
                            AddChunkPayload(item.Chunk, item.Score);
                    }
                    if (keptChunks.Count > 0)
                    {
                        parts.Add(new
                        {
                            query,
                            corpus = "docs",
                            section = sid,
                            title = string.IsNullOrEmpty(sec.Title) ? sid : RagStore.MaskText(sid, sec.Title, redactions, piece: false),
                            overview = broadOverview,
                            chunks = keptChunks,
                        });
                    }
                }
            }

            return new
            {
                query,
                corpus = "rag",
                parts,
                relevant = parts.Count > 0,
                dropped,
                min_score = RagMinScore,
            };
        }

        internal static List<(RagChunk Chunk, double Score)> Retrieve(
            SectionCache sc, OnnxRagModels models, string query, int k, int pool, Func<ChunkMeta, bool> keep, string historyContext, Func<string, string> seen = null)
        {
            string effQuery = ResolveTypos(sc, query);
            var lists = new Dictionary<string, List<(string Id, double Score)>>
            {
                ["vector"] = VectorSearch(sc, models, effQuery, pool, keep),
                ["keyword"] = KeywordSearch(sc, effQuery, pool, keep),
                ["title"] = TitleSearch(sc, effQuery, pool, keep),
            };

            string effHist = !string.IsNullOrWhiteSpace(historyContext) ? ResolveTypos(sc, historyContext) : "";
            string ctxQuery = !string.IsNullOrWhiteSpace(effHist) ? (effHist + " " + effQuery).Trim() : "";
            if (!string.IsNullOrEmpty(ctxQuery) && !string.Equals(ctxQuery, effQuery, StringComparison.Ordinal))
            {
                lists["ctx_vector"] = VectorSearch(sc, models, ctxQuery, pool, keep);
                lists["ctx_keyword"] = KeywordSearch(sc, ctxQuery, pool, keep);
                lists["ctx_title"] = TitleSearch(sc, ctxQuery, pool, keep);
            }

            var fused = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var kv in lists)
            {
                double weight = kv.Key == "title" ? 1.2 : kv.Key.StartsWith("ctx_", StringComparison.Ordinal) ? 0.85 : 1.0;
                for (int rank = 0; rank < kv.Value.Count; rank++)
                {
                    string cid = kv.Value[rank].Id;
                    fused[cid] = (fused.TryGetValue(cid, out double cur) ? cur : 0.0) + weight / (60.0 + rank + 1.0);
                }
            }

            var orderedIds = fused.OrderByDescending(x => x.Value).Select(x => x.Key).Take(Math.Max(pool, k)).ToList();
            var cands = new List<RagChunk>();
            foreach (string cid in orderedIds)
                if (sc.IdToIndex.TryGetValue(cid, out int idx)) cands.Add(sc.Chunks[idx]);
            if (cands.Count == 0) return new List<(RagChunk, double)>();

            int topN = Math.Min(cands.Count, Math.Max(30, k));
            var topCands = cands.Take(topN).ToList();
            string rerankQ = !string.IsNullOrWhiteSpace(effHist) ? $"{effHist} — {effQuery}".Trim() : effQuery;
            var docInputs = topCands.Select(c => $"{c.Metadata?.Breadcrumb ?? ""}\n{c.Text ?? ""}").Select(x => seen?.Invoke(x) ?? x).ToList();
            var scores = models.RerankBatch(rerankQ, docInputs, batchSize: 8);

            var reranked = new List<(RagChunk Chunk, double Score)>(topCands.Count);
            for (int i = 0; i < topCands.Count; i++) reranked.Add((topCands[i], scores[i]));
            reranked.Sort((a, b2) => b2.Score.CompareTo(a.Score));
            return reranked.Take(k).ToList();
        }
    }
}
