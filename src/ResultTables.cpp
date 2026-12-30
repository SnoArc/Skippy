#include "ResultTables.h"
#include "I18n.h"
#include "ToolResultCompact.h"
#include "ToolTable.h"

#include <QDir>
#include <QFileInfo>
#include <algorithm>

using namespace ResultTables;

QString ResultTables::Bytes(qint64 bytes)
{
	if (bytes <= 0) return "0 B";
	if (bytes < 1024) return QString("%1 B").arg(bytes);
	if (bytes < 1024LL * 1024) return QString::number(bytes / 1024.0, 'f', bytes < 10 * 1024 ? 1 : 0) + " KB";
	if (bytes < 1024LL * 1024 * 1024) return QString::number(bytes / 1024.0 / 1024.0, 'f', bytes < 10LL * 1024 * 1024 ? 1 : 0) + " MB";
	return QString::number(bytes / 1024.0 / 1024.0 / 1024.0, 'f', 2) + " GB";
}

// Pipeline tracker 3.2 / 3.4: a run_pipeline result as the turn's result table (detail: sheet · size · image size
// · bucket), with the funnel, counts and run_id for the funnel card and follow-ups. Used by the chat loop and the launcher.
QJsonObject ResultTables::FromPipeline(const QJsonObject& payload)
{
	QJsonArray items{ payload.value("items").toArray() };
	for (int i{ 0 }; i < items.size(); i++)
	{
		QJsonObject o{ items[i].toObject() };
		QStringList d;
		if (!o.value("unit_label").toString().isEmpty()) d << o.value("unit_label").toString();
		const qint64 size{ o.value("size_bytes").toInteger() };
		if (size > 0) d << (size < 1024 * 1024 ? QString::number(size / 1024.0, 'f', 0) + " KB" : QString::number(size / 1024.0 / 1024.0, 'f', 1) + " MB");
		if (o.value("width").toInt() > 0) d << QString("%1×%2").arg(o.value("width").toInt()).arg(o.value("height").toInt());
		if (!o.value("bucket").toString().isEmpty()) d << o.value("bucket").toString();
		o.insert("snippet", d.join(" · "));
		items[i] = o;
	}
	QStringList funnelText;
	for (const QJsonValue& f : payload.value("funnel").toArray())
		funnelText << QString("%1 %2").arg(f.toObject().value("label").toString(f.toObject().value("stage").toString())).arg(f.toObject().value("remaining").toInt());
	return QJsonObject{
		{ "kind", "files" },
		{ "title", QString(I18n::T("パイプライン結果（%1）")).arg(payload.value("preset_name").toString(I18n::T("カスタム"))) },
		{ "total_count", payload.value("kept_units").toInt() },
		{ "page", 1 },
		{ "page_size", (int)items.size() },
		{ "page_count", 1 },
		{ "elapsed_ms", payload.value("elapsed_ms").toInt(-1) },
		{ "run_id", payload.value("run_id").toString() },
		{ "funnel", payload.value("funnel").toArray() },
		{ "funnel_text", funnelText.join(" → ") },
		{ "dedup_skipped", payload.value("dedup_skipped").toInteger() },
		{ "skipped_private", payload.value("skipped_private").toInteger() },
		{ "skipped_cloud_only", payload.value("skipped_cloud_only").toInteger() },
		{ "read_errors", payload.value("read_errors").toInteger() },
		{ "unreadable_folders", payload.value("unreadable_folders").toInteger() },
		{ "no_text_layer", payload.value("no_text_layer").toInteger() },
		{ "candidates_truncated", payload.value("candidates_truncated").toBool() },
		{ "items", items }
	};
}

void ResultTables::Place(QJsonObject& results, Numbering& n, RowMap& map, int generation, const QString& kind)
{
	QJsonObject query;
	if (const QString tool{ results.value("query_tool").toString() }; !tool.isEmpty())
	{
		QJsonObject args{ results.value("query_args").toObject() };
		args.remove("page");
		query = { { "tool", tool }, { "args", args } };
	}
	const bool nextPage{ results.value("page").toInt(1) > 1 && !query.isEmpty() && query == n.query };
	if (!nextPage) n.base = n.maxRow;
	results.insert("row_base", n.base);
	CacheRows(map, generation, results);
	n.rows = (int)results.value("items").toArray().size();
	n.kind = kind;
	n.query = query;
	n.maxRow = std::max(n.maxRow, ResultRowOffset(results) + n.rows);
}

