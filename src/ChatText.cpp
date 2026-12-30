#include "ChatText.h"
#include "I18n.h"
#include "ResultTables.h"

#include <QJsonArray>
#include <QJsonDocument>
#include <QLocale>
#include <QMap>
#include <QRegularExpression>
#include <QStringList>

QString ChatText::Clip(const QString& s, int n)
{
	const QString t{ s.trimmed() };
	return t.size() <= n ? t : t.left(n) + QString(I18n::T(" …(+%1文字)")).arg(t.size() - n);
}

QString ChatText::ToolResultSummary(const QJsonObject& p)
{
	QStringList parts;
	if (p.contains("error")) parts << I18n::T("エラー: ") + p.value("error").toVariant().toString();
	if (p.contains("total_count")) parts << QString("total_count=%1").arg(p.value("total_count").toInt());
	if (p.value("items").isArray()) parts << QString("items=%1").arg(p.value("items").toArray().size());
	if (p.contains("group_count") && p.value("groups").isArray())
	{
		parts << QString("groups=%1").arg(p.value("group_count").toInt());
		if (p.contains("total_duplicate_files")) parts << QString("copies=%1").arg(p.value("total_duplicate_files").toInt());
		parts << QString("reclaimable=%1").arg(ResultTables::Bytes(p.value("total_reclaimable_bytes").toInteger()));
		if (p.value("skipped_project_or_app").toInt() > 0)
			parts << QString("skipped_proj=%1").arg(p.value("skipped_project_or_app").toInt());
		if (!p.value("complete").toBool(true)) parts << "complete=false";
	}
	else if (p.contains("total_alloc_bytes") && p.value("folders").isArray())
	{
		parts << QString("alloc=%1").arg(ResultTables::Bytes(p.value("total_alloc_bytes").toInteger()));
		parts << QString("files=%1").arg(p.value("total_files").toInteger());
		parts << QString("folders=%1").arg(p.value("folders").toArray().size());
		if (p.value("by_extension").isArray()) parts << QString("exts=%1").arg(p.value("by_extension").toArray().size());
	}
	else if (p.value("downloaded_installers").isArray() && p.value("archive_folder_pairs").isArray())
	{
		parts << QString("installers=%1").arg(p.value("downloaded_installers_total").toInt((int)p.value("downloaded_installers").toArray().size()));
		parts << QString("archives=%1").arg(p.value("archive_folder_pairs_total").toInt((int)p.value("archive_folder_pairs").toArray().size()));
		parts << QString("empty=%1").arg(p.value("empty_folders_total").toInt((int)p.value("empty_folders").toArray().size()));
		parts << QString("temp=%1").arg(p.value("old_temp_files_total").toInt((int)p.value("old_temp_files").toArray().size()));
	}
	if (p.contains("actionable_count")) parts << QString(I18n::T("実行可=%1 スキップ=%2 ブロック=%3"))
		.arg(p.value("actionable_count").toInt()).arg(p.value("skipped_count").toInt()).arg(p.value("blocked_count").toInt());
	if (p.contains("summary")) parts << Clip(p.value("summary").toString(), 200);
	if (parts.isEmpty()) parts << Clip(QString::fromUtf8(QJsonDocument(p).toJson(QJsonDocument::Compact)), 200);
	return parts.join(" · ");
}

