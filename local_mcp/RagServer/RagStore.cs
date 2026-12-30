using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RagServer
{
    internal sealed class SectionEntry
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("title")] public string Title { get; set; } = "";
        [JsonPropertyName("kind")] public string Kind { get; set; } = "docs";
        [JsonPropertyName("dir")] public string Dir { get; set; } = "";
        [JsonPropertyName("created")] public string Created { get; set; } = "";
        [JsonPropertyName("attach")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string Attach { get; set; }
        [JsonIgnore] public string Scope { get; set; } = "shared";
    }

    internal sealed class DocEntry
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("title")] public string Title { get; set; } = "";
        [JsonPropertyName("source_type")] public string SourceType { get; set; } = "text";
        [JsonPropertyName("source")] public string Source { get; set; } = "";
        [JsonPropertyName("added")] public string Added { get; set; } = "";
        [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
        [JsonPropertyName("chars")] public int Chars { get; set; }
        [JsonPropertyName("chunks")] public int Chunks { get; set; }
        [JsonPropertyName("raw_sha256")] public string RawSha256 { get; set; } = "";
        [JsonPropertyName("ocr")] public bool Ocr { get; set; }
        [JsonPropertyName("file_sha256")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string FileSha256 { get; set; }
        [JsonPropertyName("first_added")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string FirstAdded { get; set; }
        [JsonPropertyName("updated")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string Updated { get; set; }
    }

    internal sealed class ChunkMeta
    {
        [JsonPropertyName("doc_id")] public string DocId { get; set; } = "";
        [JsonPropertyName("heading")] public string Heading { get; set; } = "";
        [JsonPropertyName("breadcrumb")] public string Breadcrumb { get; set; } = "";
        [JsonPropertyName("page")] public int Page { get; set; }
        [JsonPropertyName("chunk_index")] public int ChunkIndex { get; set; }
    }

    internal sealed class RagChunk
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("text")] public string Text { get; set; } = "";
        [JsonPropertyName("embed_text")] public string EmbedText { get; set; } = "";
        [JsonPropertyName("metadata")] public ChunkMeta Metadata { get; set; } = new ChunkMeta();
    }

    internal sealed class SectionCache
    {
        public long ChunksMtimeTicks;
        public List<RagChunk> Chunks = new List<RagChunk>();
        public Dictionary<string, int> IdToIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        public float[] VectorsFlat; // length = Chunks.Count * EmbeddingDim
        public List<Dictionary<string, int>> Bm25Docs;
        public Dictionary<string, double> Bm25Idf;
        public int[] Bm25Lens;
        public double Bm25AvgLen = 1.0;
        public List<string> AsciiVocab;
        public Dictionary<string, int> AsciiDf;
    }

    /// <summary>
    /// Manages shared and personal RAG section folders, registry.json, redactions.json, docs.json,
    /// chunks.jsonl, and fast binary vectors.bin (replacing ChromaDB + DuckDB).
    /// </summary>
    internal sealed class RagStore
    {
        public const string ModelName = "intfloat/multilingual-e5-small";
        public const int MaxChars = 800;
        public const int Overlap = 100;
        /// <summary>Marks a section folder the user deleted while a file in it was still open; removed at the next start.</summary>
        internal const string DeletedMark = "_deleted";

        private static readonly byte[] VecMagic = Encoding.ASCII.GetBytes("RVEC");
        private static readonly Regex PageMarkerRx = new Regex(@"^<!--\s*p\.(\d+)\s*-->$", RegexOptions.Compiled);
        private static readonly Regex HeadingRx = new Regex(@"^(#{1,6})\s+(.*)$", RegexOptions.Compiled);
        private static readonly Regex BlankLineSplitRx = new Regex(@"\n\s*\n", RegexOptions.Compiled);

        internal static readonly JsonSerializerOptions PrettyJson = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
        };

        internal static readonly JsonSerializerOptions CompactJson = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false,
            PropertyNameCaseInsensitive = true,
        };

        public string SharedRoot { get; }
        public string PersonalRoot { get; }
        private readonly Dictionary<string, SectionCache> _cache = new Dictionary<string, SectionCache>(StringComparer.OrdinalIgnoreCase);

        public RagStore(string sharedRoot = null, string personalRoot = null)
        {
            string envShared = Environment.GetEnvironmentVariable("PRAG_SHARED_RAG");
            string envPersonal = Environment.GetEnvironmentVariable("PRAG_PERSONAL_RAG");

            SharedRoot = !string.IsNullOrWhiteSpace(sharedRoot) ? sharedRoot
                : !string.IsNullOrWhiteSpace(envShared) ? envShared
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rag_db");

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            PersonalRoot = !string.IsNullOrWhiteSpace(personalRoot) ? personalRoot
                : !string.IsNullOrWhiteSpace(envPersonal) ? envPersonal
                : Path.Combine(appData, "Skippy", "Skippy", "rag_personal");
        }

        public string RootOf(string scope) => string.Equals(scope, "personal", StringComparison.OrdinalIgnoreCase) ? PersonalRoot : SharedRoot;

        public string DirOf(SectionEntry s)
        {
            return Path.Combine(RootOf(s.Scope), FolderName(s));
        }

        /// <summary>Personal section ids start with "p", shared ones with "s" (or are built in).</summary>
        public static string ScopeOfId(string sid) => sid != null && sid.StartsWith("p", StringComparison.Ordinal) ? "personal" : "shared";

        private static string FolderName(SectionEntry s)
        {
            string name = Path.GetFileName((string.IsNullOrWhiteSpace(s.Dir) ? s.Id : s.Dir).TrimEnd('/', '\\'));
            // The root folder itself, its parent or _trash must never be taken for a section: deleting it would delete everything.
            if (!IsPlainName(name) || name.StartsWith("_", StringComparison.Ordinal)) throw new InvalidDataException("section folder: " + name);
            return name;
        }

        /// <summary>One file or folder name, not a path.</summary>
        internal static bool IsPlainName(string name) =>
            !string.IsNullOrWhiteSpace(name) && name.Trim(' ', '.').Length > 0 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

        /// <summary>One scope's sections; null when there is no registry.json. Throws when it cannot be read.</summary>
        private List<SectionEntry> ReadRegistry(string scope) =>
            RagFiles.Read(Path.Combine(RootOf(scope), "registry.json"), text => ParseRegistry(text, scope));

        internal static List<SectionEntry> ParseRegistry(string text, string scope)
        {
            var list = new List<SectionEntry>();
            using (var doc = JsonDocument.Parse(text))
                foreach (var el in doc.RootElement.GetProperty("sections").EnumerateArray())
                {
                    var se = JsonSerializer.Deserialize<SectionEntry>(el.GetRawText(), PrettyJson);
                    if (string.IsNullOrEmpty(se?.Id)) throw new InvalidDataException("section without id");
                    se.Scope = scope;
                    FolderName(se);   // throws: a list with such an entry is damaged
                    list.Add(se);
                }
            return list;
        }

        public List<SectionEntry> LoadRegistry(string scope) => ReadRegistry(scope) ?? new List<SectionEntry>();

        /// <summary>For changes: a missing registry next to existing section folders is damage, not an empty knowledge base.</summary>
        internal List<SectionEntry> LoadRegistryForEdit(string scope)
        {
            var reg = ReadRegistry(scope);
            if (reg != null) return reg;
            string root = RootOf(scope);
            if (Directory.Exists(root)
                && Directory.GetDirectories(root, (scope == "personal" ? "p" : "s") + "*").Any(d =>
                    File.Exists(Path.Combine(d, "docs.json")) && !File.Exists(Path.Combine(d, DeletedMark))))
                throw RagFiles.Unreadable(Path.Combine(root, "registry.json"));
            return new List<SectionEntry>();
        }

        internal void SaveRegistry(string scope, List<SectionEntry> sections)
        {
            string root = RootOf(scope);
            Directory.CreateDirectory(root);
            var payload = new Dictionary<string, object>();
            if (scope == "personal") payload["note"] = "Personal sections (private to this Windows user)";
            payload["sections"] = sections;
            RagFiles.WriteIndex(Path.Combine(root, "registry.json"), JsonSerializer.Serialize(payload, PrettyJson));
        }

        public SectionEntry FindSection(string sid, List<SectionEntry> reg = null)
        {
            reg = reg ?? LoadRegistry(ScopeOfId(sid));
            var found = reg.FirstOrDefault(s => string.Equals(s.Id, sid, StringComparison.Ordinal));
            if (found == null) throw new KeyNotFoundException($"no section {sid}");
            return found;
        }

        public string SectionDir(string sid) => DirOf(FindSection(sid));

        /// <summary>One scope's 墨消し lists. Throws when they cannot be read, so unmasked text is never returned.</summary>
        public Dictionary<string, List<string>> LoadRedactions(string scope) =>
            RagFiles.Read(Path.Combine(RootOf(scope), "redactions.json"), ParseRedactions)
            ?? new Dictionary<string, List<string>>(StringComparer.Ordinal);

        internal static Dictionary<string, List<string>> ParseRedactions(string text) =>
            JsonSerializer.Deserialize<Dictionary<string, List<string>>>(text, PrettyJson);

        internal void SaveRedactionMap(string scope, Dictionary<string, List<string>> map) =>
            RagFiles.WriteIndex(Path.Combine(RootOf(scope), "redactions.json"), JsonSerializer.Serialize(map, PrettyJson));

        private void SaveRedactions(string sid, List<string> texts)
        {
            string scope = ScopeOfId(sid);
            var map = LoadRedactions(scope);
            if (texts == null)
            {
                if (!map.Remove(sid)) return;
            }
            else
            {
                map[sid] = texts;
            }
            SaveRedactionMap(scope, map);
        }

        /// <param name="piece">False for a whole title or heading; true for a piece of a document (a search hit).</param>
        public static string MaskText(string sid, string text, Dictionary<string, List<string>> redactions, bool piece = true) =>
            redactions != null && redactions.TryGetValue(sid, out var list) && list != null ? RagMask.Apply(text, list, piece) : text ?? "";

        private static List<DocEntry> ReadDocs(string sectionDir) =>
            RagFiles.Read(Path.Combine(sectionDir, "docs.json"), text =>
            {
                using (var doc = JsonDocument.Parse(text))
                {
                    var docs = JsonSerializer.Deserialize<List<DocEntry>>(doc.RootElement.GetProperty("docs").GetRawText(), PrettyJson);
                    foreach (var d in docs)   // the id is a file name in docs\
                        if (!IsPlainName(d?.Id)) throw new InvalidDataException("document id");
                    return docs;
                }
            });

        public List<DocEntry> LoadDocs(string sectionDir) => ReadDocs(sectionDir) ?? new List<DocEntry>();

        /// <summary>For changes: a missing docs.json next to stored text is damage, not an empty section.</summary>
        internal static List<DocEntry> LoadDocsForEdit(string sectionDir)
        {
            var docs = ReadDocs(sectionDir);
            if (docs != null) return docs;
            var chunks = new FileInfo(Path.Combine(sectionDir, "chunks.jsonl"));
            if (chunks.Exists && chunks.Length > 0) throw RagFiles.Unreadable(Path.Combine(sectionDir, "docs.json"));
            return new List<DocEntry>();
        }

        private static void SaveDocs(string sectionDir, List<DocEntry> docs)
        {
            Directory.CreateDirectory(sectionDir);
            RagFiles.WriteIndex(Path.Combine(sectionDir, "docs.json"), JsonSerializer.Serialize(new { docs }, PrettyJson));
        }

        public List<RagChunk> LoadChunksFromDisk(string sectionDir)
        {
            string path = Path.Combine(sectionDir, "chunks.jsonl");
            var list = new List<RagChunk>();
            if (!File.Exists(path)) return list;
            using (var fs = RagFiles.OpenPatiently(path))   // shared: another PC can replace the file meanwhile
            using (var sr = new StreamReader(fs, Encoding.UTF8))
                for (string line = sr.ReadLine(); line != null; line = sr.ReadLine())
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var c = JsonSerializer.Deserialize<RagChunk>(line, CompactJson);
                    if (c != null)
                    {
                        if (c.Metadata == null) c.Metadata = new ChunkMeta();
                        list.Add(c);
                    }
                }
            return list;
        }

        public void WriteChunksToDisk(string sectionDir, List<RagChunk> chunks)
        {
            Directory.CreateDirectory(sectionDir);
            string path = Path.Combine(sectionDir, "chunks.jsonl");
            var sb = new StringBuilder();
            foreach (var c in chunks)
                sb.Append(JsonSerializer.Serialize(c, CompactJson)).Append('\n');
            RagFiles.WriteText(path, sb.ToString());
            _cache.Remove(sectionDir);
        }

        /// <summary>Loads binary vectors.bin and verifies exact alignment with chunk IDs.</summary>
        public static bool TryLoadVectorsBin(string sectionDir, IReadOnlyList<RagChunk> chunks, out float[] flatVectors)
        {
            flatVectors = null;
            string path = Path.Combine(sectionDir, "vectors.bin");
            if (!File.Exists(path)) return false;
            try
            {
                using (var fs = RagFiles.OpenPatiently(path))
                using (var br = new BinaryReader(fs, Encoding.UTF8))
                {
                    byte[] magic = br.ReadBytes(4);
                    if (magic.Length != 4 || !magic.SequenceEqual(VecMagic)) return false;
                    int ver = br.ReadInt32();
                    int dim = br.ReadInt32();
                    int count = br.ReadInt32();
                    string model = br.ReadString();
                    if (ver != 1 || dim != OnnxRagModels.EmbeddingDim || count != chunks.Count || model != ModelName) return false;
                    for (int i = 0; i < count; i++)
                    {
                        string cid = br.ReadString();
                        if (!string.Equals(cid, chunks[i].Id, StringComparison.Ordinal)) return false;
                    }
                    int byteLen = count * dim * sizeof(float);
                    byte[] raw = br.ReadBytes(byteLen);
                    if (raw.Length != byteLen) return false;
                    flatVectors = new float[count * dim];
                    Buffer.BlockCopy(raw, 0, flatVectors, 0, byteLen);
                    return true;
                }
            }
            catch
            {
                flatVectors = null;
                return false;
            }
        }

        public static void SaveVectorsBin(string sectionDir, IReadOnlyList<RagChunk> chunks, float[] flatVectors)
        {
            Directory.CreateDirectory(sectionDir);
            string path = Path.Combine(sectionDir, "vectors.bin");
            string tmp = path + ".tmp";
            using (var fs = File.Create(tmp))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8))
            {
                bw.Write(VecMagic);
                bw.Write(1); // version
                bw.Write(OnnxRagModels.EmbeddingDim);
                bw.Write(chunks.Count);
                bw.Write(ModelName);
                for (int i = 0; i < chunks.Count; i++) bw.Write(chunks[i].Id ?? "");
                int byteLen = chunks.Count * OnnxRagModels.EmbeddingDim * sizeof(float);
                if (byteLen > 0)
                {
                    var raw = new byte[byteLen];
                    Buffer.BlockCopy(flatVectors, 0, raw, 0, byteLen);
                    bw.Write(raw);
                }
            }
            RagFiles.Replace(tmp, path);
        }

        /// <summary>Loads (and caches) chunks, BM25 index, vocabulary, and aligned vectors.bin (auto-migrating if needed).</summary>
        public SectionCache GetOrLoadSection(string sectionDir, OnnxRagModels models)
        {
            string chunksPath = Path.Combine(sectionDir, "chunks.jsonl");
            long mtime = File.Exists(chunksPath) ? File.GetLastWriteTimeUtc(chunksPath).Ticks : 0;
            if (_cache.TryGetValue(sectionDir, out var cached) && cached.ChunksMtimeTicks == mtime)
                return cached;

            var chunks = LoadChunksFromDisk(sectionDir);
            var sc = new SectionCache
            {
                ChunksMtimeTicks = mtime,
                Chunks = chunks,
            };
            for (int i = 0; i < chunks.Count; i++) sc.IdToIndex[chunks[i].Id] = i;

            // Vectors: load vectors.bin or auto-build from chunks.jsonl (seamless migration from ChromaDB!)
            if (chunks.Count == 0)
            {
                sc.VectorsFlat = Array.Empty<float>();
            }
            else if (TryLoadVectorsBin(sectionDir, chunks, out var loaded))
            {
                sc.VectorsFlat = loaded;
            }
            else if (models != null)
            {
                var passTexts = chunks.Select(c => "passage: " + (c.EmbedText ?? c.Text ?? "")).ToList();
                var vecs = models.EmbedBatch(passTexts, batchSize: 16);
                var flat = new float[chunks.Count * OnnxRagModels.EmbeddingDim];
                for (int i = 0; i < chunks.Count; i++)
                    Array.Copy(vecs[i], 0, flat, i * OnnxRagModels.EmbeddingDim, OnnxRagModels.EmbeddingDim);
                sc.VectorsFlat = flat;
                try
                {
                    // Only a cache: skip saving it while another PC is changing the section.
                    using (var l = RagFiles.TryLock(Path.GetDirectoryName(sectionDir), 0))
                        if (l != null && File.GetLastWriteTimeUtc(chunksPath).Ticks == mtime) SaveVectorsBin(sectionDir, chunks, flat);
                }
                catch { }
            }
            else
            {
                sc.VectorsFlat = Array.Empty<float>();
            }

            // Build BM25 + ASCII vocab cache
            RagSearch.BuildBm25AndVocab(sc);
            _cache[sectionDir] = sc;
            return sc;
        }

        private static IEnumerable<string> TextPieces(string p)
        {
            for (int i = 0; i < p.Length; i += MaxChars - Overlap)
            {
                int from = i, to = Math.Min(p.Length, i + MaxChars);
                if (from > 0 && char.IsLowSurrogate(p[from])) from++;          // never half a character
                if (to < p.Length && char.IsLowSurrogate(p[to])) to--;
                yield return p.Substring(from, to - from);
            }
        }

        /// <summary>A long table row by row, each piece with the head of the table: the search reads only the start of a piece.</summary>
        private static IEnumerable<string> TablePieces(string table)
        {
            string[] rows = table.Split('\n');
            int first = rows.Length > 1 && TableRuleRx.IsMatch(rows[1]) ? 2 : 0;
            string head = string.Join("\n", rows.Take(first));
            if (head.Length > MaxChars / 2) head = "";
            string cur = head;
            for (int r = head.Length > 0 ? first : 0; r < rows.Length; r++)
            {
                if (cur.Length > head.Length && cur.Length + rows[r].Length + 1 > MaxChars) { yield return cur; cur = head; }
                if (rows[r].Length > MaxChars)
                {
                    foreach (string part in TextPieces(rows[r])) yield return head.Length > 0 ? head + "\n" + part : part;
                    continue;
                }
                cur = cur.Length > 0 ? cur + "\n" + rows[r] : rows[r];
            }
            if (cur.Length > head.Length) yield return cur;
        }

        private static readonly Regex TableRuleRx = new Regex(@"^\s*\|?[\s:|-]*-[\s:|-]*$", RegexOptions.Compiled);

        /// <summary>The last line of the code block that starts at this line; -1 when none starts here or it is never closed.</summary>
        private static int CodeBlockEnd(string[] lines, int at)
        {
            int Ticks(string s) { int n = 0; while (n < s.Length && s[n] == '`') n++; return n; }
            string first = lines[at].Trim();
            int ticks = Ticks(first);
            if (ticks < 3 || first.IndexOf('`', ticks) >= 0) return -1;
            for (int i = at + 1; i < lines.Length; i++)
            {
                string s = lines[i].Trim();
                if (s.Length >= ticks && Ticks(s) == s.Length) return i;
                if (PageMarkerRx.IsMatch(s)) return -1;
            }
            return -1;
        }

        /// <summary>Splits a document into chunks.</summary>
        public static List<RagChunk> ChunkMarkdown(string md, string docId, string title)
        {
            var chunks = new List<RagChunk>();
            var heads = new List<string>();
            int page = 0;
            var blocks = new List<(List<string> Heads, int Page, string Text)>();
            var cur = new List<string>();

            void Flush()
            {
                if (cur.Count > 0)
                {
                    string joined = string.Join("\n", cur).Trim();
                    blocks.Add((new List<string>(heads), page, joined));
                    cur.Clear();
                }
            }

            string normalized = (md ?? "").Replace("\r\n", "\n").Replace("\r", "\n");
            string[] lines = normalized.Split('\n');
            int codeEnd = -1;   // "# comment" in a code block is no heading
            for (int at = 0; at < lines.Length; at++)
            {
                string line = lines[at];
                if (at > codeEnd) codeEnd = Math.Max(codeEnd, CodeBlockEnd(lines, at));
                if (at <= codeEnd) { cur.Add(line); continue; }
                var pm = PageMarkerRx.Match(line.Trim());
                if (pm.Success)
                {
                    Flush();
                    page = int.Parse(pm.Groups[1].Value, CultureInfo.InvariantCulture);
                    continue;
                }
                var hm = HeadingRx.Match(line);
                if (hm.Success)
                {
                    Flush();
                    int level = hm.Groups[1].Value.Length;
                    while (heads.Count >= level) heads.RemoveAt(heads.Count - 1);
                    heads.Add(hm.Groups[2].Value.Trim());
                    continue;
                }
                cur.Add(line);
            }
            Flush();

            int n = 0;
            foreach (var blk in blocks)
            {
                if (string.IsNullOrWhiteSpace(blk.Text)) continue;
                var paras = BlankLineSplitRx.Split(blk.Text).Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
                var pieces = new List<string>();
                string buf = "";
                foreach (string p in paras)
                {
                    if (p.Length > MaxChars)
                    {
                        if (buf.Length > 0) { pieces.Add(buf); buf = ""; }
                        pieces.AddRange(p.StartsWith("|", StringComparison.Ordinal) ? TablePieces(p) : TextPieces(p));
                        continue;
                    }
                    if (buf.Length > 0 && buf.Length + p.Length + 2 > MaxChars)
                    {
                        pieces.Add(buf);
                        buf = "";
                    }
                    buf = buf.Length > 0 ? (buf + "\n\n" + p) : p;
                }
                if (buf.Length > 0) pieces.Add(buf);

                var crumbParts = new List<string> { title };
                crumbParts.AddRange(blk.Heads);
                string crumb = string.Join(" > ", crumbParts.Where(x => !string.IsNullOrEmpty(x)));
                string heading = string.Join(" > ", blk.Heads);

                foreach (string piece in pieces)
                {
                    chunks.Add(new RagChunk
                    {
                        Id = $"{docId}#{n}",
                        Text = piece,
                        EmbedText = $"{crumb}\n{piece}",
                        Metadata = new ChunkMeta
                        {
                            DocId = docId,
                            Heading = heading,
                            Breadcrumb = crumb,
                            Page = blk.Page,
                            ChunkIndex = n,
                        },
                    });
                    n++;
                }
            }
            return chunks;
        }

        // ---- CRUD & Redaction Ops ----

        public object RunOp(JsonElement req, OnnxRagModels models)
        {
            string op = Str(req, "op");
            Func<object> run;
            string scope = ScopeOfId(Str(req, "section"));
            switch (op)
            {
                case "add_section":
                    scope = string.Equals(Str(req, "scope"), "personal", StringComparison.OrdinalIgnoreCase) ? "personal" : "shared";
                    run = () => OpAddSection(req, scope);
                    break;
                case "rename_section": run = () => OpRenameSection(req); break;
                case "delete_section": run = () => OpDeleteSection(req); break;
                case "add_doc": return OpAddDoc(req, models); // takes the lock itself, after the slow part
                case "rename_doc": run = () => OpRenameDoc(req); break;
                case "delete_doc": run = () => OpDeleteDoc(req, models); break;
                case "redact": run = () => OpRedact(req); break;
                case "unredact": run = () => OpUnredact(req); break;
                default: throw new ArgumentException($"unknown op {op}");
            }
            using (RagFiles.Lock(RootOf(scope))) return run();
        }

        private object OpAddSection(JsonElement req, string scope)
        {
            string title = (Str(req, "title") ?? "").Trim();
            if (string.IsNullOrEmpty(title)) throw new ArgumentException("Section name cannot be empty.");
            var reg = LoadRegistryForEdit(scope);
            string sid = (scope == "personal" ? "p" : "s") + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            // Guarantee uniqueness if two sections are created within the same second
            int suffix = 1;
            string baseSid = sid;
            while (reg.Any(s => string.Equals(s.Id, sid, StringComparison.OrdinalIgnoreCase)) || Directory.Exists(Path.Combine(RootOf(scope), sid)))
                sid = baseSid + "_" + (suffix++);

            string dir = Path.Combine(RootOf(scope), sid), mark = Path.Combine(dir, DeletedMark);
            Directory.CreateDirectory(Path.Combine(dir, "docs"));
            File.WriteAllText(mark, "");   // until the registry names it: a crash in between leaves nothing that looks like a lost section
            SaveDocs(dir, new List<DocEntry>());
            WriteChunksToDisk(dir, new List<RagChunk>());
            SaveVectorsBin(dir, new List<RagChunk>(), Array.Empty<float>());

            reg.Add(new SectionEntry
            {
                Id = sid,
                Title = title,
                Kind = "docs",
                Scope = scope,
                Dir = scope == "shared" ? ("rag_db/" + sid) : sid,
                Created = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
            });
            SaveRegistry(scope, reg);
            try { File.Delete(mark); } catch { }   // a section with a mark that is in the registry is kept
            return new { ok = true, section = sid, scope };
        }

        private object OpRenameSection(JsonElement req)
        {
            var reg = LoadRegistry(ScopeOfId(Str(req, "section")));
            var s = FindSection(Str(req, "section"), reg);
            s.Title = (Str(req, "title") ?? "").Trim();
            SaveRegistry(s.Scope, reg);
            return new { ok = true };
        }

        private object OpDeleteSection(JsonElement req)
        {
            var reg = LoadRegistry(ScopeOfId(Str(req, "section")));
            var s = FindSection(Str(req, "section"), reg);
            if (!string.Equals(s.Kind, "docs", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Built-in sections cannot be deleted.");
            string dir = DirOf(s);
            reg.RemoveAll(x => x.Id == s.Id);
            SaveRegistry(s.Scope, reg);
            // After the registry: a section that is still listed must keep its 墨消し. A leftover list is harmless.
            try { SaveRedactions(s.Id, null); } catch (RagDataException) { }

            return new { ok = true, removed = RemoveSectionFolder(RootOf(s.Scope), dir) };
        }

        /// <summary>Deletes a folder no section uses any more; one that is in use is removed at a later start (false).</summary>
        internal bool RemoveSectionFolder(string root, string dir)
        {
            string full = Path.GetFullPath(dir).TrimEnd('\\'), name = Path.GetFileName(full);
            if (!string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(root).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) || name.StartsWith("_", StringComparison.Ordinal))
                throw new InvalidOperationException("not a section folder: " + dir);
            _cache.Remove(dir);
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                return true;
            }
            catch
            {
                string trash = Path.Combine(root, "_trash");
                try
                {
                    Directory.CreateDirectory(trash);
                    Directory.Move(dir, Path.Combine(trash, Path.GetFileName(dir)));
                }
                catch
                {
                    try { File.WriteAllText(Path.Combine(dir, DeletedMark), ""); } catch { }
                }
                return false;
            }
        }

        private object OpAddDoc(JsonElement req, OnnxRagModels models)
        {
            string sid = Str(req, "section");
            var s = FindSection(sid);
            if (!string.Equals(s.Kind, "docs", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("資料を追加できるのはユーザーのセクションだけです");

            string mdPath = Str(req, "md_path");
            if (string.IsNullOrWhiteSpace(mdPath) || !File.Exists(mdPath))
                throw new FileNotFoundException("Markdown file not found.", mdPath);
            string md = File.ReadAllText(mdPath, Encoding.UTF8).Trim();
            if (string.IsNullOrEmpty(md)) throw new ArgumentException("内容が空です");

            string title = (Str(req, "title") ?? "").Trim();
            if (string.IsNullOrEmpty(title)) title = "無題";

            // Embedding can take minutes, so it runs before the lock. (The vectors do not depend on the document id.)
            var newTexts = ChunkMarkdown(md, "", title).Select(c => "passage: " + c.EmbedText).ToList();
            if (newTexts.Count == 0) throw new ArgumentException("検索用の文章が取り出せませんでした");
            var newVecs = models.EmbedBatch(newTexts, batchSize: 16);

            using (RagFiles.Lock(RootOf(s.Scope)))
                return StoreDoc(req, models, DirOf(FindSection(sid)), md, title, newVecs);
        }

        private object StoreDoc(JsonElement req, OnnxRagModels models, string dir, string md, string title, IReadOnlyList<float[]> newVecs)
        {
            var docs = LoadDocsForEdit(dir);
            string docId = Str(req, "doc");
            if (string.IsNullOrWhiteSpace(docId))
            {
                docId = "d" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
                int suffix = 1;
                string baseId = docId;
                while (docs.Any(d => string.Equals(d.Id, docId, StringComparison.OrdinalIgnoreCase)))
                    docId = baseId + "_" + (suffix++);
            }

            string sha = Sha256Utf8(md);
            // Read before anything is written: a source file that cannot be read must not leave a half-saved document.
            string src = Str(req, "source") ?? "";
            string fileSha = Str(req, "file_sha256") ?? "";
            if (!string.IsNullOrEmpty(src) && !src.StartsWith("http", StringComparison.OrdinalIgnoreCase) && File.Exists(src))
                try { fileSha = Sha256File(src); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            Directory.CreateDirectory(Path.Combine(dir, "docs"));
            RagFiles.WriteText(Path.Combine(dir, "docs", docId + ".md"), md + "\n");

            var newChunks = ChunkMarkdown(md, docId, title);

            // Load existing chunks + vectors (keeping other docs' vectors untouched so we only embed the new doc!)
            var oldChunks = LoadChunksFromDisk(dir);
            float[] oldFlat = null;
            bool hasOldVecs = oldChunks.Count > 0 && TryLoadVectorsBin(dir, oldChunks, out oldFlat);

            var keptChunks = new List<RagChunk>();
            var keptVecIndices = new List<int>();
            for (int i = 0; i < oldChunks.Count; i++)
            {
                if (!string.Equals(oldChunks[i].Metadata?.DocId, docId, StringComparison.Ordinal))
                {
                    keptChunks.Add(oldChunks[i]);
                    keptVecIndices.Add(i);
                }
            }

            int dim = OnnxRagModels.EmbeddingDim;
            var mergedChunks = new List<RagChunk>(keptChunks.Count + newChunks.Count);
            mergedChunks.AddRange(keptChunks);
            mergedChunks.AddRange(newChunks);

            float[] mergedFlat = new float[mergedChunks.Count * dim];
            if (keptChunks.Count > 0)
            {
                if (hasOldVecs)
                {
                    for (int i = 0; i < keptVecIndices.Count; i++)
                        Array.Copy(oldFlat, keptVecIndices[i] * dim, mergedFlat, i * dim, dim);
                }
                else
                {
                    var oldTexts = keptChunks.Select(c => "passage: " + (c.EmbedText ?? c.Text ?? "")).ToList();
                    var rebuilt = models.EmbedBatch(oldTexts, batchSize: 16);
                    for (int i = 0; i < keptChunks.Count; i++)
                        Array.Copy(rebuilt[i], 0, mergedFlat, i * dim, dim);
                }
            }
            for (int i = 0; i < newChunks.Count; i++)
                Array.Copy(newVecs[i], 0, mergedFlat, (keptChunks.Count + i) * dim, dim);

            WriteChunksToDisk(dir, mergedChunks);
            SaveVectorsBin(dir, mergedChunks, mergedFlat);

            string nowIso = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
            var entry = new DocEntry
            {
                Id = docId,
                Title = title,
                SourceType = Str(req, "source_type") ?? "text",
                Source = src,
                Added = nowIso,
                Sha256 = sha,
                Chars = md.Length,
                Chunks = newChunks.Count,
                RawSha256 = Str(req, "raw_sha256") ?? "",
                Ocr = req.TryGetProperty("ocr", out var ocrEl) && ocrEl.ValueKind == JsonValueKind.True,
            };
            if (fileSha.Length > 0) entry.FileSha256 = fileSha;

            var prev = docs.FirstOrDefault(x => x.Id == docId);
            if (prev != null)
            {
                entry.FirstAdded = !string.IsNullOrEmpty(prev.FirstAdded) ? prev.FirstAdded : prev.Added;
                entry.Updated = entry.Added;
            }
            docs.RemoveAll(x => x.Id == docId);
            docs.Add(entry);
            SaveDocs(dir, docs);
            _cache.Remove(dir);

            return new { ok = true, doc = docId, chunks = newChunks.Count };
        }

        private object OpRenameDoc(JsonElement req)
        {
            string dir = SectionDir(Str(req, "section"));
            string docId = Str(req, "doc");
            string title = (Str(req, "title") ?? "").Trim();
            var docs = LoadDocsForEdit(dir);
            foreach (var d in docs)
                if (d.Id == docId) d.Title = title;
            // The title is part of what the search looks at. (The vectors stay: they stand for the text, and making them again takes minutes.)
            var chunks = LoadChunksFromDisk(dir);
            foreach (var c in chunks.Where(c => c.Metadata.DocId == docId))
            {
                c.Metadata.Breadcrumb = string.Join(" > ", new[] { title, c.Metadata.Heading }.Where(x => !string.IsNullOrEmpty(x)));
                c.EmbedText = $"{c.Metadata.Breadcrumb}\n{c.Text}";
            }
            if (chunks.Count > 0) WriteChunksToDisk(dir, chunks);
            SaveDocs(dir, docs);
            return new { ok = true };
        }

        private object OpDeleteDoc(JsonElement req, OnnxRagModels models)
        {
            string dir = SectionDir(Str(req, "section"));
            string docId = Str(req, "doc");
            var docs = LoadDocsForEdit(dir); // before any change, so a damaged list stops the delete
            var oldChunks = LoadChunksFromDisk(dir);
            float[] oldFlat = null;
            bool hasOldVecs = oldChunks.Count > 0 && TryLoadVectorsBin(dir, oldChunks, out oldFlat);

            var kept = new List<RagChunk>();
            var keptIdx = new List<int>();
            for (int i = 0; i < oldChunks.Count; i++)
            {
                if (!string.Equals(oldChunks[i].Metadata?.DocId, docId, StringComparison.Ordinal))
                {
                    kept.Add(oldChunks[i]);
                    keptIdx.Add(i);
                }
            }
            WriteChunksToDisk(dir, kept);
            if (kept.Count == 0)
            {
                SaveVectorsBin(dir, kept, Array.Empty<float>());
            }
            else if (hasOldVecs)
            {
                int dim = OnnxRagModels.EmbeddingDim;
                var newFlat = new float[kept.Count * dim];
                for (int i = 0; i < keptIdx.Count; i++)
                    Array.Copy(oldFlat, keptIdx[i] * dim, newFlat, i * dim, dim);
                SaveVectorsBin(dir, kept, newFlat);
            }
            else if (models != null)
            {
                var vecs = models.EmbedBatch(kept.Select(c => "passage: " + (c.EmbedText ?? c.Text ?? "")).ToList());
                int dim = OnnxRagModels.EmbeddingDim;
                var newFlat = new float[kept.Count * dim];
                for (int i = 0; i < kept.Count; i++) Array.Copy(vecs[i], 0, newFlat, i * dim, dim);
                SaveVectorsBin(dir, kept, newFlat);
            }

            docs.RemoveAll(x => x.Id == docId);
            SaveDocs(dir, docs);
            string mdFile = Path.Combine(dir, "docs", docId + ".md");
            try { if (File.Exists(mdFile)) File.Delete(mdFile); } catch { }
            _cache.Remove(dir);
            return new { ok = true };
        }

        private object OpRedact(JsonElement req)
        {
            string sid = Str(req, "section");
            string text = (Str(req, "text") ?? "").Trim();
            if (text.Length < 2) throw new ArgumentException("墨消しする文字列を2文字以上選んでください");
            var red = LoadRedactions(ScopeOfId(sid));
            var list = red.TryGetValue(sid, out var existing) ? new List<string>(existing) : new List<string>();
            if (!list.Contains(text)) list.Add(text);
            SaveRedactions(sid, list);
            return new { ok = true, count = list.Count };
        }

        private object OpUnredact(JsonElement req)
        {
            string sid = Str(req, "section");
            var drop = new HashSet<string>(StringComparer.Ordinal);
            if (req.TryGetProperty("texts", out var arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (var el in arr.EnumerateArray())
                    if (el.ValueKind == JsonValueKind.String) drop.Add(el.GetString());
            var red = LoadRedactions(ScopeOfId(sid));
            var kept = (red.TryGetValue(sid, out var existing) ? existing : new List<string>()).Where(s => !drop.Contains(s)).ToList();
            SaveRedactions(sid, kept);
            return new { ok = true };
        }

        /// <summary>PDFs from the web while they are imported: the user's own temporary folder.</summary>
        public static string DownloadDir => Path.Combine(Path.GetTempPath(), "SkippyRag", "downloads");

        /// <summary>
        /// At start: removes only what the user already deleted (_trash and folders marked _deleted) and old PDF downloads.
        /// Section folders that are merely missing from registry.json are kept: the registry may be the damaged part.
        /// </summary>
        public void CleanTrash()
        {
            try
            {
                // The shared folder was used before; a recent file there may belong to an import on another PC.
                foreach (string dl in new[] { DownloadDir, Path.Combine(SharedRoot, "_downloads") })
                    if (Directory.Exists(dl))
                        foreach (string f in Directory.GetFiles(dl))
                            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > TimeSpan.FromDays(1))
                                try { File.Delete(f); } catch { }
            }
            catch { }

            foreach (string scope in new[] { "shared", "personal" })
            {
                string root = RootOf(scope);
                try
                {
                    if (!Directory.Exists(root)) continue;
                    using (var l = RagFiles.TryLock(root, 2000))
                    {
                        if (l == null) continue;
                        string trash = Path.Combine(root, "_trash");
                        try { if (Directory.Exists(trash)) Directory.Delete(trash, recursive: true); } catch { }

                        var marked = Directory.GetDirectories(root).Where(d => File.Exists(Path.Combine(d, DeletedMark))).ToList();
                        if (marked.Count == 0) continue;
                        var reg = ReadRegistry(scope);
                        if (reg == null) continue;
                        var known = new HashSet<string>(reg.Select(FolderName), StringComparer.OrdinalIgnoreCase);
                        foreach (string dir in marked)
                            if (!known.Contains(Path.GetFileName(dir)))
                                RemoveMarked(dir);
                    }
                }
                catch (Exception ex) { Console.Error.WriteLine($"[RagServer] Cleanup skipped ({scope}): {ex.Message}"); }
            }
        }

        /// <summary>Deletes a marked folder; the mark goes last, so a file that is still open is retried at the next start.</summary>
        private static void RemoveMarked(string dir)
        {
            try
            {
                string mark = Path.Combine(dir, DeletedMark);
                foreach (string d in Directory.GetDirectories(dir)) Directory.Delete(d, recursive: true);
                foreach (string f in Directory.GetFiles(dir))
                    if (!string.Equals(f, mark, StringComparison.OrdinalIgnoreCase)) File.Delete(f);
                File.Delete(mark);
                Directory.Delete(dir);
            }
            catch { }
        }

        internal static string Str(JsonElement obj, string prop) =>
            obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
                ? el.GetString() : null;

        internal static string Sha256Utf8(string text)
        {
            using (var sha = SHA256.Create())
                return ToHex(sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? "")));
        }

        internal static string Sha256Bytes(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return ToHex(sha.ComputeHash(bytes ?? Array.Empty<byte>()));
        }

        internal static string Sha256File(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = RagFiles.OpenShared(path))
                return ToHex(sha.ComputeHash(fs));
        }

        private static string ToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++) sb.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }
}
