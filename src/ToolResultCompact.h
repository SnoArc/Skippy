#pragma once
// Per-tool compaction and fair per-tool budget serialization for <tool_results>.
// Prevents one verbose tool (e.g. find_duplicates) from chopping off its own trailing
// summary keys (total_reclaimable_bytes, skip_note) or erasing sibling tools in a batch.

#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QJsonValue>
#include <QRegularExpression>
#include <QString>
#include <QStringList>
#include <QVector>
#include <algorithm>

namespace ToolResultCompact
{
	inline QString ShortenHomePath(QString p, const QString& home)
	{
		p.replace('\\', '/');
		if (!home.isEmpty())
		{
			QString h{ home };
			h.replace('\\', '/');
			while (h.endsWith('/')) h.chop(1);
			if (!h.isEmpty() && p.startsWith(h, Qt::CaseInsensitive)
				&& (p.size() == h.size() || p[h.size()] == '/'))
				return "~" + p.mid(h.size());
		}
		return p;
	}

	// The model is shown "~/Documents/…": put the user folder back before its arguments go to a server (only absolute
	// paths are accepted there, and private / protected folders are checked on the full path).
	// Search text and patterns are left as typed.
	inline QJsonValue ExpandHomePaths(const QJsonValue& v, const QString& home, const QString& key = {})
	{
		if (v.isString())
		{
			const QString s{ v.toString() };
			const QString t{ s.trimmed() };
			static const QRegularExpression words{ R"(^(query|pattern|text|label|title|types?|.*name.*|.*contains.*|.*keyword.*|.*word|.*words|.*_any|.*_all)$)", QRegularExpression::CaseInsensitiveOption };
			if (home.isEmpty() || !(t == "~" || t.startsWith("~/") || t.startsWith("~\\")) || words.match(key).hasMatch()) return v;
			QString h{ home };
			h.replace('\\', '/');
			while (h.endsWith('/')) h.chop(1);
			return h + t.mid(1).replace('\\', '/');
		}
		if (v.isArray())
		{
			QJsonArray out;
			for (const QJsonValue& x : v.toArray()) out.append(ExpandHomePaths(x, home, key));
			return out;
		}
		if (v.isObject())
		{
			QJsonObject out{ v.toObject() };
			for (auto it{ out.begin() }; it != out.end(); ++it) it.value() = ExpandHomePaths(it.value(), home, it.key());
			return out;
		}
		return v;
	}