void ResultTables::CacheRows(RowMap& map, int generation, const QJsonObject& results, int indexBase)
{
	const QJsonArray items{ results.value("items").toArray() };
	if (items.isEmpty()) return;
	const int page{ std::max(1, results.value("page").toInt(1)) };
	const int offset{ indexBase >= 0 ? indexBase : ResultRowOffset(results) };
	// search_local creates one server snapshot per page; its rows are addressed page-relatively.
	const QString snapId{ results.value("query_tool").toString() == "search_local" ? results.value("snapshot_id").toString() : QString() };
	// H14: a new (not merged) page-1 table replaces the old one: drop rows past its end, or "#N" beyond the
	// new table would still resolve to an old row.
	// Rows of the turn's earlier tables (up to row_base) stay: the AI saw those numbers too.
	if (indexBase < 0 && page == 1) map.removeIf([offset](const RowMap::iterator& it) { return it.key() > offset; });
	for (int i{ 0 }; i < items.size(); i++)
	{
		RowRef r;
		r.path = items[i].toObject().value("path").toString();
		if (!snapId.isEmpty())
		{
			r.snapshotId = snapId;
			r.snapshotIndex = items[i].toObject().value("_snap_index").toInt(i + 1); // C2: server row, not table row
			r.generation = generation;
		}
		if (!r.path.isEmpty() || !r.snapshotId.isEmpty()) map.insert(offset + i + 1, r);
	}
}

bool ResultTables::Resolve(const QList<Turn>& turns, int last, const RowCache& cache, ChatMode mode, int number, RowRef* out)
{
	// Newest turn of the same mode first: the numbers refer to the most recent result table that the
	// LLM of this mode was shown. Result tables of the other mode are never consulted.
	// Never a table that came after the question being answered (再試行 of an older question).
	last = std::min(last, (int)turns.size() - 1);
	for (int ti{ last }; ti >= 0; ti--)
	{
		const Turn& h{ turns[ti] };
		if (h.mode != mode) continue;
		auto cached{ cache.constFind(h.id) };
		if (cached != cache.constEnd() && cached->contains(number))
		{
			if (out) { *out = cached->value(number); out->turn = ti; }
			return true;
		}

		const QJsonObject& res{ h.nasResults };
		const QJsonArray arr{ res.value("items").toArray() };
		if (arr.isEmpty())
		{
			if (ti != last && cached != cache.constEnd() && !cached->isEmpty()) return false;
			continue;
		}
		const int localIdx{ number - ResultRowOffset(res) - 1 };
		if (localIdx >= 0 && localIdx < arr.size())
		{
			RowRef r;
			r.path = arr[localIdx].toObject().value("path").toString();
			if (res.value("query_tool").toString() == "search_local" && !res.value("snapshot_id").toString().isEmpty())
			{
				r.snapshotId = res.value("snapshot_id").toString();
				r.snapshotIndex = localIdx + 1;
			}
			r.turn = ti;
			if (out) *out = r;
			return true;
		}
		if (ti != last) return false;
	}
	return false;
}