// BUG-17(4): the model sometimes restates the result total wrongly (Chat #6: tool said 1563, answer said
// 1,633). Replace a count next to 件/hits/results/files/matches that is close to, but not equal to, the
// tool's total_count. Numbers far from the total (sub-counts, years, sizes) are left alone.
QString ChatText::FixReportedTotal(const QString& answer, int total)
{
	if (total < 10 || answer.isEmpty()) return answer;
	// Already states the right total: other nearby numbers are sub-counts, keep them.
	if (QString(answer).remove(',').contains(QRegularExpression(QStringLiteral("(?<!\\d)%1(?!\\d)").arg(total))))
		return answer;
	static const QRegularExpression re(QStringLiteral(
		"(\\d{1,3}(?:,\\d{3})+|\\d{2,})(\\s*(?:件|個|hits?\\b|results?\\b|files?\\b|matches\\b|items?\\b))"),
		QRegularExpression::CaseInsensitiveOption);
	QString out;
	qsizetype last = 0;
	auto it = re.globalMatch(answer);
	while (it.hasNext())
	{
		const auto m = it.next();
		const QString digits = m.captured(1);
		bool ok = false;
		const qlonglong n = QString(digits).remove(',').toLongLong(&ok);
		if (!ok || n == total || n < total * 0.75 || n > total * 1.25) continue;
		const QString fixed = digits.contains(',') ? QLocale(QLocale::English).toString(total) : QString::number(total);
		out += answer.mid(last, m.capturedStart(1) - last) + fixed;
		last = m.capturedEnd(1);
	}
	if (last == 0) return answer;
	return out + answer.mid(last);
}

// BUG-03: execute_plan / undo_operation return per-item "errors"; show the first few distinct reasons
// (grouped by the text after "file: ") so failures are never silent.
QString ChatText::FormatOpErrors(const QJsonObject& payload)
{
	const QJsonArray errs{ payload.value("errors").toArray() };
	if (errs.isEmpty()) return {};
	QStringList order;
	QMap<QString, int> counts;
	QMap<QString, QString> example;
	for (const auto& v : errs)
	{
		const QString e{ v.toString().trimmed() };
		if (e.isEmpty()) continue;
		const qsizetype sep{ e.indexOf(": ") };
		const QString reason{ sep > 0 ? e.mid(sep + 2) : e };
		if (!counts.contains(reason)) { order << reason; example[reason] = sep > 0 ? e.left(sep) : QString(); }
		counts[reason] += 1;
	}
	QString out;
	for (int i = 0; i < order.size() && i < 5; ++i)
	{
		const QString& r{ order[i] };
		out += "\n• " + (example[r].isEmpty() ? QString() : example[r] + ": ") + r;
		if (counts[r] > 1) out += QString(" (×%1)").arg(counts[r]);
	}
	if (order.size() > 5) out += QString("\n• … (%1)").arg(order.size() - 5);
	return out;
}

// True when the request is written in English (Latin letters, no kana / kanji): the このPC mode then
// answers in English. An English sentence about a Japanese keyword or folder ("find all files with 構造図") is English too.
// Japanese stays the default for everything else.
bool ChatText::LooksEnglish(const QString& text)
{
	static const QRegularExpression hiragana{ QString::fromUtf8("[ぁ-ゟ]") };
	static const QRegularExpression word{ R"((?<![A-Za-z0-9._\\/-])[a-z]{2,}(?![A-Za-z0-9_\\/-]|\.[a-z]))" };   // not parts of paths and file names
	static const QRegularExpression button{ "^(Save to|Folder name): " };   // the answer buttons
	if (button.match(text).hasMatch()) return true;
	if (!text.contains(hiragana) && text.count(word) >= 3) return true;
	bool latin{ false };
	for (QChar c : text)
	{
		const char16_t u{ c.unicode() };
		if ((u >= 0x3040 && u <= 0x30FF) || (u >= 0x3400 && u <= 0x9FFF) || (u >= 0xF900 && u <= 0xFAFF)
			|| (u >= 0xFF66 && u <= 0xFF9F))
			return false;
		if ((u >= 'a' && u <= 'z') || (u >= 'A' && u <= 'Z')) latin = true;
	}
	return latin;
}

// True when the text has any Latin or Japanese letters ("1", "#2", "OK!" -> only the latter).
bool ChatText::HasWordLetters(const QString& text)
{
	for (QChar c : text)
	{
		const char16_t u{ c.unicode() };
		if ((u >= 'a' && u <= 'z') || (u >= 'A' && u <= 'Z') || (u >= 0x3040 && u <= 0x30FF) || (u >= 0x3400 && u <= 0x9FFF)
			|| (u >= 0xF900 && u <= 0xFAFF) || (u >= 0xFF66 && u <= 0xFF9F))
			return true;
	}
	return false;
}