	inline QJsonObject CompactAnalysisPayload(const QString& toolName, const QJsonObject& payload, const QString& home)
	{
		if (toolName == "find_duplicates" && payload.value("groups").isArray())
		{
			QJsonObject out{ payload };
			const QJsonArray allGroups{ payload.value("groups").toArray() };
			const int maxGroups{ 25 };
			const int maxSampleDups{ 4 };
			QJsonArray compactGroups;
			for (int i{ 0 }; i < allGroups.size() && i < maxGroups; i++)
			{
				QJsonObject g{ allGroups[i].toObject() };
				if (!g.contains("group_index")) g.insert("group_index", i + 1);
				g.insert("recommended_keep", ShortenHomePath(g.value("recommended_keep").toString(), home));
				const QJsonArray dups{ g.value("duplicates").toArray() };
				if (!g.contains("copy_count")) g.insert("copy_count", (int)dups.size());
				QJsonArray sampleDups;
				for (int j{ 0 }; j < dups.size() && j < maxSampleDups; j++)
					sampleDups.append(ShortenHomePath(dups[j].toString(), home));
				g.insert("duplicates", sampleDups);
				if (dups.size() > maxSampleDups)
					g.insert("more_duplicates", (int)(dups.size() - maxSampleDups));
				compactGroups.append(g);
			}
			out.insert("groups", compactGroups);
			out.insert("groups_in_llm_preview", (int)compactGroups.size());
			const int totalGroups{ payload.value("group_count").toInt((int)allGroups.size()) };
			if (compactGroups.size() < totalGroups)
			{
				const QString snapId{ payload.value("duplicate_snapshot_id").toString() };
				out.insert("preview_note", snapId.isEmpty()
					? QString("Showing top %1 of %2 duplicate groups (by reclaimable bytes).").arg(compactGroups.size()).arg(totalGroups)
					: QString("Showing top %1 of %2 duplicate groups (by reclaimable bytes). Pass duplicate_snapshot_id \"%3\" to plan_recycle to recycle all matching extra copies safely while verifying kept originals.")
						.arg(compactGroups.size()).arg(totalGroups).arg(snapId));
			}
			return out;
		}

		if (toolName == "analyze_disk_usage")
		{
			QJsonObject out{ payload };
			if (out.contains("root")) out.insert("root", ShortenHomePath(out.value("root").toString(), home));
			const int maxFolders{ 25 };
			const int maxFiles{ 25 };
			const int maxExts{ 20 };
			if (payload.value("folders").isArray())
			{
				const QJsonArray src{ payload.value("folders").toArray() };
				QJsonArray dst;
				for (int i{ 0 }; i < src.size() && i < maxFolders; i++)
				{
					QJsonObject o{ src[i].toObject() };
					o.insert("folder", ShortenHomePath(o.value("folder").toString(), home));
					dst.append(o);
				}
				out.insert("folders", dst);
			}
			if (payload.value("largest_files").isArray())
			{
				const QJsonArray src{ payload.value("largest_files").toArray() };
				QJsonArray dst;
				for (int i{ 0 }; i < src.size() && i < maxFiles; i++)
				{
					QJsonObject o{ src[i].toObject() };
					o.insert("path", ShortenHomePath(o.value("path").toString(), home));
					dst.append(o);
				}
				out.insert("largest_files", dst);
			}
			if (payload.value("by_extension").isArray())
			{
				const QJsonArray src{ payload.value("by_extension").toArray() };
				QJsonArray dst;
				for (int i{ 0 }; i < src.size() && i < maxExts; i++) dst.append(src[i]);
				out.insert("by_extension", dst);
			}
			return out;
		}

		if (toolName == "find_cleanup_candidates")
		{
			QJsonObject out{ payload };
			const int cap{ 25 };
			if (payload.value("downloaded_installers").isArray())
			{
				const QJsonArray src{ payload.value("downloaded_installers").toArray() };
				out.insert("downloaded_installers_count", payload.value("downloaded_installers_total").toInt((int)src.size()));   // the list itself is capped
				QJsonArray dst;
				for (int i{ 0 }; i < src.size() && i < cap; i++)
				{
					QJsonObject o{ src[i].toObject() };
					o.insert("path", ShortenHomePath(o.value("path").toString(), home));
					dst.append(o);
				}
				out.insert("downloaded_installers", dst);
			}
			if (payload.value("archive_folder_pairs").isArray())
			{
				const QJsonArray src{ payload.value("archive_folder_pairs").toArray() };
				out.insert("archive_folder_pairs_count", payload.value("archive_folder_pairs_total").toInt((int)src.size()));   // the list itself is capped
				QJsonArray dst;
				for (int i{ 0 }; i < src.size() && i < cap; i++)
				{
					QJsonObject o{ src[i].toObject() };
					o.insert("archive_path", ShortenHomePath(o.value("archive_path").toString(), home));
					o.insert("folder_path", ShortenHomePath(o.value("folder_path").toString(), home));
					dst.append(o);
				}
				out.insert("archive_folder_pairs", dst);
			}
			if (payload.value("empty_folders").isArray())
			{
				const QJsonArray src{ payload.value("empty_folders").toArray() };
				out.insert("empty_folders_count", payload.value("empty_folders_total").toInt((int)src.size()));   // the list itself is capped
				QJsonArray dst;
				for (int i{ 0 }; i < src.size() && i < cap; i++)
					dst.append(ShortenHomePath(src[i].toString(), home));
				out.insert("empty_folders", dst);
			}
			if (payload.value("old_temp_files").isArray())
			{
				const QJsonArray src{ payload.value("old_temp_files").toArray() };
				out.insert("old_temp_files_count", payload.value("old_temp_files_total").toInt((int)src.size()));   // the list itself is capped
				QJsonArray dst;
				for (int i{ 0 }; i < src.size() && i < cap; i++)
				{
					QJsonObject o{ src[i].toObject() };
					o.insert("path", ShortenHomePath(o.value("path").toString(), home));
					dst.append(o);
				}
				out.insert("old_temp_files", dst);
			}
			return out;
		}

		return payload;
	}

	inline qsizetype SerializedLen(const QJsonObject& obj)
	{
		return QString::fromUtf8(QJsonDocument(obj).toJson(QJsonDocument::Compact)).size();
	}

	inline qsizetype SerializedLen(const QJsonArray& arr)
	{
		return QString::fromUtf8(QJsonDocument(arr).toJson(QJsonDocument::Compact)).size();
	}

