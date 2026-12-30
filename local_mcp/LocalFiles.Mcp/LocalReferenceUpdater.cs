using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LocalFiles.Mcp
{
    /// <summary>
    /// Optional step after a move or rename: rewrite what still points at the old paths (code/config files, app
    /// configs, shortcuts, Skippy settings). Every changed file, shortcut and registry value is backed up first
    /// and recorded in a per-operation manifest; undoing the move restores them (only where nothing was edited
    /// since). UI-only, like execute_plan / undo_operation. Python venvs are reported, never rewritten.
    /// </summary>
    public sealed class LocalReferenceUpdater
    {
        private readonly LocalPathGuard _guard;
        private readonly LocalAnalysisService _analysis;
        private readonly LocalOperationExecutor _executor;
        private readonly string _backupRoot;

        public LocalReferenceUpdater(LocalPathGuard guard, LocalAnalysisService analysis, LocalOperationExecutor executor, string backupRoot = null)
        {
            _guard = guard;
            _analysis = analysis;
            _executor = executor;
            _backupRoot = backupRoot ?? Path.Combine(LocalMcpConfig.DefaultDataRoot, "ref_backups");
        }

        public sealed class Record
        {
            public string Kind { get; set; }
            public string Location { get; set; }          // where it is now (after the move)
            public string OriginalLocation { get; set; }  // where it was (differs only for files inside the moved folder)
            public string Backup { get; set; }
            public string RegistryValue { get; set; }
            public string OldValue { get; set; }
            public string NewValue { get; set; }
            public string NewHash { get; set; }
            public int Replacements { get; set; }
            /// <summary>Points at the old paths again. False after a partial Undo when some of its paths are still at the new place.</summary>
            public bool Restored { get; set; }
        }

        public sealed class Manifest
        {
            public string OpId { get; set; }
            public string CreatedUtc { get; set; }
            public bool Restored { get; set; }
            public List<Record> Records { get; set; } = new List<Record>();
        }

        public sealed class Result
        {
            public bool Ok { get; set; }
            public int Updated { get; set; }
            public int Replacements { get; set; }
            public List<string> Skipped { get; set; } = new List<string>();
            public List<string> Errors { get; set; } = new List<string>();
            public List<string> UpdatedLocations { get; set; } = new List<string>();
            public bool Partial { get; set; }
            public string Summary { get; set; }
        }

        private string ManifestPath(string opId) => Path.Combine(_backupRoot, SafeName(opId), "manifest.json");
        private static string SafeName(string s) => new string((s ?? "").Where(c => char.IsLetterOrDigit(c) || c == '_' || c == '-').ToArray());

        public bool HasActiveManifest(string opId)
        {
            var m = LoadManifest(opId);
            return m != null && !m.Restored && (m.Records?.Count ?? 0) > 0;   // F17: an empty manifest does not block a retry
        }

        /// <summary>Null when this operation changed no references. Throws when the record exists but cannot be read: taken as
        /// "nothing changed", a second update would write its backups over the originals, and Undo would leave the new paths.</summary>
        private Manifest LoadManifest(string opId)
        {
            string p = ManifestPath(opId);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    return File.Exists(p) ? JsonSerializer.Deserialize<Manifest>(File.ReadAllText(p, Encoding.UTF8)) ?? throw new JsonException() : null;
                }
                catch (IOException) when (attempt < 4) { System.Threading.Thread.Sleep(150); }   // held by a virus scanner for a moment
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
                {
                    throw new InvalidDataException(L.F("参照の変更記録を読み込めないため、中止しました: {0}", p), ex);
                }
            }
        }

        private void SaveManifest(Manifest m)
        {
            string p = ManifestPath(m.OpId);
            Directory.CreateDirectory(Path.GetDirectoryName(p));
            byte[] bytes = new UTF8Encoding(false).GetBytes(JsonSerializer.Serialize(m, new JsonSerializerOptions { WriteIndented = true }));
            if (File.Exists(p)) { WriteAtomic(p, bytes); return; }   // a crash while writing must not lose what is needed for Undo
            File.WriteAllBytes(p + ".new", bytes);
            File.Move(p + ".new", p);
        }

        public bool HasReferencesToRestore(string opId)
        {
            try { return HasActiveManifest(opId); }
            catch (InvalidDataException) { return true; }   // RestoreReferences says what is wrong
        }

        /// <summary>Items whose file really is at the new place now.</summary>
        private static bool Moved(LocalAuditItem i) => i.Phase != "reverted" && i.Phase != "failed" && i.Phase != "intent" && !i.SourceRetained && !i.Generated;

        private static List<(string Old, string New)> PathMap(IEnumerable<LocalAuditItem> items) =>
            items.Where(i => !string.IsNullOrEmpty(i.Source) && !string.IsNullOrEmpty(i.Destination))
                .Select(i => (Old: i.Source.TrimEnd('\\'), New: i.Destination.TrimEnd('\\')))
                .Where(p => !string.Equals(p.Old, p.New, StringComparison.OrdinalIgnoreCase))
                .GroupBy(p => p.Old, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
                .OrderByDescending(p => p.Old.Length).ToList();

        // ---------------- Update ----------------

        public Result UpdateReferences(string opId, System.Threading.CancellationToken ct = default)
        {
            var res = new Result();
            if (string.IsNullOrWhiteSpace(SafeName(opId))) { res.Summary = L.T("op_id がありません。"); return res; }
            var entry = _executor.FindAuditEntry(opId);
            if (entry == null) { res.Summary = L.F("操作 {0} が見つかりません。", opId); return res; }
            if (entry.Undone || entry.State != "completed") { res.Summary = L.T("完了済み（未取り消し）の移動・名前変更だけが対象です。"); return res; }
            if (entry.OperationType != "move" && entry.OperationType != "rename") { res.Summary = L.T("移動・名前変更の操作だけが対象です。"); return res; }
            try
            {
                if (HasActiveManifest(opId)) { res.Summary = L.T("この操作の参照は既に更新済みです。"); return res; }
            }
            catch (InvalidDataException ex) { res.Summary = ex.Message; res.Errors.Add(ex.Message); return res; }

            var map = PathMap(entry.Items.Where(Moved));   // a file that could not be moved keeps its links
            if (map.Count == 0) { res.Summary = L.T("対象のパスがありません。"); return res; }

            // Find references again now (the plan's list may be stale): a plan built from the old paths.
            var plan = new LocalPlan { OperationType = "move" };
            foreach (var p in map) plan.Items.Add(new LocalPlanItem { Source = p.Old, Destination = p.New, Status = "ok" });
            // 8.5 / M19: Stop works while references are searched; once files are being rewritten it runs to the end
            // (each rewrite is backed up in the manifest, and a half-done set would be harder to undo).
            ct.ThrowIfCancellationRequested();
            _analysis.AddMoveImpact(plan, ct);
            ct.ThrowIfCancellationRequested();
            res.Partial = plan.ImpactPartial;
            // C9: the folders have already moved, so AddMoveImpact (old paths) cannot see venvs inside them.
            // Look in the new locations: a venv stores absolute paths and must be recreated.
            var venvSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in map)
                foreach (string cfg in FindVenvConfigs(p.New, 3))
                    if (venvSeen.Add(cfg))
                        res.Skipped.Add(L.F("{0}: Python venv は書き換えできません（作り直してください） / recreate the venv", Path.GetDirectoryName(cfg)));

            ct.ThrowIfCancellationRequested();
            var manifest = new Manifest { OpId = opId, CreatedUtc = DateTime.UtcNow.ToString("o") };
            string backupDir = Path.GetDirectoryName(ManifestPath(opId));
            Directory.CreateDirectory(backupDir);
            int n = 0;

            foreach (var group in plan.Impact.GroupBy(r => r.Kind + "|" + r.Location, StringComparer.OrdinalIgnoreCase))
            {
                var r = group.First();
                try
                {
                    if (r.Kind == "venv")
                    {
                        res.Skipped.Add(L.F("{0}: Python venv は書き換えできません（作り直してください） / recreate the venv", MapPath(r.Location, map)));
                        continue;
                    }
                    if (r.Kind == "app_setting")
                    {
                        var rec = UpdateRegistry(r.Location, map);
                        if (rec != null) { manifest.Records.Add(rec); res.UpdatedLocations.Add(r.Location); res.Replacements += rec.Replacements; }
                        continue;
                    }
                    string original = r.Location;
                    string current = File.Exists(original) ? original : MapPath(original, map);
                    if (!File.Exists(current)) { res.Skipped.Add(L.F("{0}: 見つかりません", current)); continue; }
                    if (_guard.IsPrivatePath(current)) continue;
                    string backup = Path.Combine(backupDir, (n++).ToString("D4") + "_" + Path.GetFileName(current));
                    Record rec2 = r.Kind == "shortcut" || r.Kind == "startup_shortcut"
                        ? UpdateShortcut(current, backup, map)
                        : UpdateTextFile(current, backup, map);
                    if (rec2 == null) { res.Skipped.Add(L.F("{0}: 変更なし", current)); continue; }
                    rec2.Kind = r.Kind;
                    // C9: references are found after the move, so `original` is already the new path for files inside a
                    // moved folder. Undo moves them back: record where the file lived before the move.
                    rec2.OriginalLocation = ReverseMapPath(current, map);
                    manifest.Records.Add(rec2);
                    res.UpdatedLocations.Add(current);
                    res.Replacements += rec2.Replacements;
                }
                catch (Exception ex)
                {
                    res.Errors.Add($"{r.Location}: {ex.Message}");
                }
                if (manifest.Records.Count > 0) SaveManifest(manifest); // keep the manifest current (F17: never an empty one)
            }

            if (manifest.Records.Count > 0) SaveManifest(manifest);   // F17
            res.Updated = manifest.Records.Count;
            res.Ok = res.Errors.Count == 0;
            res.Summary = L.F("参照を {0} 件更新しました（置換 {1} 箇所）。", res.Updated, res.Replacements) +
                (res.Skipped.Count > 0 ? L.F(" スキップ {0} 件。", res.Skipped.Count) : "") +
                (res.Errors.Count > 0 ? L.F(" 失敗 {0} 件。", res.Errors.Count) : "") +
                (res.Partial ? L.T(" ⓘ 参照チェックは一部のみです。") : "") +
                L.T(" 「元に戻す」で移動と一緒に元に戻ります。");
            return res;
        }

        /// <summary>C9: New -> Old (longest new path first), the inverse of <see cref="MapPath"/>.</summary>
        /// <summary>C9: pyvenv.cfg files at most <paramref name="depth"/> folder levels below <paramref name="root"/>.</summary>
        private static IEnumerable<string> FindVenvConfigs(string root, int depth)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) yield break;
            string cfg = Path.Combine(root, "pyvenv.cfg");
            if (File.Exists(cfg)) { yield return cfg; yield break; }
            if (depth <= 0) yield break;
            string[] subs;
            try { subs = Directory.GetDirectories(root); } catch { yield break; }
            foreach (string s in subs)
            {
                try { if ((File.GetAttributes(s) & FileAttributes.ReparsePoint) != 0) continue; } catch { continue; }
                foreach (string c in FindVenvConfigs(s, depth - 1)) yield return c;
            }
        }

        internal static string ReverseMapPath(string path, List<(string Old, string New)> map)
        {
            foreach (var (o, nw) in map.OrderByDescending(m => m.New.Length))
            {
                if (string.Equals(path, nw, StringComparison.OrdinalIgnoreCase)) return o;
                if (path.StartsWith(nw + "\\", StringComparison.OrdinalIgnoreCase)) return o + path.Substring(nw.Length);
            }
            return path;
        }

        internal static string MapPath(string path, List<(string Old, string New)> map)
        {
            foreach (var (o, nw) in map)
            {
                if (string.Equals(path, o, StringComparison.OrdinalIgnoreCase)) return nw;
                if (path.StartsWith(o + "\\", StringComparison.OrdinalIgnoreCase)) return nw + path.Substring(o.Length);
            }
            return path;
        }

        private static bool IsBoundary(string text, int end) => end >= text.Length || "\\/\"' \r\n\t;,)<|>]}".IndexOf(text[end]) >= 0;

        /// <summary>"D:\a" is not a path inside "MYD:\a".</summary>
        private static bool StartsPath(string text, int at) => at == 0 || !(char.IsLetterOrDigit(text[at - 1]) && text[at - 1] < 128);

        /// <summary>Replaces each old path (\, / and escaped \\ spellings) with the new one in the same spelling.</summary>
        internal static string ReplacePaths(string text, List<(string Old, string New)> map, out int count)
        {
            // H9: one pass over the original text. Replacing map entries one after another rewrote earlier
            // results again (A->B then B->A for a swap, or A->B->C for a chain).
            var forms = new List<(string From, string To)>();
            foreach (var (o, nw) in map)
                foreach (var f in new[] { (o, nw), (o.Replace('\\', '/'), nw.Replace('\\', '/')), (o.Replace("\\", "\\\\"), nw.Replace("\\", "\\\\")) })
                    if (!string.IsNullOrEmpty(f.Item1) && !forms.Any(x => string.Equals(x.From, f.Item1, StringComparison.OrdinalIgnoreCase)))
                        forms.Add(f);
            forms = forms.OrderByDescending(f => f.From.Length).ToList();   // longest first wins at the same position

            count = 0;
            var next = new int[forms.Count];
            for (int k = 0; k < forms.Count; k++) next[k] = -2;            // -2: not searched yet
            var sb = new StringBuilder();
            int pos = 0;
            while (pos < text.Length)
            {
                int bestIdx = -1, bestK = -1;
                for (int k = 0; k < forms.Count; k++)
                {
                    if (next[k] == -1) continue;                            // no more occurrences
                    if (next[k] < pos)
                    {
                        int s = pos;
                        int i;
                        while ((i = text.IndexOf(forms[k].From, s, StringComparison.OrdinalIgnoreCase)) >= 0 && !(IsBoundary(text, i + forms[k].From.Length) && StartsPath(text, i)))
                            s = i + 1;
                        next[k] = i;
                        if (i < 0) continue;
                    }
                    if (bestIdx < 0 || next[k] < bestIdx) { bestIdx = next[k]; bestK = k; }
                }
                if (bestIdx < 0) break;
                sb.Append(text, pos, bestIdx - pos).Append(forms[bestK].To);
                pos = bestIdx + forms[bestK].From.Length;
                count++;
            }
            if (count == 0) return text;
            sb.Append(text, pos, text.Length - pos);
            return sb.ToString();
        }

        private static Encoding DetectEncoding(byte[] b, out int bomLen)
        {
            bomLen = 0;
            // H9: UTF-32 BOMs first (FF FE 00 00 also starts like UTF-16 LE).
            if (b.Length >= 4 && b[0] == 0xFF && b[1] == 0xFE && b[2] == 0 && b[3] == 0) { bomLen = 4; return new UTF32Encoding(false, true); }
            if (b.Length >= 4 && b[0] == 0 && b[1] == 0 && b[2] == 0xFE && b[3] == 0xFF) { bomLen = 4; return new UTF32Encoding(true, true); }
            if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) { bomLen = 3; return new UTF8Encoding(true); }
            if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) { bomLen = 2; return new UnicodeEncoding(false, true); }
            if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) { bomLen = 2; return new UnicodeEncoding(true, true); }
            try { new UTF8Encoding(false, true).GetString(b); return new UTF8Encoding(false); }
            catch (DecoderFallbackException) { return Encoding.GetEncoding(Encoding.Default.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback); }
        }

        private Record UpdateTextFile(string path, string backup, List<(string Old, string New)> map)
        {
            if (new FileInfo(path).Length > 2 * 1024 * 1024) return null;   // H9: check the size before reading
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length > 2 * 1024 * 1024) return null;
            byte[] outBytes = RewriteText(bytes, map, out int count);
            if (outBytes == null) return null;
            File.Copy(path, backup, true);
            WriteAtomic(path, outBytes);
            return new Record { Location = path, Backup = backup, NewHash = Hash(path), Replacements = count };
        }

        /// <summary>The same file content with the paths replaced; null when there is nothing to replace or the text cannot be rewritten safely.</summary>
        private static byte[] RewriteText(byte[] bytes, List<(string Old, string New)> map, out int count)
        {
            count = 0;
            var enc = DetectEncoding(bytes, out int bom);
            string text;
            try { text = enc.GetString(bytes, bom, bytes.Length - bom); } catch (DecoderFallbackException) { return null; }
            if (text.IndexOf('\0') >= 0) return null;   // a binary file, or UTF-16 without a mark at its start
            // H9: only rewrite files whose text decodes and re-encodes to the exact same bytes; binary or
            // mis-detected (e.g. CP932 read as another code page) files would otherwise be corrupted.
            if (!enc.GetBytes(text).SequenceEqual(bytes.Skip(bom))) return null;
            string updated = ReplacePaths(text, map, out count);
            if (count == 0) return null;
            byte[] body;
            try { body = enc.GetBytes(updated); }
            catch (EncoderFallbackException) { throw new InvalidOperationException(L.T("新しいパスの文字を、このファイルの文字コードでは書けないため変更していません")); }
            return bom > 0 ? enc.GetPreamble().Take(bom).Concat(body).ToArray() : body;
        }

        private static void WriteAtomic(string path, byte[] bytes)
        {
            string tmp = path + ".lfmtmp";
            try
            {
                File.WriteAllBytes(tmp, bytes);
                File.Replace(tmp, path, null, true);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } // H9: no orphaned .lfmtmp
                throw;
            }
        }

        internal Record UpdateShortcut(string path, string backup, List<(string Old, string New)> map)
        {
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            if (t == null) throw new InvalidOperationException(L.T("WScript.Shell を利用できません"));
            object shell = Activator.CreateInstance(t), lnk = null;
            try
            {
                lnk = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
                Type lt = lnk.GetType();
                int total = 0;
                var changes = new List<(string Prop, string Value)>();
                foreach (string prop in new[] { "TargetPath", "Arguments", "WorkingDirectory", "IconLocation" })
                {
                    string v = lt.InvokeMember(prop, BindingFlags.GetProperty, null, lnk, null) as string;
                    if (string.IsNullOrEmpty(v)) continue;
                    string nv = prop == "IconLocation" || prop == "Arguments" ? ReplacePaths(v, map, out int c) : MapWholeOrReplace(v, map, out c);
                    if (c > 0) { changes.Add((prop, nv)); total += c; }
                }
                if (total == 0) return null;
                File.Copy(path, backup, true);
                foreach (var (prop, value) in changes) lt.InvokeMember(prop, BindingFlags.SetProperty, null, lnk, new object[] { value });
                lt.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
                return new Record { Location = path, Backup = backup, NewHash = Hash(path), Replacements = total };
            }
            finally
            {
                if (lnk != null) System.Runtime.InteropServices.Marshal.ReleaseComObject(lnk);
                System.Runtime.InteropServices.Marshal.ReleaseComObject(shell);
            }
        }

        private static string MapWholeOrReplace(string v, List<(string Old, string New)> map, out int count)
        {
            string mapped = MapPath(v.TrimEnd('\\'), map);
            if (!string.Equals(mapped, v.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) { count = 1; return mapped; }
            return ReplacePaths(v, map, out count);
        }

        private const string SkippyKey = @"Software\Skippy\Skippy";

        private Record UpdateRegistry(string location, List<(string Old, string New)> map)
        {
            string name = location.Substring(location.LastIndexOf('\\') + 1);
            using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(SkippyKey, writable: true))
            {
                if (!(k?.GetValue(name) is string old)) return null;
                string nv = ReplacePaths(old, map, out int c);
                if (c == 0) return null;
                k.SetValue(name, nv, Microsoft.Win32.RegistryValueKind.String);
                return new Record { Kind = "app_setting", Location = location, RegistryValue = name, OldValue = old, NewValue = nv, Replacements = c };
            }
        }

        private static string Hash(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
        }

        // ---------------- Restore (on undo) ----------------

        /// <summary>Puts back the references this operation changed, unless they were edited since. Safe to call when nothing was
        /// updated. B4: after a partly failed or stopped Undo, paths of items that are still at the new place stay as they are;
        /// they follow when the Undo is repeated.</summary>
        public Result RestoreReferences(string opId)
        {
            var res = new Result { Ok = true };
            Manifest m;
            try { m = LoadManifest(opId); }
            catch (InvalidDataException ex) { res.Ok = false; res.Summary = ex.Message; res.Errors.Add(ex.Message); return res; }
            if (m == null || m.Restored) return res;
            var entry = _executor.FindAuditEntry(opId);
            // Not back yet: everything the Undo did not mark. (SourceRetained: the original never left its place.)
            var stillMoved = entry == null || entry.Undone
                ? new List<(string Old, string New)>()
                : PathMap(entry.Items.Where(Moved));
            int waiting = 0;
            foreach (var rec in m.Records.Where(r => !r.Restored))
            {
                try
                {
                    if (rec.Kind == "app_setting")
                    {
                        string value = stillMoved.Count > 0 ? ReplacePaths(rec.OldValue, stillMoved, out _) : rec.OldValue;
                        if (value == rec.NewValue && value != rec.OldValue) { waiting++; continue; }   // nothing of it is back
                        using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(SkippyKey, writable: true))
                        {
                            if (k?.GetValue(rec.RegistryValue) is string cur && cur == rec.NewValue)
                            {
                                k.SetValue(rec.RegistryValue, value, Microsoft.Win32.RegistryValueKind.String);
                                res.Updated++;
                                rec.NewValue = value;
                                rec.Restored = value == rec.OldValue;
                                if (!rec.Restored) waiting++;
                            }
                            else res.Skipped.Add(L.F("{0}: 変更されているため戻しません", rec.Location));
                        }
                        continue;
                    }
                    // After the move is undone, files that were inside the moved folder are back at their original place.
                    string target = new[] { rec.Location, rec.OriginalLocation }
                        .FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p) && Hash(p) == rec.NewHash);
                    if (target == null) { res.Skipped.Add(L.F("{0}: 更新後に編集されたか見つからないため戻しません", rec.OriginalLocation ?? rec.Location)); continue; }
                    byte[] original = File.ReadAllBytes(rec.Backup);
                    if (stillMoved.Count > 0 && (rec.Kind == "shortcut" || rec.Kind == "startup_shortcut"))
                    {
                        // A shortcut has one target: it goes back only when that target is back.
                        if (ShortcutUses(rec.Backup, stillMoved)) { waiting++; continue; }
                    }
                    else if (stillMoved.Count > 0 && RewriteText(original, stillMoved, out _) is byte[] mixed)
                    {
                        waiting++;
                        if (mixed.SequenceEqual(File.ReadAllBytes(target))) continue;   // nothing of it is back
                        WriteAtomic(target, mixed);
                        rec.NewHash = Hash(target);
                        res.Updated++;
                        res.UpdatedLocations.Add(target);
                        continue;
                    }
                    WriteAtomic(target, original);
                    rec.Restored = true;
                    res.Updated++;
                    res.UpdatedLocations.Add(target);
                }
                catch (Exception ex)
                {
                    res.Ok = false;
                    res.Errors.Add($"{rec.Location}: {ex.Message}");
                }
            }
            // H9: only a complete restore closes the manifest; after a failure the user can retry.
            if (res.Ok && stillMoved.Count == 0) m.Restored = true;
            SaveManifest(m);
            res.Summary = L.F("参照を {0} 件元に戻しました。", res.Updated) +
                (res.Skipped.Count > 0 ? L.F("（{0} 件は編集済みのため据え置き）", res.Skipped.Count) : "") +
                (waiting > 0 ? L.F("（{0} 件は、まだ戻っていないファイルを指しているため新しい場所のままです）", waiting) : "");
            return res;
        }

        /// <summary>True when the shortcut points at (or into) one of the old paths. Read from the backup, so nothing is changed.</summary>
        private bool ShortcutUses(string backup, List<(string Old, string New)> map)
        {
            string probe = Path.Combine(Path.GetTempPath(), "skippy_" + Guid.NewGuid().ToString("N") + ".lnk");
            try
            {
                File.Copy(backup, probe, true);
                return UpdateShortcut(probe, probe + ".bak", map) != null;
            }
            finally
            {
                foreach (string p in new[] { probe, probe + ".bak" }) try { if (File.Exists(p)) File.Delete(p); } catch { }
            }
        }
    }
}