namespace
{
	void ShowSearch(const Step& step, QJsonObject& results, Numbering& n, RowMap& map, Shown& shown)
	{
		QJsonArray items{ step.payload.value("items").toArray() };
		// 0 hits in file text: the server lists files whose NAME matches instead. They become the table like any name
		// search (their own 1..N numbers were in no table, so a plan could take rows of an older one).
		const QJsonObject byName{ step.payload.value("name_matches_instead").toObject() };
		const bool nameRows{ items.isEmpty() && !byName.value("items").toArray().isEmpty() };
		if (nameRows) items = byName.value("items").toArray();
		const bool content{ !nameRows && step.tool == "search_local_content" };
		const QString newKind{ content ? QString("content")
			: nameRows ? QString("local:files")
			: step.tool == "search_local" ? "local:" + step.args.value("kind").toString("all")
			: QString("files") };
		const QString resTitle{ content ? I18n::T("このPC 本文検索結果") : I18n::T("このPC 検索結果") };
		// Searches of the same kind share one table, and so do a text search and a file-name search (A3: the name rows
		// used to be numbered 1..N for the AI while the table kept the text rows). Projects never mix with files.
		const QString& oldKind{ n.kind };
		const bool sameTable{ oldKind == newKind
			|| (oldKind == "content" && newKind != "local:projects") || (newKind == "content" && (oldKind == "files" || (oldKind.startsWith("local:") && oldKind != "local:projects"))) };
		// BUG-14: a 2nd/3rd page-1 search in ONE turn (e.g. "N2", "N3", "JLPT") is appended to the table instead of
		// replacing it. Rows keep continuous numbers, the same in the table, the row cache and the AI's copy.
		const bool mergeSearch{ !items.isEmpty() && n.rows > 0 && sameTable
			&& step.payload.value("page").toInt(1) == 1 && results.value("page").toInt(1) == 1
			&& n.rows + items.size() <= 200 };
		if (mergeSearch)
		{
			QJsonArray merged{ results.value("items").toArray() };
			QHash<QString, int> rowOf;   // path -> row number already in the table
			for (int i{ 0 }; i < merged.size(); i++)
				rowOf.insert(merged[i].toObject().value("path").toString().toLower(), n.base + i + 1);
			const int firstNew{ n.base + (int)merged.size() };
			QJsonArray fresh;
			for (int si{ 0 }; si < items.size(); si++)
			{
				QJsonObject o{ items[si].toObject() };
				const QString key{ o.value("path").toString().toLower() };
				int row{ key.isEmpty() ? 0 : rowOf.value(key) };
				if (row == 0)
				{
					o.insert("_snap_index", si + 1); // C2: keep the server's 1-based row in this snapshot
					fresh.append(o);
					row = firstNew + (int)fresh.size();
					if (!key.isEmpty()) rowOf.insert(key, row);
				}
				else if (const int at{ row - n.base - 1 }; content && at < merged.size())
				{
					QJsonObject known{ merged[at].toObject() };   // found by name before, now by text: show the text hit too
					if (known.value("snippet").toString().isEmpty()) known.insert("snippet", o.value("snippet"));
					merged[at] = known;
				}
				o.insert("_row", row);   // a file that is already in the table is reported with its existing number
				shown.aiItems.append(o);
			}
			for (const auto& v : fresh) merged.append(v);
			const QString oldTitle{ results.value("title").toString() };
			if (!oldTitle.contains(resTitle)) results.insert("title", oldTitle + " / " + resTitle);
			if (content) results.insert("kind", "content");
			results.insert("items", merged);
			results.insert("total_count", (int)merged.size());
			results.insert("page", 1);
			results.insert("page_size", (int)merged.size());
			results.insert("page_count", 1);
			results.insert("merged", true);
			// Several queries: there is no single query to re-run for "all matches".
			results.remove("query_tool");
			results.remove("query_args");
			CacheRows(map, step.generation, QJsonObject{ { "items", fresh }, { "query_tool", nameRows ? QString() : step.tool },
				{ "snapshot_id", step.payload.value("snapshot_id").toString() } }, firstNew);
			n.rows = (int)merged.size();
			n.query = {};
			n.maxRow = std::max(n.maxRow, n.base + n.rows);
			if (content) n.kind = newKind;
		}
		else if (!items.isEmpty())
		{
			results = QJsonObject{
				{ "kind", content ? QString("content") : QString("files") },
				{ "title", resTitle },
				{ "total_count", (nameRows ? byName : step.payload).value("total_count").toInt((int)items.size()) },
				{ "page", step.payload.value("page").toInt(1) },
				{ "page_size", step.payload.value("page_size").toInt((int)items.size()) },
				{ "page_count", step.payload.value("page_count").toInt(1) },
				{ "elapsed_ms", step.payload.value("elapsed_ms").toInt(-1) },
				{ "snapshot_id", step.payload.value("snapshot_id").toString() },
				{ "items", items }
			};
			if (!nameRows)
			{
				results.insert("query_tool", step.tool);
				results.insert("query_args", step.args);
			}
			Place(results, n, map, step.generation, newKind);
			shown.aiItems = items;
		}
		shown.nameRows = nameRows;
	}

	void ShowTags(const Step& step, QJsonObject& results, Numbering& n, RowMap& map)
	{
		QStringList tagNames;
		for (const QJsonValue& v : step.args.value("tags").toArray()) tagNames << v.toString();
		results = QJsonObject{
			{ "kind", "files" },
			{ "title", I18n::T("タグ: ") + tagNames.join(" + ") },
			{ "total_count", step.payload.value("total_count").toInt() },
			{ "page", step.payload.value("page").toInt(1) },
			{ "page_size", step.payload.value("page_size").toInt(50) },
			{ "page_count", step.payload.value("page_count").toInt(1) },
			{ "elapsed_ms", step.payload.value("elapsed_ms").toInt(-1) },
			{ "query_tool", step.tool },
			{ "query_args", step.args },
			{ "items", step.payload.value("items").toArray() }
		};
		Place(results, n, map, step.generation, step.tool);
	}

