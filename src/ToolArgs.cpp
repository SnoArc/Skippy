#include "ToolArgs.h"
#include "I18n.h"
#include "ToolTable.h"

#include <QMap>
#include <QRegularExpression>
#include <algorithm>

namespace
{
	bool IsMissing(const QString& d)
	{
		QString s{ d.trimmed() };
		if (s.isEmpty() || s.contains('<') || s.contains('>')) return true;
		// M18: "保存先" / "指定" are placeholders only when the value is not a real path
		// (C:\…\保存先データ is a real folder).
		const bool absolutePath{ (s.size() > 2 && s[1] == ':' && (s[2] == '\\' || s[2] == '/')) || s.startsWith("\\\\") || s.startsWith("//") };
		return !absolutePath && (s.contains("指定") || s.contains("保存先"));
	}

	QString NotFound(const QList<int>& rows)
	{
		QStringList nums;
		for (int r : rows) nums << "#" + QString::number(r);
		return QString(I18n::T("行番号 %1 を現在の検索結果から特定できませんでした（期限切れ・別モードの結果・表示用に変換されたパス）。"
			"どの番号が使えなかったかをユーザーに伝え、もう一度検索するよう案内してください。"
			" / Row(s) %1 could not be resolved from the current results; tell the user which rows failed and ask them to search again."))
			.arg(nums.join(", "));
	}

	// #1-#4 when this answer's table has 3 rows: #4 is a mistake, not row 4 of the table before it. Numbers that all
	// belong to the earlier table are fine ("move #5" after looking for the folder).
	QList<int> OfAnotherTable(const QList<QPair<int, ResultTables::RowRef>>& found)
	{
		int newest{ -1 };
		for (const auto& f : found) newest = std::max(newest, f.second.turn);
		QList<int> out;
		for (const auto& f : found) if (f.second.turn != newest) out << f.first;
		return out;
	}

	// 3, "3" and "#3" are the same row; 0 = not a row number.
	int RowNumber(const QJsonValue& v)
	{
		if (!v.isString()) return v.toInt();
		QString s{ v.toString().trimmed() };
		if (s.startsWith('#')) s.remove(0, 1);
		return s.toInt();
	}

	// U3: each bucket's row numbers become exact paths from the shown result table (never LLM-typed paths).
	QString FillBuckets(QJsonObject& args, const ToolArgs::Rows& rows)
	{
		QJsonArray buckets{ args.value("buckets").toArray() };
		QList<int> unresolved;
		QList<QPair<int, ResultTables::RowRef>> found;
		for (int b{ 0 }; b < buckets.size(); b++)
		{
			QJsonObject bo{ buckets[b].toObject() };
			QJsonArray srcs{ bo.value("sources").toArray() };
			for (const QJsonValue& iv : bo.value("source_indices").toArray())
			{
				const int idx{ iv.toInt() };
				ResultTables::RowRef r;
				if (idx <= 0 || !rows.Find(idx, &r) || r.path.isEmpty() || r.path.contains("[U+")) unresolved << idx;
				else { srcs.append(r.path); found.append({ idx, r }); }
			}
			bo.remove("source_indices");
			bo.insert("sources", srcs);
			buckets[b] = bo;
		}
		unresolved << OfAnotherTable(found);
		if (!unresolved.isEmpty())
		{
			std::sort(unresolved.begin(), unresolved.end());
			return NotFound(unresolved);
		}
		args.insert("buckets", buckets);
		args.remove("snapshot_id");
		return {};
	}

