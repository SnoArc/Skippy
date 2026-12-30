#pragma once
// U13: what a cloud model may receive from a tool result in content-blind mode.
// Allowed: names, paths, metadata, counts, statuses. Never text read from inside files.
// Header-only, so the ContentBlindTest program can run real tool output through the exact same code.

#include <QJsonArray>
#include <QJsonObject>
#include <QJsonValue>
#include <QSet>
#include <QString>
#include <QStringList>

namespace ContentBlind
{
	// Fields that hold text read from inside a file: always removed. A non-empty one becomes content_match: true.
	inline const QSet<QString>& ContentKeys()
	{
		static const QSet<QString> keys{ "snippet", "text", "content", "preview", "lead_text", "excerpt", "body", "line_text" };
		return keys;
	}

	// Fields never sent to a cloud model on purpose (not data loss, so no filtered_note): the UI's approval token and the
	// full plan row list that only the checkbox tree uses (the model gets items + counts).
	inline const QSet<QString>& WithheldKeys()
	{
		static const QSet<QString> keys{ "confirm_token", "all_items" };
		return keys;
	}

	// Fields a row (an object inside an array) may keep. Numbers and booleans are always kept (they carry no file text).
	inline const QSet<QString>& RowKeys()
	{
		static const QSet<QString> keys{
			"index", "i", "name", "path", "folder", "parent", "type", "kind", "modified", "created", "size_bytes", "size", "sz",
			"is_folder", "dir", "project_type", "status", "st", "reason", "r", "message", "line", "script_folder", "is_entrypoint",
			"imported_by", "duplicate_copies", "group", "role", "count", "types", "folders",
			"source", "s", "destination", "d", "b", "bucket", "location", "inside_moved_folder", "extension_changed", "is_cloud_only",
			"op_id", "time", "state", "item_count", "total_bytes", "matches", "can_undo", "undo_blocked_by", "items",
			"ok", "blocked", "skipped", "pending", "extensions", "tag", "tags", "content_match", "is_cross_share", "undone", "buckets",
			// find_cleanup_candidates, find_duplicates, compare_folders, analyze_disk_usage, grep group_by_project
			"archive_path", "folder_path", "note", "sha256", "recommended_keep", "duplicates", "relative_path", "matched_files",
			"file_count", "alloc_bytes", "logical_bytes", "operation_type", "timestamp_utc", "sample_items", "action", "timestamp",
			"ext", "compressibility", "group_index", "copy_count", "reclaimable_bytes", "more_duplicates",
			// run_pipeline funnel / dropped samples / presets (labels written by presets or the model;
			// unit_label is always "Sheet N", never a sheet name: the server keeps sheet names out of tool results)
			"stage", "label", "remaining", "removed", "unit_label", "drop_stage", "drop_reason", "description", "unit", "builtin" };
		return keys;
	}

	// Top-level fields a result may keep (unknown numbers and booleans are kept as well).
	inline const QSet<QString>& TopKeys()
	{
		static const QSet<QString> keys{
			// status / paging / notes written by the tools themselves
			"ok", "error", "message", "summary", "note", "preview_note", "items_preview_note", "query", "mode", "sort",
			"state", "content_state", "last_updated", "content_last_updated", "cloud_warning", "drift_note",
			"size_note", "skip_note", "definition", "file_system", "filtered_note", "sqlite_version", "name_db_path", "name_db_updated", "content_dir", "content_db_path", "content_db_updated", "config",
			// identity of a file or folder (names and paths, never contents)
			"path", "name", "folder", "parent", "root", "type", "extension", "encoding", "modified", "created", "attrs", "cloud_root", "cloud_root_kind",
			"reparse_tag", "folder_prefix", "from_date", "to_date", "keyword", "folder_a", "folder_b", "pattern",
			// ids
			"snapshot_id", "duplicate_snapshot_id", "plan_id", "op_id",
			// plans
			"action", "operation_type", "destination_root", "conflict_mode", "group_by", "total_size_display",
			// arrays / objects of rows and counts (rows are filtered by the row allowlist)
			"items", "operations", "rules", "tags", "buckets", "groups", "duplicates", "candidates", "subfolders", "top_files",
			"only_in_a", "only_in_b", "different", "children", "results", "warnings", "blocked_reasons", "impact", "emptied_folders",
			"errors", "folders", "files", "roots", "indexed_roots", "folder_breakdown", "source_breakdown", "types",
			// analysis tools whose whole result was dropped before
			"downloaded_installers", "archive_folder_pairs", "empty_folders", "old_temp_files", "largest_files", "partly_scanned", "unreadable_dirs",
			"by_extension", "llm_trimmed_fields",
			// run_pipeline (list / run / refine)
			"run_id", "preset_name", "unit", "funnel", "presets", "sample_dropped",
			// file-name matches returned when a content search finds nothing (names, not contents)
			"name_matches_instead", "note", "loose_rule" };
		return keys;
	}

	// `dropped` collects the names of non-content fields that were removed (for filtered_note).
	inline QJsonValue Value(const QJsonValue& v, bool inRow, QSet<QString>* dropped = nullptr)
	{
		if (v.isString())
		{
			const QString s{ v.toString() };
			return s.size() > 4000 ? QJsonValue(s.left(200) + "…") : v;
		}
		if (v.isArray())
		{
			QJsonArray out;
			for (const QJsonValue& x : v.toArray()) out.append(Value(x, true, dropped));
			return out;
		}
		if (v.isObject())
		{
			const QJsonObject o{ v.toObject() };
			QJsonObject out;
			for (auto it{ o.begin() }; it != o.end(); ++it)
			{
				const QJsonValue val{ it.value() };
				const bool scalarNoText{ val.isDouble() || val.isBool() || val.isNull() };
				if (WithheldKeys().contains(it.key())) continue;
				if (ContentKeys().contains(it.key()))
				{
					// File text never leaves the PC; a hit is reported as content_match (tag notes "🏷" are not hits).
					if (!val.toString().isEmpty() && !val.toString().startsWith(QStringLiteral("🏷"))) out.insert("content_match", true);
					continue;
				}
				const bool allowed{ inRow ? RowKeys().contains(it.key()) : TopKeys().contains(it.key()) };
				if (!allowed && !scalarNoText)   // 1.1: numbers and booleans are kept in rows too
				{
					// 1.2: remember non-empty data that was removed, so the model says "filtered" and not "nothing found".
					const bool nonEmpty{ (val.isArray() && !val.toArray().isEmpty()) || (val.isObject() && !val.toObject().isEmpty())
						|| (val.isString() && !val.toString().isEmpty()) };
					if (dropped && nonEmpty) dropped->insert(it.key());
					continue;
				}
				out.insert(it.key(), Value(val, inRow, dropped));
			}
			return out;
		}
		return v;
	}

	// Filters a whole tool result and adds filtered_note when non-content data had to be removed.
	inline QJsonObject Apply(const QJsonObject& result)
	{
		QSet<QString> dropped;
		QJsonObject out{ Value(result, false, &dropped).toObject() };
		if (!dropped.isEmpty())
		{
			QStringList names{ dropped.values() };
			names.sort();
			out.insert("filtered_note", QString("Privacy filter removed these fields (not file contents, just not on the allowed list): %1. "
				"Do not report 'nothing found' because of this; say that some data was filtered.").arg(names.join(", ")));
		}
		return out;
	}
}