	// find_orphan_scripts, grep_local_files, find_versions, suggest_sorting
	void ShowFindings(const Step& step, QJsonObject& results, Numbering& n, RowMap& map)
	{
		QJsonArray items{ step.payload.value("items").toArray() };
		// The table's detail column shows the verdict for the analysis tools.
		if (step.tool == "find_versions" || step.tool == "suggest_sorting")
		{
			for (int i{ 0 }; i < items.size(); i++)
			{
				QJsonObject o{ items[i].toObject() };
				const qint64 size{ o.value("size_bytes").toInteger() };
				// B / KB / MB / GB (a 25 KB log used to show as "0.0 MB").
				const QString sz{ size <= 0 ? QString()
					: size < 1024 ? QString("%1 B").arg(size)
					: size < 1024 * 1024 ? QString::number(size / 1024.0, 'f', size < 10 * 1024 ? 1 : 0) + " KB"
					: size < 1024LL * 1024 * 1024 ? QString::number(size / 1024.0 / 1024.0, 'f', size < 10LL * 1024 * 1024 ? 1 : 0) + " MB"
					: QString::number(size / 1024.0 / 1024.0 / 1024.0, 'f', 1) + " GB" };
				if (step.tool == "find_versions")
				{
					const QString role{ o.value("role").toString() };
					const QString mark{ role == "keep" ? I18n::T("✓ 残す") : role == "older" ? I18n::T("↓ 古い") : I18n::T("？ 要確認") };
					o.insert("snippet", QString("[G%1] %2 · %3%4").arg(o.value("group").toInt()).arg(mark, o.value("reason").toString(),
						sz.isEmpty() ? QString() : " · " + sz));
				}
				else
				{
					const QString dest{ o.value("destination").toString() };
					const QString rsn{ o.value("reason").toString() };
					const QString ext{ QFileInfo(o.value("name").toString()).suffix().toUpper() };
					if (o.value("type").toString().isEmpty() && !ext.isEmpty()) o.insert("type", ext);
					o.insert("snippet", dest.isEmpty() ? rsn : QString("→ %1 · %2").arg(dest, rsn));
				}
				items[i] = o;
			}
		}
		const QString title{ step.tool == "find_orphan_scripts" ? QString(I18n::T("孤立スクリプト判定"))
			: step.tool == "grep_local_files" ? QString(I18n::T("ファイル内容検索"))
			: step.tool == "find_versions" ? QString(I18n::T("古い版・コピー"))
			: step.payload.value("whole_pc").toBool() ? QString(I18n::T("PC 全体の未整理ファイル")) : QString(I18n::T("未整理ファイルの整理提案")) };
		results = QJsonObject{
			{ "kind", "files" },
			{ "title", title },
			{ "total_count", step.tool == "suggest_sorting" ? step.payload.value("total").toInt((int)items.size()) : (int)items.size() },
			{ "page", 1 },
			{ "page_size", (int)items.size() },
			{ "page_count", 1 },
			{ "elapsed_ms", step.payload.value("elapsed_ms").toInt(-1) },
			{ "items", items }
		};
		Place(results, n, map, step.generation, step.tool);
	}

