// PlanSummary::Compute lists the loose files a plan leaves out (and skips files already moved).
#include "PlanSummary.h"
#include <QCoreApplication>
#include <QFile>
#include <QTemporaryDir>
#include <QTextStream>

int main(int argc, char** argv)
{
	QCoreApplication app(argc, argv);
	QTextStream out(stdout);
	QTemporaryDir dir;
	auto touch = [&](const QString& n) { QFile f(dir.filePath(n)); (void)f.open(QIODevice::WriteOnly); f.write("x"); return QDir::toNativeSeparators(dir.filePath(n)); };
	const QString a{ touch("a.txt") }, b{ touch("b.ods") }, c{ touch("prompt.txt") }, ini{ touch("desktop.ini") };
	QDir(dir.path()).mkdir("Sub");
	const QString sub{ QDir::toNativeSeparators(dir.filePath("Sub")) };
	const QString gone{ QDir::toNativeSeparators(dir.filePath("moved_earlier.txt")) };   // listed, but no longer on disk
	QJsonArray listing;
	for (const QString& p : { a, b, c, ini, gone }) listing.append(QJsonObject{ { "path", p }, { "name", QFileInfo(p).fileName() }, { "is_folder", false } });
	listing.append(QJsonObject{ { "path", sub }, { "name", "Sub" }, { "is_folder", true } });
	// The plan moves a.txt (full key) and b.ods (compact all_items key).
	const QJsonObject plan{ { "items", QJsonArray{ QJsonObject{ { "source", a } } } }, { "all_items", QJsonArray{ QJsonObject{ { "s", b } } } } };
	const auto r{ PlanSummary::Compute(listing, plan) };
	int fails{ 0 };
	auto check = [&](bool ok, const QString& what) { out << (ok ? "ok   " : "FAIL ") << what << "\n"; if (!ok) fails++; };
	check(r.files == QStringList{ "prompt.txt" }, "only prompt.txt is left out (got: " + r.files.join(", ") + ")");
	check(r.folders == 1, "one folder left as it is");

	// Plan targeting the listed folder itself (ancestor of all listing items) must report NO leftovers.
	const QJsonObject planWholeDir{ { "items", QJsonArray{ QJsonObject{ { "source", QDir::toNativeSeparators(dir.path()) } } } } };
	const auto rWhole{ PlanSummary::Compute(listing, planWholeDir) };
	check(rWhole.files.isEmpty() && rWhole.folders == 0, "plan targeting the listed folder itself reports no leftovers");

	// Plan targeting an unrelated path must report NO leftovers for this listing.
	const QJsonObject planUnrelated{ { "items", QJsonArray{ QJsonObject{ { "source", "C:\\Some\\Other\\Folder\\file.txt" } } } } };
	const auto rUnrel{ PlanSummary::Compute(listing, planUnrelated) };
	check(rUnrel.files.isEmpty() && rUnrel.folders == 0, "plan for an unrelated folder reports no leftovers");

	// one line per destination folder, largest first, with file types; left-out items with reasons.
	const QJsonObject movePlan{ { "operation_type", "move" }, { "all_items", QJsonArray{
		QJsonObject{ { "s", "C:\\Users\\me\\Desktop\\a.pdf" }, { "d", "C:\\Users\\me\\Documents\\Data\\PDF\\a.pdf" }, { "st", "ok" } },
		QJsonObject{ { "s", "C:\\Users\\me\\Desktop\\b.pdf" }, { "d", "C:\\Users\\me\\Documents\\Data\\PDF\\b.pdf" }, { "st", "ok" } },
		QJsonObject{ { "s", "C:\\Users\\me\\Desktop\\e.xlsx" }, { "d", "C:\\Users\\me\\Documents\\見積\\e.xlsx" }, { "st", "ok" } },
		QJsonObject{ { "s", "C:\\Users\\me\\Desktop\\x.py" }, { "d", "" }, { "st", "blocked" }, { "r", "Part of a script folder" } } } } };
	const QStringList dl{ PlanSummary::DestinationLines(movePlan, true, "C:\\Users\\me") };
	check(dl.size() == 4, QString("4 summary lines (got %1: %2)").arg(dl.size()).arg(dl.join(" | ")));
	check(dl.value(0) == "- 2 files (PDF 2): `~\\Desktop` → `~\\Documents\\Data\\PDF`", "largest destination first, source shown, home as ~ (got: " + dl.value(0) + ")");
	check(dl.value(1) == "- 1 file (XLSX 1): `~\\Desktop` → `~\\Documents\\見積`", "second destination (got: " + dl.value(1) + ")");
	// Fix C: files from several folders name how many and the main one.
	const QJsonObject mixed{ { "operation_type", "move" }, { "all_items", QJsonArray{
		QJsonObject{ { "s", "C:\\Users\\me\\Documents\\Test\\a\\x.json" }, { "d", "C:\\Users\\me\\Documents\\Data\\x.json" }, { "st", "ok" } },
		QJsonObject{ { "s", "C:\\Users\\me\\Documents\\Test\\a\\y.json" }, { "d", "C:\\Users\\me\\Documents\\Data\\y.json" }, { "st", "ok" } },
		QJsonObject{ { "s", "C:\\Users\\me\\Documents\\Test\\b\\z.json" }, { "d", "C:\\Users\\me\\Documents\\Data\\z.json" }, { "st", "ok" } } } } };
	const QString ml{ PlanSummary::DestinationLines(mixed, true, "C:\\Users\\me").value(0) };
	check(ml == "- 3 files (JSON 3) from 2 folders (most from `~\\Documents\\Test\\a`) → `~\\Documents\\Data`", "several source folders (got: " + ml + ")");
	check(dl.value(2) == "- Not included: 1 item(s)" && dl.value(3).contains("Part of a script folder"), "left-out items with their reason");
	// A copy plan of a reloaded chat: only the first files are listed.
	auto copyPlan = [](const QStringList& dests, bool cut) {
		QJsonArray items;
		for (const QString& d : dests) items.append(QJsonObject{ { "source", "D:\\d\\" + QFileInfo(QDir::fromNativeSeparators(d)).fileName() }, { "destination", d }, { "status", "ok" } });
		return QJsonObject{ { "action", "copy" }, { "items", items }, { "items_truncated", cut }, { "total_files", 1569 } };
	};
	const QStringList flat{ PlanSummary::DestinationLines(copyPlan({ "C:\\x\\A\\1.pdf", "C:\\x\\AB\\2.pdf" }, true), true) };
	check(flat == QStringList{ "- Saved in `C:\\x`." }, "cut list: no numbers from the first page (got: " + flat.join(" | ") + ")");
	check(PlanSummary::DestinationLines(copyPlan({ "C:\\x\\1.pdf" }, false), true).value(0).startsWith("- 1 file (PDF 1): "), "a short copy still says where the files come from");
	const QJsonObject recyclePlan{ { "operation_type", "recycle" }, { "items", QJsonArray{
		QJsonObject{ { "source", "D:\\old\\setup.exe" }, { "status", "ok" } } } } };
	check(PlanSummary::DestinationLines(recyclePlan, true).value(0) == "- 1 file (EXE 1) from `D:\\old`", "recycle plans group by where the files come from");

	// blocked plans get concrete next steps matched on the reason.
	const QStringList ns{ PlanSummary::NextSteps({ "保存先の親フォルダが存在しません", "Part of a script folder: move the whole folder instead." }, true) };
	check(ns.size() == 2 && ns.value(0).startsWith("Choose a folder that exists") && ns.value(1).startsWith("Move the whole script folder"),
		"next steps follow the reasons (got: " + ns.join(" | ") + ")");
	check(PlanSummary::NextSteps({ "something unknown" }, false).size() == 1, "unknown reason still gets one next step");

	out.flush();
	return fails == 0 ? 0 : 1;
}