	// Shrinks one batch entry ("tool", "ok", "result") to fit within maxChars WITHOUT
	// breaking JSON structure or dropping scalar summary fields (total_reclaimable_bytes, skip_note, etc.).
	inline QJsonObject ShrinkEntryToBudget(QJsonObject entry, qsizetype maxChars)
	{
		if (SerializedLen(entry) <= maxChars) return entry;
		if (!entry.value("result").isObject()) return entry;

		QJsonObject res{ entry.value("result").toObject() };
		QStringList trimmedFields;

		// Repeatedly trim the largest array inside result until the entry fits.
		for (int guard{ 0 }; guard < 40; guard++)
		{
			entry.insert("result", res);
			const qsizetype curLen{ SerializedLen(entry) };
			if (curLen <= maxChars) break;

			QString biggestKey;
			qsizetype biggestBytes{ 0 };
			for (auto it{ res.begin() }; it != res.end(); ++it)
			{
				if (!it.value().isArray()) continue;
				const QJsonArray a{ it.value().toArray() };
				if (a.isEmpty()) continue;
				const qsizetype sz{ SerializedLen(a) };
				if (sz > biggestBytes) { biggestBytes = sz; biggestKey = it.key(); }
			}
			if (biggestKey.isEmpty()) break;

			const QJsonArray oldArr{ res.value(biggestKey).toArray() };
			const qsizetype excess{ curLen - maxChars };
			// Estimate how many elements to keep, dropping at least 1 each iteration.
			int keep{ 0 };
			if (biggestBytes > excess && oldArr.size() > 1)
			{
				const double ratio{ double(biggestBytes - excess) / double(biggestBytes) };
				keep = std::max(0, std::min<int>((int)oldArr.size() - 1, int(oldArr.size() * ratio * 0.9)));
			}
			QJsonArray nextArr;
			for (int i{ 0 }; i < keep; i++) nextArr.append(oldArr[i]);
			res.insert(biggestKey, nextArr);
			if (!trimmedFields.contains(biggestKey)) trimmedFields << biggestKey;
			res.insert("truncated_for_llm", true);
			res.insert("llm_trimmed_fields", trimmedFields.join(", "));
		}

		// Last-resort fallback: if a giant string field (e.g. read_text_preview) still busts budget, clip it cleanly.
		for (int guard{ 0 }; guard < 12; guard++)
		{
			entry.insert("result", res);
			const qsizetype curLen{ SerializedLen(entry) };
			if (curLen <= maxChars) break;

			QString biggestStrKey;
			qsizetype biggestStrLen{ 0 };
			for (auto it{ res.begin() }; it != res.end(); ++it)
			{
				if (!it.value().isString()) continue;
				if (it.key() == "skip_note" || it.key() == "duplicate_snapshot_id" || it.key() == "snapshot_id" || it.key() == "error") continue;
				const qsizetype sl{ it.value().toString().size() };
				if (sl > biggestStrLen && sl > 300) { biggestStrLen = sl; biggestStrKey = it.key(); }
			}
			if (biggestStrKey.isEmpty()) break;
			const qsizetype excess{ curLen - maxChars };
			const qsizetype target{ std::max<qsizetype>(200, biggestStrLen - excess - 64) };
			res.insert(biggestStrKey, res.value(biggestStrKey).toString().left(target) + "…");
			res.insert("truncated_for_llm", true);
		}

		entry.insert("result", res);
		return entry;
	}

	// Serializes a batch of tool results within jsonCap using fair per-tool water-filling budgets:
	// small tools are ALWAYS preserved intact, large tools only trim their array tails, and the output
	// is ALWAYS valid JSON with all scalar summary/diagnostic keys intact.
	inline QString SerializeBatchWithinBudget(const QJsonArray& batchResults, qsizetype jsonCap)
	{
		const QString full{ QString::fromUtf8(QJsonDocument(batchResults).toJson(QJsonDocument::Compact)) };
		if (full.size() <= jsonCap || batchResults.isEmpty()) return full;

		const int n{ (int)batchResults.size() };
		QVector<QJsonObject> entries;
		QVector<qsizetype> sizes;
		entries.reserve(n);
		sizes.reserve(n);
		for (int i{ 0 }; i < n; i++)
		{
			QJsonObject o{ batchResults[i].toObject() };
			entries.push_back(o);
			sizes.push_back(SerializedLen(o));
		}

		// Water-filling allocation: small entries keep 100% of their size; leftover budget goes to oversized entries.
		const qsizetype usable{ std::max<qsizetype>(512, jsonCap - (n + 4)) };
		QVector<qsizetype> budget(n, 0);
		QVector<bool> fixed(n, false);
		qsizetype remaining{ usable };
		int unfixedCount{ n };
		for (int pass{ 0 }; pass < n && unfixedCount > 0; pass++)
		{
			const qsizetype share{ std::max<qsizetype>(256, remaining / unfixedCount) };
			bool lockedAny{ false };
			for (int i{ 0 }; i < n; i++)
			{
				if (fixed[i]) continue;
				if (sizes[i] <= share)
				{
					budget[i] = sizes[i];
					fixed[i] = true;
					remaining -= sizes[i];
					unfixedCount--;
					lockedAny = true;
				}
			}
			if (!lockedAny)
			{
				for (int i{ 0 }; i < n; i++)
					if (!fixed[i]) budget[i] = std::max<qsizetype>(256, remaining / unfixedCount);
				break;
			}
		}

		QJsonArray out;
		for (int i{ 0 }; i < n; i++)
			out.append(sizes[i] <= budget[i] ? entries[i] : ShrinkEntryToBudget(entries[i], budget[i]));

		return QString::fromUtf8(QJsonDocument(out).toJson(QJsonDocument::Compact));
	}
}