	void ShowFolder(const Step& step, QJsonObject& results, Numbering& n, RowMap& map, Shown& shown)
	{
		QJsonArray combined;
		if (step.payload.value("items").isArray())
		{
			combined = step.payload.value("items").toArray();
		}
		else
		{
			for (const QJsonValue& fv : step.payload.value("folders").toArray())
			{
				QJsonObject o{ fv.toObject() };
				o.insert("is_folder", true);
				combined.append(o);
			}
			for (const QJsonValue& fv : step.payload.value("files").toArray())
			{
				QJsonObject o{ fv.toObject() };
				o.insert("is_folder", false);
				combined.append(o);
			}
		}
		if (!combined.isEmpty())
		{
			const QString folderName{ step.payload.value("folder").toString(step.payload.value("path").toString()) };
			// BUG-14: several list_folder calls in one turn are appended (continuous row numbers).
			if (n.rows > 0 && n.kind == "folder" && n.rows + combined.size() <= 300)
			{
				shown.listBase = n.base + n.rows;
				QJsonArray merged{ results.value("items").toArray() };
				for (const auto& v : combined) merged.append(v);
				results.insert("items", merged);
				results.insert("total_count", results.value("total_count").toInt() + step.payload.value("total_count").toInt((int)combined.size()));
				results.insert("title", results.value("title").toString() + " / " + folderName);
				results.insert("merged", true);
				results.remove("listed_folder"); // merged multi-folder listing is not a single folder
				CacheRows(map, step.generation, QJsonObject{ { "items", combined } }, shown.listBase);
				n.rows = (int)merged.size();
				n.maxRow = n.base + n.rows;
			}
			else
			{
				results = QJsonObject{
					{ "title", I18n::T("フォルダ一覧: ") + folderName },
					{ "listed_folder", folderName },   // 4.1: lets a later plan say which loose files it left out
					// BUG-13: the true folder count from the server, not the number of rows returned.
					{ "total_count", step.payload.value("total_count").toInt((int)combined.size()) },
					{ "items", combined }
				};
				Place(results, n, map, step.generation, "folder");
				shown.listBase = n.base;
			}
			shown.listRows = combined;
		}
	}

	void ShowDuplicates(const Step& step, QJsonObject& results, Numbering& n, RowMap& map)
	{
		const QJsonArray groups{ step.payload.value("groups").toArray() };
		QJsonArray rows;
		const int maxRows{ 200 };
		for (int gi{ 0 }; gi < groups.size() && rows.size() < maxRows; gi++)
		{
			const QJsonObject g{ groups[gi].toObject() };
			const int gNum{ g.value("group_index").toInt(gi + 1) };
			const qint64 sz{ g.value("size_bytes").toInteger() };
			const qint64 rec{ g.value("reclaimable_bytes").toInteger() };
			const QJsonArray dups{ g.value("duplicates").toArray() };
			const int copies{ g.value("copy_count").toInt((int)dups.size()) };
			const QString keep{ g.value("recommended_keep").toString() };
			if (!keep.isEmpty())
			{
				QFileInfo kfi(keep);
				rows.append(QJsonObject{
					{ "path", keep },
					{ "name", kfi.fileName() },
					{ "type", kfi.suffix().toUpper() },
					{ "is_folder", false },
					{ "size_bytes", sz },
					{ "snippet", copies == 1
						? QString(I18n::T("[G%1] ✓ 残す · 重複 1件 · 節約 %2")).arg(gNum).arg(Bytes(rec))
						: QString(I18n::T("[G%1] ✓ 残す · 重複 %2件 · 節約 %3")).arg(gNum).arg(copies).arg(Bytes(rec)) }
				});
			}
			const int maxPerGroup{ groups.size() > 15 ? 4 : 12 };
			for (int di{ 0 }; di < dups.size() && di < maxPerGroup && rows.size() < maxRows; di++)
			{
				const QString dp{ dups[di].toString() };
				if (dp.isEmpty()) continue;
				QFileInfo dfi(dp);
				rows.append(QJsonObject{
					{ "path", dp },
					{ "name", dfi.fileName() },
					{ "type", dfi.suffix().toUpper() },
					{ "is_folder", false },
					{ "size_bytes", sz },
					{ "snippet", QString(I18n::T("[G%1] 重複コピー · %2")).arg(gNum).arg(Bytes(sz)) }
				});
			}
		}
		if (!rows.isEmpty())
		{
			const int groupCount{ step.payload.value("group_count").toInt((int)groups.size()) };
			const qint64 totalRec{ step.payload.value("total_reclaimable_bytes").toInteger() };
			results = QJsonObject{
				{ "kind", "files" },
				{ "title", (step.payload.value("similar").toBool() ? QString(I18n::T("よく似た写真（%1 組）")).arg(groupCount)
					: QString(I18n::T("重複ファイル検出（%1グループ · 節約可能 %2）")).arg(groupCount).arg(Bytes(totalRec)))
					+ (groups.size() < groupCount ? QString(I18n::T(" · 上位 %1 グループを表示")).arg(groups.size()) : QString()) },
				{ "total_count", step.payload.value("total_duplicate_files").toInt((int)rows.size()) },
				{ "page", 1 },
				{ "page_size", (int)rows.size() },
				{ "page_count", 1 },
				{ "elapsed_ms", step.payload.value("elapsed_ms").toInt(-1) },
				{ "items", rows },
				// Grouped duplicate view (original locked on top, copies ticked underneath).
				{ "dup_groups", groups },
				{ "dup_similar", step.payload.value("similar").toBool() },
				{ "dup_sig", step.payload.value("duplicate_snapshot_id").toString(QString::number(groups.size())) }
			};
			Place(results, n, map, step.generation, "find_duplicates");
		}
	}

