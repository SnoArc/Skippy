// Tests per-tool analysis compaction, fair per-tool batch budgets, and ContentBlind compatibility.
#include "ToolResultCompact.h"
#include "ContentBlind.h"
#include <QCoreApplication>
#include <QJsonDocument>
#include <QJsonParseError>
#include <QTextStream>

int main(int argc, char** argv)
{
	QCoreApplication app(argc, argv);
	QTextStream out(stdout);
	int fails{ 0 };
	auto check = [&](bool ok, const QString& what) { out << (ok ? "ok   " : "FAIL ") << what << "\n"; if (!ok) fails++; };

	const QString home{ "C:/Users/sample" };

	// 1. ShortenHomePath respects path boundary
	check(ToolResultCompact::ShortenHomePath("C:\\Users\\sample\\Documents\\a.pdf", home) == "~/Documents/a.pdf",
		"ShortenHomePath shortens inside home");
	check(ToolResultCompact::ShortenHomePath("C:\\Users\\sample2\\Documents\\a.pdf", home) == "C:/Users/sample2/Documents/a.pdf",
		"ShortenHomePath does not corrupt sibling user folder");

	// 2. Build a huge 60-group find_duplicates payload (~70 KB raw) + a small find_cleanup_candidates payload (~1.4 KB)
	QJsonArray bigGroups;
	for (int g{ 0 }; g < 60; g++)
	{
		QJsonArray dups;
		for (int c{ 0 }; c < 25; c++)
			dups.append(QString("C:\\Users\\sample\\Documents\\Data\\PDF\\2025\\VeryLongArchitecturalDrawingName_Group%1_Copy(%2).pdf").arg(g + 1).arg(c + 2));
		bigGroups.append(QJsonObject{
			{ "group_index", g + 1 },
			{ "sha256", QString("deadbeef%1").arg(g, 8, 16, QChar('0')) },
			{ "size_bytes", qint64(70000000 - g * 100000) },
			{ "copy_count", 25 },
			{ "reclaimable_bytes", qint64(25) * (70000000 - g * 100000) },
			{ "recommended_keep", QString("C:\\Users\\sample\\Documents\\Data\\PDF\\2025\\VeryLongArchitecturalDrawingName_Group%1.pdf").arg(g + 1) },
			{ "duplicates", dups }
		});
	}
	const QJsonObject rawDup{
		{ "duplicate_snapshot_id", "abc123def456" },
		{ "group_count", 305 },
		{ "groups_shown", 60 },
		{ "total_duplicate_files", 1400 },
		{ "total_reclaimable_bytes", qint64(8500000000LL) },
		{ "complete", false },
		{ "skipped_project_or_app", 14200 },
		{ "skipped_project_or_app_bytes", qint64(15800000000LL) },
		{ "skipped_never_organize", 3 },
		{ "top_groups_final", true },
		{ "unchecked_files", 420 },
		{ "unchecked_size_groups", 88 },
		{ "skip_note", "Time budget reached; 14,200 project/app files skipped." },
		{ "groups", bigGroups }
	};
	const QJsonObject rawCleanup{
		{ "downloaded_installers", QJsonArray{ QJsonObject{ { "path", "C:\\Users\\sample\\Downloads\\Setup.exe" }, { "name", "Setup.exe" }, { "size_bytes", 123456 } } } },
		{ "archive_folder_pairs", QJsonArray{} },
		{ "empty_folders", QJsonArray{ "C:\\Users\\sample\\Desktop\\EmptyDir" } },
		{ "old_temp_files", QJsonArray{ QJsonObject{ { "path", "C:\\Users\\sample\\Desktop\\old.log" }, { "size_bytes", 4096 } } } }
	};

	// 2a. Compaction shrinks huge find_duplicates drastically while keeping every summary field
	const QJsonObject compactDup{ ToolResultCompact::CompactAnalysisPayload("find_duplicates", rawDup, home) };
	check(ToolResultCompact::SerializedLen(rawDup) > 60000, "raw find_duplicates is huge (>60 KB)");
	check(ToolResultCompact::SerializedLen(compactDup) < 16000, "compacted find_duplicates fits comfortably (<16 KB)");
	check(compactDup.value("total_reclaimable_bytes").toInteger() == 8500000000LL, "total_reclaimable_bytes preserved");
	check(compactDup.value("duplicate_snapshot_id").toString() == "abc123def456", "duplicate_snapshot_id preserved");
	check(compactDup.value("skip_note").toString().contains("14,200"), "skip_note preserved");
	check(compactDup.value("groups").toArray().size() == 25, "groups capped at 25 for API models");
	check(compactDup.value("groups").toArray()[0].toObject().value("more_duplicates").toInt() == 21, "per-group duplicates capped at 4 + more_duplicates=21");

	// 2b. Fair batch budget: even if RAW uncompacted 70 KB find_duplicates + 1.4 KB cleanup are serialized under 12 KB cap,
	// output is valid JSON <= 12 KB, find_cleanup_candidates is 100% intact, and find_duplicates keeps its trailing summary fields!
	QJsonArray rawBatch;
	rawBatch.append(QJsonObject{ { "tool", "find_duplicates" }, { "ok", true }, { "result", rawDup } });
	rawBatch.append(QJsonObject{ { "tool", "find_cleanup_candidates" }, { "ok", true }, { "result", rawCleanup } });
	const QString budgeted{ ToolResultCompact::SerializeBatchWithinBudget(rawBatch, 12000) };
	QJsonParseError pe;
	const QJsonDocument parsed{ QJsonDocument::fromJson(budgeted.toUtf8(), &pe) };
	check(pe.error == QJsonParseError::NoError && parsed.isArray(), "budgeted batch is 100% valid JSON array");
	check(budgeted.size() <= 12000, QString("budgeted batch size %1 <= 12000").arg(budgeted.size()));
	check(parsed.array().size() == 2, "both tools survive in batch");
	const QJsonObject t1{ parsed.array()[0].toObject().value("result").toObject() };
	const QJsonObject t2{ parsed.array()[1].toObject().value("result").toObject() };
	check(t1.value("total_reclaimable_bytes").toInteger() == 8500000000LL, "tool 1 keeps total_reclaimable_bytes after shrinking");
	check(t1.value("skip_note").toString().contains("14,200"), "tool 1 keeps skip_note after shrinking");
	check(t1.value("duplicate_snapshot_id").toString() == "abc123def456", "tool 1 keeps duplicate_snapshot_id after shrinking");
	check(t1.value("truncated_for_llm").toBool(), "tool 1 marks truncated_for_llm");
	check(t2.value("downloaded_installers").toArray().size() == 1
		&& t2.value("empty_folders").toArray().size() == 1
		&& t2.value("old_temp_files").toArray().size() == 1,
		"tool 2 (find_cleanup_candidates) is 100% preserved intact");

	// 3. ContentBlind::Apply does NOT drop any new analysis/duplicate/extension keys
	const QJsonObject diskPayload{
		{ "root", "~/Documents/Code/Image Processing" },
		{ "root_is_volume", false },
		{ "total_alloc_bytes", qint64(25000000000LL) },
		{ "by_extension", QJsonArray{
			QJsonObject{ { "ext", "PNG" }, { "file_count", 35 }, { "alloc_bytes", qint64(8500000000LL) }, { "compressibility", "already_compressed" } },
			QJsonObject{ { "ext", "DLL" }, { "file_count", 1200 }, { "alloc_bytes", qint64(14000000000LL) }, { "compressibility", "moderate" } }
		} },
		{ "folders", QJsonArray{ QJsonObject{ { "folder", "~/Documents/Code/Image Processing/dist" }, { "alloc_bytes", qint64(8300000000LL) }, { "file_count", 13776 } } } },
		{ "largest_files", QJsonArray{} }
	};
	const QJsonObject cbDup{ ContentBlind::Apply(compactDup) };
	const QJsonObject cbDisk{ ContentBlind::Apply(diskPayload) };
	const QJsonObject cbClean{ ContentBlind::Apply(ToolResultCompact::CompactAnalysisPayload("find_cleanup_candidates", rawCleanup, home)) };
	check(!cbDup.contains("filtered_note"), "ContentBlind does not strip find_duplicates fields: " + cbDup.value("filtered_note").toString());
	check(cbDup.value("duplicate_snapshot_id").toString() == "abc123def456", "ContentBlind keeps duplicate_snapshot_id");
	check(!cbDisk.contains("filtered_note"), "ContentBlind does not strip analyze_disk_usage/by_extension fields: " + cbDisk.value("filtered_note").toString());
	check(cbDisk.value("by_extension").toArray().size() == 2, "ContentBlind keeps by_extension rows");
	check(!cbClean.contains("filtered_note"), "ContentBlind does not strip find_cleanup_candidates counts: " + cbClean.value("filtered_note").toString());

	// 4. "~/…" from the model goes back to the full path (A8); search text and look-alikes stay as typed
	using ToolResultCompact::ExpandHomePaths;
	const QString h{ "C:/Users/test" };
	const QJsonObject args{ ExpandHomePaths(QJsonObject{
		{ "path", "~/Documents/a.txt" }, { "destination_dir", "~\\Desktop\\x" }, { "roots", QJsonArray{ "~", "D:/data" } },
		{ "buckets", QJsonArray{ QJsonObject{ { "sources", QJsonArray{ "~/b.txt" } }, { "name", "~temp" } } } },
		{ "pattern", "~/c" }, { "query", "~/d" }, { "name_contains", "~" }, { "limit", 5 } }, h).toObject() };
	check(args.value("name_contains").toString() == "~", "part of a name is not a folder");
	check(args.value("path").toString() == "C:/Users/test/Documents/a.txt", "~/ path is expanded");
	check(args.value("destination_dir").toString() == "C:/Users/test/Desktop/x", "~\\ path is expanded");
	check(args.value("roots").toArray() == QJsonArray({ "C:/Users/test", "D:/data" }), "~ alone is expanded, other paths stay");
	const QJsonObject bucket{ args.value("buckets").toArray()[0].toObject() };
	check(bucket.value("sources").toArray()[0].toString() == "C:/Users/test/b.txt" && bucket.value("name").toString() == "~temp", "nested paths are expanded, a name like ~temp is not");
	check(args.value("pattern").toString() == "~/c" && args.value("query").toString() == "~/d" && args.value("limit").toInt() == 5, "search text and numbers stay");
	check(ToolResultCompact::ShortenHomePath("C:/Users/test2/a", h) == "C:/Users/test2/a", "another user's folder is not shortened");

	out.flush();
	return fails == 0 ? 0 : 1;
}
