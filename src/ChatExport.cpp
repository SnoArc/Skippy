#include "ChatExport.h"
#include "I18n.h"

#include <QJsonArray>
#include <QLocale>
#include <QRegularExpression>

namespace
{
	QString ResultList(const QJsonObject& results)
	{
		const QJsonArray items{ results.value("items").toArray() };
		QStringList lines;
		int number{ ResultRowOffset(results) };
		for (const QJsonValue& v : items)
		{
			const QJsonObject o{ v.toObject() };
			number++;
			QString path{ o.value("path").toString() };
			for (const char* other : { "source", "file", "name" })
				if (path.isEmpty()) path = o.value(other).toString();
			if (!path.isEmpty()) lines << QString("#%1  %2").arg(number).arg(path);
		}
		if (lines.isEmpty()) return {};
		const int total{ results.value("total_count").toInt() };
		QString head{ results.value("title").toString().simplified() };
		if (total > lines.size()) head += QString(I18n::T("（全 %1 件のうち、表示していた %2 件）")).arg(total).arg(lines.size());
		return (head.trimmed().isEmpty() ? QString() : head.trimmed() + "\n") + lines.join('\n');
	}

	QString PlanList(const Turn& t)
	{
		QStringList lines;
		for (const QJsonValue& v : t.nasPlan.value("items").toArray())
		{
			const QJsonObject o{ v.toObject() };
			const QString from{ o.value("source").toString() }, to{ o.value("destination").toString() };
			if (!from.isEmpty() || !to.isEmpty()) lines << from + (to.isEmpty() ? QString() : (from.isEmpty() ? "" : "  →  ") + to);
		}
		if (lines.isEmpty()) return {};
		const int total{ t.nasPlan.value("total_planned_items").toInt((int)lines.size()) };
		if (total > lines.size()) lines << QString(I18n::T("… ほか %1 件")).arg(total - lines.size());
		return lines.join('\n');
	}

	QString AiName(const Turn& t)
	{
		if (t.provider == "claude") return "Claude";
		if (t.provider == "google") return "Google";
		if (t.provider == "llama") return I18n::T("この PC の AI");
		if (t.provider == "copilot") return "Copilot";   // chats from before 2026-12-30
		return "AI";
	}
}

QString ChatExport::OldRecord(const Turn& t)
{
	QStringList out{ ResultList(t.nasResults), PlanList(t) };
	if (!t.nasPlan.isEmpty() && !t.nasOpSummary.isEmpty()) out << I18n::T("結果: ") + t.nasOpSummary;
	out.removeAll(QString());
	return out.join("\n\n");
}

QList<ChatExport::Part> ChatExport::Parts(const QString& title, const QDateTime& created, const QList<Turn>& turns)
{
	QList<Part> out;
	auto add = [&out](Kind k, const QString& s) { if (!s.trimmed().isEmpty()) out << Part{ k, s.trimmed() }; };
	add(Kind::Title, title.simplified());
	add(Kind::Info, QString(I18n::T("Skippy · 開始 %1 · 質問 %2 件"))
		.arg(QLocale().toString(created, QLocale::ShortFormat)).arg(turns.size()));
	int n{ 0 };
	for (const Turn& t : turns)
	{
		n++;
		add(Kind::Head, QString(I18n::T("質問 %1")).arg(n));
		add(Kind::Text, t.question);
		if (!t.docName.isEmpty()) add(Kind::Info, I18n::T("添付資料: ") + t.docName);
		add(Kind::Head, QString(I18n::T("回答 %1（%2）")).arg(n).arg(AiName(t)));
		add(Kind::Markdown, t.AnswerText());
		if (t.answer.trimmed().isEmpty() && t.error.isEmpty() && t.nasResults.value("items").toArray().isEmpty() && t.nasPlan.isEmpty())
			add(Kind::Info, I18n::T("（回答はありません）"));
		if (!t.error.isEmpty()) add(Kind::Text, I18n::T("エラー: ") + t.error);
		add(Kind::Info, t.sources);
		add(Kind::Text, ResultList(t.nasResults));
		if (!t.nasPlan.isEmpty())
		{
			add(Kind::Text, PlanList(t));
			const bool ran{ t.nasPlanState == "done" || t.nasPlanState == "undone" || t.nasPlanState == "cancelled" || t.nasPlanState == "error" };
			if (!t.nasOpSummary.isEmpty()) add(Kind::Text, I18n::T("結果: ") + t.nasOpSummary);
			else if (!ran) add(Kind::Info, I18n::T("（この計画は実行されていません）"));
		}
	}
	return out;
}

QString ChatExport::PlainText(const QList<Part>& parts)
{
	QStringList out;
	for (const Part& p : parts)
	{
		switch (p.kind)
		{
		case Kind::Title: out << p.text + "\n" + QString(40, '='); break;
		case Kind::Head: out << "\n■ " + p.text; break;
		default: out << p.text; break;
		}
	}
	return out.join("\n\n").replace("\n\n\n", "\n\n") + "\n";
}

QString ChatExport::FileName(const QString& title)
{
	static const QRegularExpression bad{ R"([\\/:*?"<>|\x00-\x1f]+)" };
	QString s{ QString(title).replace(bad, " ").simplified().left(60).trimmed() };
	while (s.endsWith('.') || s.endsWith(' ')) s.chop(1);
	return s.isEmpty() ? QString("chat") : s;
}