	void ShowCleanup(const Step& step, QJsonObject& results, Numbering& n, RowMap& map)
	{
		QJsonArray rows;
		for (const QJsonValue& v : step.payload.value("downloaded_installers").toArray())
		{
			const QJsonObject o{ v.toObject() };
			const QString p{ o.value("path").toString() };
			if (p.isEmpty()) continue;
			const qint64 sz{ o.value("size_bytes").toInteger() };
			QFileInfo fi(p);
			rows.append(QJsonObject{
				{ "path", p },
				{ "name", o.value("name").toString(fi.fileName()) },
				{ "type", fi.suffix().toUpper() },
				{ "is_folder", false },
				{ "size_bytes", sz },
				{ "snippet", QString(I18n::T("インストーラー · %1")).arg(Bytes(sz)) }
			});
		}
		for (const QJsonValue& v : step.payload.value("archive_folder_pairs").toArray())
		{
			const QJsonObject o{ v.toObject() };
			const QString p{ o.value("archive_path").toString() };
			if (p.isEmpty()) continue;
			const qint64 sz{ o.value("archive_size_bytes").toInteger() };
			const bool backup{ o.value("likely_backup").toBool() };
			QFileInfo fi(p);
			rows.append(QJsonObject{
				{ "path", p },
				{ "name", fi.fileName() },
				{ "type", fi.suffix().toUpper() },
				{ "is_folder", false },
				{ "size_bytes", sz },
				{ "snippet", backup
					? QString(I18n::T("⚠ バックアップ候補（削除非推奨） · %1")).arg(Bytes(sz))
					: QString(I18n::T("展開済みアーカイブ · %1")).arg(Bytes(sz)) }
			});
		}
		for (const QJsonValue& v : step.payload.value("empty_folders").toArray())
		{
			const QString p{ v.toString() };
			if (p.isEmpty()) continue;
			QFileInfo fi(p);
			rows.append(QJsonObject{
				{ "path", p },
				{ "name", fi.fileName().isEmpty() ? p : fi.fileName() },
				{ "type", I18n::T("フォルダ") },
				{ "is_folder", true },
				{ "size_bytes", 0 },
				{ "snippet", I18n::T("空フォルダ") }
			});
		}
		for (const QJsonValue& v : step.payload.value("old_temp_files").toArray())
		{
			const QJsonObject o{ v.toObject() };
			const QString p{ o.value("path").toString() };
			if (p.isEmpty()) continue;
			const qint64 sz{ o.value("size_bytes").toInteger() };
			QFileInfo fi(p);
			rows.append(QJsonObject{
				{ "path", p },
				{ "name", fi.fileName() },
				{ "type", fi.suffix().toUpper() },
				{ "is_folder", false },
				{ "size_bytes", sz },
				{ "snippet", QString(I18n::T("古い一時／ログファイル · %1")).arg(Bytes(sz)) }
			});
		}
		// If find_duplicates already populated a richer table in the same batch, keep the duplicate table.
		if (!rows.isEmpty() && n.kind != "find_duplicates")
		{
			results = QJsonObject{
				{ "kind", "files" },
				{ "title", QString(I18n::T("整理・削除候補（%1 件）")).arg(rows.size()) },
				{ "total_count", (int)rows.size() },
				{ "page", 1 },
				{ "page_size", (int)rows.size() },
				{ "page_count", 1 },
				{ "items", rows }
			};
			Place(results, n, map, step.generation, "find_cleanup_candidates");
		}
	}

