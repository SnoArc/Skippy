#include "DocMerge.h"

#include <QRegularExpression>
#include <QStringList>

namespace
{
	const QRegularExpression& PageRe()
	{
		static const QRegularExpression re{ R"(^=== p\.(\d+) \(([^)]*)\)(?: — ([^\r\n]+))? ===\r?$)", QRegularExpression::MultilineOption };
		return re;
	}
	const QString Note{ "（複数の資料をまとめています。" };
}

QString DocMerge::Names(const Files& files)
{
	QStringList names;
	for (const auto& [name, text] : files) names << name;
	return names.join("、");
}

QString DocMerge::Merge(const Files& files)
{
	if (files.isEmpty()) return {};
	if (files.size() == 1) return files.first().second;
	QString out;
	QStringList ranges;
	int page{ 0 };
	for (const auto& [name, text] : files)
	{
		const int first{ page + 1 };   // a text of an earlier merge gets new page numbers
		QList<QRegularExpressionMatch> heads;
		for (auto it{ PageRe().globalMatch(text) }; it.hasNext();) heads << it.next();
		if (heads.isEmpty()) out += QString("=== p.%1 (text) — ").arg(++page) + name + " ===\n" + text.trimmed() + "\n\n";
		else if (const QString before{ text.left(heads.first().capturedStart()).trimmed() }; !before.isEmpty() && !before.startsWith(Note)) out += name + ":\n" + before + "\n\n";
		for (int i{ 0 }; i < heads.size(); i++)
		{
			const auto& h{ heads[i] };
			const int body{ (int)h.capturedEnd() }, end{ i + 1 < heads.size() ? (int)heads[i + 1].capturedStart() : (int)text.size() };
			const QString origin{ h.captured(3).isEmpty() ? name + " p." + h.captured(1) : h.captured(3) };
			out += QString("=== p.%1 (").arg(++page) + h.captured(2) + ") — " + origin + " ===\n" + text.mid(body, end - body).trimmed() + "\n\n";
		}
		ranges << name + (page > first ? QString(" = p.%1〜%2").arg(first).arg(page) : QString(" = p.%1").arg(first));
	}
	return Note + "ページは通し番号で、「—」の後が資料名とその資料のページです: " + ranges.join("、")
		+ "。引用するときは資料名とその資料のページを書いてください）\n\n" + out;
}
