using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace LocalFiles.Mcp
{
    // Pipeline guide v3, Phase 1: a multi-stage filter funnel over files (dedup → features → ordered stages).
    // Specs come from built-in / saved presets or from the call; content predicates are refused in content-blind mode.

    public sealed class PipelineSpec
    {
        [JsonPropertyName("name")] public string Name { get; set; }
        [JsonPropertyName("description")] public string Description { get; set; }
        [JsonPropertyName("source")] public PipelineSource Source { get; set; } = new PipelineSource();
        [JsonPropertyName("deduplicate")] public PipelineDedup Deduplicate { get; set; } = new PipelineDedup();
        [JsonPropertyName("unit")] public string Unit { get; set; } = "file";   // file | sheet | page
        [JsonPropertyName("metadata_only")] public bool MetadataOnly { get; set; }
        [JsonPropertyName("normalize")] public PipelineNormalize Normalize { get; set; } = new PipelineNormalize();
        [JsonPropertyName("stages")] public List<PipelineStage> Stages { get; set; } = new List<PipelineStage>();
        [JsonPropertyName("classify_buckets")] public List<PipelineBucket> ClassifyBuckets { get; set; } = new List<PipelineBucket>();
    }

    public sealed class PipelineSource
    {
        [JsonPropertyName("roots")] public List<string> Roots { get; set; } = new List<string>();
        [JsonPropertyName("types")] public List<string> Types { get; set; } = new List<string>();
        [JsonPropertyName("name_contains")] public string NameContains { get; set; }
        [JsonPropertyName("exclude_filename_keywords")] public List<string> ExcludeFilenameKeywords { get; set; } = new List<string>();
        [JsonPropertyName("date_field")] public string DateField { get; set; } = "modified";
        [JsonPropertyName("from_date")] public string FromDate { get; set; }
        [JsonPropertyName("to_date")] public string ToDate { get; set; }
        [JsonPropertyName("min_size_bytes")] public long MinSizeBytes { get; set; }
        [JsonPropertyName("max_size_bytes")] public long MaxSizeBytes { get; set; }
        [JsonPropertyName("include_project_files")] public bool IncludeProjectFiles { get; set; }
        [JsonPropertyName("skip_cloud_only")] public bool SkipCloudOnly { get; set; } = true;
    }

    public sealed class PipelineDedup
    {
        [JsonPropertyName("mode")] public string Mode { get; set; } = "sha256";                  // none | sha256
        [JsonPropertyName("canonical")] public string Canonical { get; set; } = "clean_name_shortest"; // clean_name_shortest | newest | oldest
    }

    public sealed class PipelineNormalize
    {
        [JsonPropertyName("nfkc")] public bool Nfkc { get; set; } = true;
        [JsonPropertyName("strip_whitespace")] public bool StripWhitespace { get; set; }
        [JsonPropertyName("ascii_alnum")] public bool AsciiAlnum { get; set; } = true;
        [JsonPropertyName("case_insensitive")] public bool CaseInsensitive { get; set; } = true;
    }

    public sealed class PipelineStage
    {
        [JsonPropertyName("name")] public string Name { get; set; }
        [JsonPropertyName("label")] public string Label { get; set; }

        // Metadata / structural predicates (allowed in content-blind mode).
        [JsonPropertyName("min_size_bytes")] public long? MinSizeBytes { get; set; }
        [JsonPropertyName("max_size_bytes")] public long? MaxSizeBytes { get; set; }
        [JsonPropertyName("filename_regex")] public string FilenameRegex { get; set; }
        [JsonPropertyName("exclude_filename_any")] public List<string> ExcludeFilenameAny { get; set; }
        [JsonPropertyName("path_exclude_any")] public List<string> PathExcludeAny { get; set; }
        [JsonPropertyName("image_min_width_px")] public int? ImageMinWidthPx { get; set; }
        [JsonPropertyName("image_min_height_px")] public int? ImageMinHeightPx { get; set; }
        [JsonPropertyName("image_orientation")] public string ImageOrientation { get; set; }   // landscape | portrait | square
        [JsonPropertyName("image_require_exif")] public bool ImageRequireExif { get; set; }
        [JsonPropertyName("docx_min_tables")] public int? DocxMinTables { get; set; }
        [JsonPropertyName("pptx_min_slides")] public int? PptxMinSlides { get; set; }
        [JsonPropertyName("dxf_min_entities")] public int? DxfMinEntities { get; set; }
        [JsonPropertyName("pdf_orientation")] public string PdfOrientation { get; set; }              // landscape | portrait | square
        [JsonPropertyName("pdf_min_width_pt")] public double? PdfMinWidthPt { get; set; }             // 1000.0 ≈ A3+ landscape
        [JsonPropertyName("pdf_max_width_pt")] public double? PdfMaxWidthPt { get; set; }
        [JsonPropertyName("pdf_min_vector_primitives")] public int? PdfMinVectorPrimitives { get; set; }
        [JsonPropertyName("pdf_allow_raster_fallback")] public bool PdfAllowRasterFallback { get; set; } = true;

        // Simple keyword content predicates (Tracker N.1: allowed in content-blind mode with length / count / refine-cap guards).
        [JsonPropertyName("require_any")] public List<string> RequireAny { get; set; }
        [JsonPropertyName("require_all")] public List<string> RequireAll { get; set; }
        [JsonPropertyName("exclude_any")] public List<string> ExcludeAny { get; set; }

        // Local-only structural / content predicates (presets / UI / local model only — refused ad hoc when content_blind is true).
        [JsonPropertyName("require_non_empty_text")] public bool RequireNonEmptyText { get; set; }
        [JsonPropertyName("xlsx_sheet_any")] public List<string> XlsxSheetAny { get; set; }
        [JsonPropertyName("xlsx_require_formulas")] public bool XlsxRequireFormulas { get; set; }
        [JsonPropertyName("dxf_layer_any")] public List<string> DxfLayerAny { get; set; }
        [JsonPropertyName("code_import_any")] public List<string> CodeImportAny { get; set; }

        // Anything else in the JSON (remaining Phase 2 predicates such as pdf_*, require_all_groups) lands here and is
        // refused, so a model never believes a filter was applied when it was not.
        [JsonExtensionData] public Dictionary<string, System.Text.Json.JsonElement> Unknown { get; set; }

        [JsonIgnore]
        public bool HasSimpleKeywordPredicate =>
            (RequireAny?.Count > 0) || (RequireAll?.Count > 0) || (ExcludeAny?.Count > 0);

        [JsonIgnore]
        public bool HasLocalOnlyContentPredicate =>
            RequireNonEmptyText || (XlsxSheetAny?.Count > 0) || XlsxRequireFormulas
            || (DxfLayerAny?.Count > 0) || (CodeImportAny?.Count > 0);

        [JsonIgnore]
        public bool HasPdfPredicate =>
            !string.IsNullOrEmpty(PdfOrientation) || PdfMinWidthPt.HasValue || PdfMaxWidthPt.HasValue || PdfMinVectorPrimitives.HasValue;

        [JsonIgnore]
        public bool HasImagePredicate =>
            ImageMinWidthPx.HasValue || ImageMinHeightPx.HasValue || !string.IsNullOrEmpty(ImageOrientation) || ImageRequireExif;

        [JsonIgnore]
        public bool HasInspectionPredicate =>
            HasImagePredicate || DocxMinTables.HasValue || PptxMinSlides.HasValue || DxfMinEntities.HasValue;

        [JsonIgnore]
        public bool HasContentPredicate => HasSimpleKeywordPredicate || HasLocalOnlyContentPredicate;
    }

    public sealed class PipelineBucket
    {
        [JsonPropertyName("name")] public string Name { get; set; }
        [JsonPropertyName("match_any")] public List<string> MatchAny { get; set; } = new List<string>();
    }

    /// <summary>What an adapter found in one unit (a file, or one sheet of a workbook). Text stays local.</summary>
    public sealed class PipelineUnit
    {
        public string Path { get; set; }
        public string Name { get; set; }
        public string Ext { get; set; }
        public int UnitIndex { get; set; }          // 0 = whole file; 1-based sheet or PDF page number
        public string UnitLabel { get; set; }
        public long SizeBytes { get; set; }
        public long ModifiedUtcMs { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public double WidthPt { get; set; }
        public double HeightPt { get; set; }
        public int PageCount { get; set; }
        public int VectorPrimitives { get; set; }
        public int ImageCount { get; set; }
        public bool HasExif { get; set; }
        public string DateTaken { get; set; }
        public List<string> SheetNames { get; set; } = new List<string>();
        public bool HasFormulas { get; set; }
        public int TableCount { get; set; }
        public int SlideCount { get; set; }
        public int EntityCount { get; set; }
        public int LineCount { get; set; }
        public List<string> Layers { get; set; } = new List<string>();
        public List<string> Imports { get; set; } = new List<string>();
        public bool HasText { get; set; }
        public string Error { get; set; }

        // Local only: never serialized into a tool result (kept in the checkpoint database).
        [JsonIgnore] public string Text { get; set; }

        // Evaluation state.
        public bool Kept { get; set; }
        public string DropStage { get; set; }
        public string DropReason { get; set; }
        public string Bucket { get; set; }
    }
}