	void ShowDiskUsage(const Step& step, QJsonObject& results, Numbering& n, RowMap& map)
	{
		QJsonArray rows;
		for (const QJsonValue& v : step.payload.value("folders").toArray())
		{
			const QJsonObject o{ v.toObject() };
			const QString fp{ o.value("folder").toString() };
			if (fp.isEmpty()) continue;
			const qint64 alloc{ o.value("alloc_bytes").toInteger() };
			const qint64 fc{ o.value("file_count").toInteger() };
			QFileInfo fi(fp);
			rows.append(QJsonObject{
				{ "path", fp },
				{ "name", fi.fileName().isEmpty() ? fp : fi.fileName() },
				{ "type", I18n::T("フォルダ") },
				{ "is_folder", true },
				{ "size_bytes", alloc },
				{ "snippet", QString(I18n::T("%1 · %2 ファイル")).arg(Bytes(alloc)).arg(fc) }
			});
		}
		for (const QJsonValue& v : step.payload.value("largest_files").toArray())
		{
			const QJsonObject o{ v.toObject() };
			const QString p{ o.value("path").toString() };
			if (p.isEmpty()) continue;
			const qint64 alloc{ o.value("alloc_bytes").toInteger() };
			QFileInfo fi(p);
			rows.append(QJsonObject{
				{ "path", p },
				{ "name", o.value("name").toString(fi.fileName()) },
				{ "type", fi.suffix().toUpper() },
				{ "is_folder", false },
				{ "size_bytes", alloc },
				{ "snippet", QString(I18n::T("最大ファイル · %1")).arg(Bytes(alloc)) }
			});
		}
		if (!rows.isEmpty())
		{
			const QString rootPath{ step.payload.value("root").toString() };
			const QString rootName{ QFileInfo(rootPath).fileName().isEmpty() ? rootPath : QFileInfo(rootPath).fileName() };
			results = QJsonObject{
				{ "kind", "files" },
				{ "title", QString(I18n::T("ディスク容量分析: %1（%2）"))
					.arg(rootName, Bytes(step.payload.value("total_alloc_bytes").toInteger())) },
				{ "total_count", (int)rows.size() },
				{ "page", 1 },
				{ "page_size", (int)rows.size() },
				{ "page_count", 1 },
				{ "items", rows }
			};
			Place(results, n, map, step.generation, "analyze_disk_usage");
		}
	}
}

Shown ResultTables::Show(const Step& step, QJsonObject& results, Numbering& n, RowMap& map)
{
	Shown shown;
	const QJsonObject& p{ step.payload };
	const QString& tool{ step.tool };
	const bool items{ !p.value("items").toArray().isEmpty() };
	if (tool == "search_local" || tool == "search_local_content")
		ShowSearch(step, results, n, map, shown);
	else if (tool == "list_folder") ShowFolder(step, results, n, map, shown);
	else if (tool == "search_tags") { if (items) ShowTags(step, results, n, map); }
	else if (tool == "run_pipeline")
	{
		if (!p.value("funnel").isArray()) return shown;
		results = FromPipeline(p);
		Place(results, n, map, step.generation, tool);
	}
	else if (tool == "find_duplicates" || tool == "find_similar_photos") { if (p.value("groups").isArray()) ShowDuplicates(step, results, n, map); }
	else if (tool == "find_cleanup_candidates") ShowCleanup(step, results, n, map);
	else if (tool == "analyze_disk_usage")
	{
		if (p.value("folders").isArray() || p.value("largest_files").isArray()) ShowDiskUsage(step, results, n, map);
	}
	else if (items && Tools::Is(tool, Tools::ItemRows)) ShowFindings(step, results, n, map);
	return shown;
}

