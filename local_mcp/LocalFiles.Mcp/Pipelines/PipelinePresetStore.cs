using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace LocalFiles.Mcp
{
    /// <summary>Built-in presets (pipeline guide v3 §3.2, Phase 1 set) plus user presets in pipelines.json (saved from the UI).</summary>
    public sealed class PipelinePresetStore
    {
        private readonly string _userFile;

        public PipelinePresetStore(string userFile = null)
        {
            _userFile = userFile ?? Path.Combine(LocalMcpConfig.DefaultDataRoot, "pipelines.json");
        }

        public static List<PipelineSpec> BuiltIns() => new List<PipelineSpec>
        {
            new PipelineSpec
            {
                Name = "photos_clean",
                Description = L.T("重複を除いた高解像度の横長写真（サムネイル・アイコン・スクリーンショットを除く）"),
                Source = new PipelineSource { Types = new List<string> { "JPG", "JPEG", "PNG", "HEIC", "WEBP", "TIF", "TIFF" } },
                Stages = new List<PipelineStage>
                {
                    new PipelineStage { Name = "min_size", Label = L.T("150 KB 以上"), MinSizeBytes = 150 * 1024 },
                    new PipelineStage { Name = "high_res_landscape", Label = L.T("横長・幅 1200 px 以上"), ImageMinWidthPx = 1200, ImageOrientation = "landscape" },
                },
            },
            new PipelineSpec
            {
                Name = "dedup_and_batch_any",
                Description = L.T("すべての種類: 完全に同じファイルを除き（SHA-256）、バッチ分けと一覧 CSV に使う"),
                MetadataOnly = true,
                Source = new PipelineSource(),
                Stages = new List<PipelineStage>(),
            },
        };

        public List<(PipelineSpec Spec, bool BuiltIn)> All()
        {
            var list = BuiltIns().Select(s => (s, true)).ToList();
            foreach (var u in LoadUser())
                if (!list.Any(x => string.Equals(x.Item1.Name, u.Name, StringComparison.OrdinalIgnoreCase)))
                    list.Add((u, false));
            return list;
        }

        public PipelineSpec Get(string name) =>
            All().Select(x => x.Spec).FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

        private List<PipelineSpec> LoadUser()
        {
            try { return ReadUser(); }
            catch { return new List<PipelineSpec>(); }
        }

        private List<PipelineSpec> ReadUser() => !File.Exists(_userFile) ? new List<PipelineSpec>()
            : (JsonSerializer.Deserialize<List<PipelineSpec>>(File.ReadAllText(_userFile)) ?? new List<PipelineSpec>()).Where(s => s != null).ToList();

        /// <summary>UI-only (never an LLM tool): adds or replaces a user preset. Built-in names are refused.</summary>
        public void SaveUser(PipelineSpec spec)
        {
            if (spec == null || string.IsNullOrWhiteSpace(spec.Name)) throw new ArgumentException(L.T("パイプラインの名前を指定してください。"));
            if (BuiltIns().Any(b => string.Equals(b.Name, spec.Name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException(L.F("「{0}」は組み込みのパイプラインです。別の名前で保存してください。", spec.Name));
            List<PipelineSpec> saved;
            try { saved = ReadUser(); }   // a file that cannot be opened now: IOException, nothing is replaced
            catch (JsonException)
            {
                // Damaged (for example edited by hand): keep it, so the saved pipelines can be repaired.
                File.Copy(_userFile, _userFile + "." + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".broken");
                saved = new List<PipelineSpec>();
            }
            var list = saved.Where(s => !string.Equals(s.Name, spec.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            list.Add(spec);
            Directory.CreateDirectory(Path.GetDirectoryName(_userFile));
            string tmp = _userFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            if (File.Exists(_userFile)) File.Replace(tmp, _userFile, null); else File.Move(tmp, _userFile);
        }
    }
}