	// このPC: result-table numbers are sent to LocalFiles.Mcp as snapshot_id + page-relative source_indices, so the server
	// uses its own verbatim paths (files whose names contain Bidi characters are shown escaped as [U+202E] and cannot be
	// round-tripped as text).
	QString FillList(const QString& tool, QJsonObject& args, const ToolArgs::Rows& rows)
	{
		QList<int> indices;
		if (args.value("source_indices").isArray())
		{
			for (const QJsonValue& iv : args.value("source_indices").toArray())
			{
				if (RowNumber(iv) <= 0) return NotFound({ RowNumber(iv) });   // never a plan without a file the AI meant
				indices << RowNumber(iv);
			}
		}
		else if (RowNumber(args.value("source_index")) > 0)
		{
			indices << RowNumber(args.value("source_index"));
		}
		// The LLM's own snapshot_id (if any) is never trusted for row numbers: ours is authoritative.
		args.remove("snapshot_id");
		args.remove("source_indices");
		args.remove("source_index");
		if (!indices.isEmpty())
		{
			const QString listKey{ QString::fromLatin1(Tools::Find(tool)->rowList) };
			QJsonArray arr{ args.value(listKey).toArray() };
			QList<int> unresolved;
			QList<QPair<int, ResultTables::RowRef>> found;
			QMap<QString, int> snapVotes;   // sorted: a tie always picks the same snapshot
			for (int idx : indices)
			{
				ResultTables::RowRef r;
				if (!rows.Find(idx, &r)) { unresolved << idx; continue; }
				// A snapshot lives only in the server process that created it (and expires after 30 min).
				if (r.generation != rows.generation) r.snapshotId.clear();
				found.append({ idx, r });
				if (!r.snapshotId.isEmpty()) snapVotes[r.snapshotId]++;
			}
			// One snapshot per call: the one that addresses the most rows; other rows go by path.
			QString bestSnap;
			for (auto it{ snapVotes.begin() }; it != snapVotes.end(); ++it)
				if (bestSnap.isEmpty() || it.value() > snapVotes.value(bestSnap)) bestSnap = it.key();
			QJsonArray rel;
			for (const auto& row : found)
			{
				if (!bestSnap.isEmpty() && row.second.snapshotId == bestSnap && row.second.snapshotIndex > 0)
					rel.append(row.second.snapshotIndex);
				else if (!row.second.path.isEmpty() && !row.second.path.contains("[U+"))
					arr.append(row.second.path);
				else
					unresolved << row.first;
			}
			for (const int n : OfAnotherTable(found)) if (!unresolved.contains(n)) unresolved << n;
			if (!unresolved.isEmpty())
			{
				std::sort(unresolved.begin(), unresolved.end());
				return NotFound(unresolved);
			}
			if (!rel.isEmpty())
			{
				args.insert("snapshot_id", bestSnap);
				args.insert("source_indices", rel);
			}
			if (!arr.isEmpty()) args.insert(listKey, arr);
		}
		return {};
	}

	// list_folder / get_file_info / read_text_preview by row number: snapshot_id + source_index
	// (LocalFiles.Mcp lists the containing folder itself when the row is a file).
	QString FillOne(QJsonObject& args, const ToolArgs::Rows& rows)
	{
		int idx{ RowNumber(args.value("source_index")) };
		if (idx <= 0 && args.value("source_indices").isArray())
			idx = RowNumber(args.value("source_indices").toArray().first());
		args.remove("snapshot_id");
		args.remove("source_index");
		args.remove("source_indices");
		if (idx > 0)
		{
			ResultTables::RowRef r;
			const bool found{ rows.Find(idx, &r) };
			if (found && r.generation != rows.generation) r.snapshotId.clear();
			if (found && !r.snapshotId.isEmpty() && r.snapshotIndex > 0)
			{
				args.insert("snapshot_id", r.snapshotId);
				args.insert("source_index", r.snapshotIndex);
			}
			else if (found && !r.path.isEmpty() && !r.path.contains("[U+"))
			{
				args.insert("path", r.path);
			}
			else
			{
				return NotFound({ idx });
			}
		}
		return {};
	}

}

QString ToolArgs::FillRows(const QString& tool, QJsonObject& args, const Rows& rows)
{
	const Tools::Info* info{ Tools::Find(tool) };
	if (!info) return {};
	if (tool == "plan_organize") return FillBuckets(args, rows);
	if (info->rowList) return FillList(tool, args, rows);
	if (!(info->flags & Tools::OneRow)) return {};
	if (args.value("path").toString().trimmed().isEmpty()) return FillOne(args, rows);
	for (const char* own : { "snapshot_id", "source_index", "source_indices" }) args.remove(own);   // the path counts; the AI's own numbers are never trusted
	return {};
}

bool ToolArgs::NeedsDestination(const QString& tool, const QJsonObject& args)
{
	return Tools::Is(tool, Tools::AsksDestination) && IsMissing(args.value("destination_dir").toString());
}

void ToolArgs::FillStandardFolders(QJsonObject& args, const StandardFolders& folders)
{
	static const QRegularExpression start{ QString::fromUtf8(R"(^\s*(?:(documents|my documents|ドキュメント|マイ ドキュメント)|(desktop|デスクトップ)|(downloads|ダウンロード)|(pictures|my pictures|ピクチャ|マイ ピクチャ|画像))\s*(?=[\\/]|$))"),
		QRegularExpression::CaseInsensitiveOption };
	auto fix = [&folders](QJsonObject& o)
		{
			for (const char* key : { "destination", "destination_dir" })
			{
				const QString s{ o.value(key).toString() };
				const auto m{ start.match(s) };
				if (!m.hasMatch()) continue;
				const QString& base{ m.hasCaptured(1) ? folders.documents : m.hasCaptured(2) ? folders.desktop : m.hasCaptured(3) ? folders.downloads : folders.pictures };
				if (!base.isEmpty()) o.insert(key, base + QString(s.mid(m.capturedEnd())).replace('\\', '/'));
			}
		};
	fix(args);
	if (!args.value("buckets").isArray()) return;
	QJsonArray buckets;
	for (const QJsonValue& v : args.value("buckets").toArray())
	{
		QJsonObject o{ v.toObject() };
		fix(o);
		buckets.append(o);
	}
	args.insert("buckets", buckets);
}