QJsonObject ResultTables::ForAi(const Step& step, const Shown& shown, const QJsonObject& results, const QString& home)
{
	// Compact verbose payloads sent back to the LLM
	QJsonObject out{ step.payload };
	if (!shown.aiItems.isEmpty()) out.insert("items", shown.aiItems); // C2: same rows as the table and cache
	if (shown.nameRows)
	{
		QJsonObject o{ out.value("name_matches_instead").toObject() };
		o.remove("items");   // now in "items", with their table numbers
		out.insert("name_matches_instead", o);
	}
	// Lock paths are for the history window only: never send them to the model.
	if (step.tool == "list_operations" && out.value("operations").isArray())
	{
		QJsonArray ops{ out.value("operations").toArray() };
		for (int i{ 0 }; i < ops.size(); i++) { QJsonObject o{ ops[i].toObject() }; o.remove("lock_paths"); ops[i] = o; }
		out.insert("operations", ops);
	}
	if (Tools::Is(step.tool, Tools::ItemRows)
		&& out.value("items").isArray())
	{
		QJsonArray all{ out.value("items").toArray() };
		QJsonArray compact;
		const int offset{ ResultRowOffset(results) };   // the table was just filled from this result
		// BUG-08: the AI gets the whole page (at most 100 rows) and is told exactly how many rows it sees, so counts
		// and source_indices stay correct.
		const int llmCap{ 100 };
		for (int i{ 0 }; i < all.size() && i < llmCap; i++)
		{
			QJsonObject it{ all[i].toObject() };
			QString p{ it.value("path").toString() };
			p.replace('\\', '/');
			// Parent folder as a short path (~/Documents/Code/CVT), not just its last name: two "Extra"
			// folders must stay distinguishable for the model.
			QString parentHint{ p.left(std::max<qsizetype>(0, p.lastIndexOf('/'))) };
			parentHint = ToolResultCompact::ShortenHomePath(parentHint, home);
			QJsonObject row{
				{ "index", it.value("_row").toInt(offset + i + 1) },
				{ "name", it.value("name").toString() },
				{ "type", it.value("type").toString() },
				{ "modified", it.value("modified").toString().left(10) }
			};
			if (!it.value("created").toString().isEmpty()) row.insert("created", it.value("created").toString().left(10));
			if (!it.value("project_type").toString().isEmpty()) row.insert("project_type", it.value("project_type").toString());
			if (!parentHint.isEmpty()) row.insert("folder", parentHint);
			if (it.value("is_folder").toBool()) row.insert("is_folder", true);
			if (const qint64 sz{ it.value("size_bytes").toInteger() }; sz > 0) row.insert("size_bytes", sz);
			for (const char* k : { "script_folder", "status", "is_entrypoint", "imported_by", "duplicate_copies", "line", "text",
				"group", "role", "reason", "destination", "tags", "matches", "matched_files" })   // 3.1: grouped code search
				if (it.contains(k) && !it.value(k).isNull()) row.insert(k, it.value(k));
			QString snip{ it.value("snippet").toString().simplified().left(120) };
			if (!snip.isEmpty()) row.insert("snippet", snip);
			compact.append(row);
		}
		out.insert("items", compact);
		out.insert("items_on_page", (int)all.size());
		out.insert("items_in_llm_preview", (int)compact.size());
		if (compact.size() < all.size())
			out.insert("preview_note", QString("Only the first %1 of %2 rows on this page are listed here; the UI table shows all of them. "
				"Use total_count for counts and plan_local_results to act on every match.")
				.arg(compact.size()).arg(all.size()));
	}
	else if (step.tool == "list_folder" && shown.listBase >= 0)
	{
		// BUG-14: give the LLM the same row numbers as the (possibly merged) table and row cache.
		QJsonArray rows;
		for (int i{ 0 }; i < shown.listRows.size(); i++)
		{
			QJsonObject o{ shown.listRows[i].toObject() };
			o.insert("index", shown.listBase + i + 1);
			rows.append(o);
		}
		out.insert("items", rows);
		out.remove("folders");
		out.remove("files");
	}
	else if (step.tool == "run_pipeline" && step.payload.value("funnel").isArray())
	{
		QJsonArray rows{ out.value("items").toArray() };
		for (int i{ 0 }; i < rows.size(); i++)
		{
			QJsonObject o{ rows[i].toObject() };
			o.insert("index", ResultRowOffset(results) + i + 1);
			rows[i] = o;
		}
		if (!rows.isEmpty()) out.insert("items", rows);
	}
	else if (Tools::Is(step.tool, Tools::Analysis))
	{
		out = ToolResultCompact::CompactAnalysisPayload(step.tool, out, home);
	}
	if (Tools::Is(step.tool, Tools::Plan)) out.remove("all_items"); // UI-only checkbox tree data
	if (Tools::Is(step.tool, Tools::Plan) && out.value("items").toArray().size() > 10)
	{
		QJsonArray sample;
		QJsonArray all{ out.value("items").toArray() };
		for (int i{ 0 }; i < 10 && i < all.size(); i++) sample.append(all[i]);
		out.insert("items", sample);
		out.insert("items_preview_note", QString(I18n::T("UIテーブルには先頭%1件を表示中（全%2件を実行対象）"))
			.arg(all.size()).arg(out.value("total_planned_items").toInt((int)all.size())));
	}
	return out;
}
