#include "ToolCalls.h"
#include "ToolJson.h"
#include "ToolTable.h"

#include <QJsonDocument>
#include <QRegularExpression>

ToolCalls::List ToolCalls::Read(const QString& answer, QStringList* rejected)
{
	// M11: look at EVERY code fence (a model may show an example block before the real call), and take the
	// first one that parses as a tool-call object; without fences, the outermost {...}.
	static const QRegularExpression fence{ R"(```(?:json)?\s*([\s\S]*?)```)", QRegularExpression::CaseInsensitiveOption };
	QStringList candidates;
	for (auto it{ fence.globalMatch(answer) }; it.hasNext(); ) candidates << it.next().captured(1).trimmed();
	// 8.13: an answer cut off inside its ```json block has no closing fence.
	if (answer.count("```") % 2 == 1)
	{
		const qsizetype open{ answer.lastIndexOf("```") };
		QString rest{ answer.mid(open + 3) };
		if (rest.startsWith("json", Qt::CaseInsensitive)) rest = rest.mid(4);
		candidates << rest.trimmed();
	}
	if (candidates.isEmpty())
	{
		QString t{ answer.trimmed() };
		int a{ (int)t.indexOf('{') }, b{ (int)t.lastIndexOf('}') };
		if (a >= 0 && b > a) candidates << t.mid(a, b - a + 1);
	}
	QJsonObject root;
	for (const QString& candidate : candidates)
	{
		QJsonParseError perr{};
		QJsonDocument doc{ QJsonDocument::fromJson(candidate.toUtf8(), &perr) };
		if (perr.error != QJsonParseError::NoError)
		{
			const QString repaired{ ToolJson::CloseMissingBrackets(candidate) };
			if (!repaired.isEmpty()) doc = QJsonDocument::fromJson(repaired.toUtf8(), &perr);
		}
		if (perr.error != QJsonParseError::NoError || !doc.isObject()) continue;
		const QJsonObject o{ doc.object() };
		// A "name" alone is any JSON (a package.json, a contact), not a call.
		if (o.contains("tool_calls") || o.contains("tool")
			|| (o.contains("name") && (o.contains("arguments") || o.contains("args") || Tools::Find(o.value("name").toString().trimmed())))) { root = o; break; }
	}
	if (root.isEmpty()) return {};

	List calls;
	if (root.value("tool_calls").isArray())
	{
		for (const QJsonValue& v : root.value("tool_calls").toArray())
		{
			QJsonObject c{ v.toObject() };
			QString name{ c.value("name").toString().trimmed() };
			if (name.isEmpty()) name = c.value("tool").toString().trimmed();
			if (!Tools::AiMay(name)) { if (rejected && !name.isEmpty()) *rejected << name; continue; }
			QJsonObject args{ c.value("arguments").isObject() ? c.value("arguments").toObject() : c.value("args").toObject() };
			calls.append({ name, args });
		}
	}
	else if (root.contains("tool") || root.contains("name"))
	{
		QString name{ root.value("name").toString().trimmed() };
		if (name.isEmpty()) name = root.value("tool").toString().trimmed();
		if (Tools::AiMay(name))
		{
			QJsonObject args{ root.value("arguments").isObject() ? root.value("arguments").toObject() : root.value("args").toObject() };
			calls.append({ name, args });
		}
		else if (rejected && !name.isEmpty()) *rejected << name;
	}
	return calls;
}

QString ToolCalls::WithoutBlocks(QString answer)
{
	static const QRegularExpression block{ R"(```(?:json)?\s*\{(?:(?!```)[\s\S])*?"tool_calls"(?:(?!```)[\s\S])*?\}\s*```)", QRegularExpression::CaseInsensitiveOption };
	return answer.remove(block).trimmed();
}

bool ToolCalls::ClaimsPlan(const QString& answer)
{
	static const QRegularExpression claimsPlan{ R"(plan (has been |was )?created|plan created|計画を作成しました|計画が作成|計画を作りました|移動計画を作成)",
		QRegularExpression::CaseInsensitiveOption };
	return claimsPlan.match(answer).hasMatch();
}

bool ToolCalls::AsksTransfer(const QString& question)
{
	static const QRegularExpression transferIntent{ R"(\b(move|copy|put|place|save|store|organi[sz]e|sort)\b|移動|移して|コピー|入れ|保存|整理|まとめ)",
		QRegularExpression::CaseInsensitiveOption };
	return transferIntent.match(question).hasMatch();
}

ToolCalls::Tags ToolCalls::TakeTags(QString& text)
{
	static const QRegularExpression rowsTag{ R"(\s*\[\[\s*rows?\s*:\s*([#0-9,、\s]*)\]\]\s*)", QRegularExpression::CaseInsensitiveOption };
	static const QRegularExpression choicesTag{ R"(\s*\[\[\s*choices?\s*:\s*([^\]]*)\]\]\s*)", QRegularExpression::CaseInsensitiveOption };
	static const QRegularExpression num{ R"(\d+)" };
	Tags tags;
	for (auto it{ rowsTag.globalMatch(text) }; it.hasNext(); )
	{
		const auto m{ it.next() };
		for (auto n{ num.globalMatch(m.captured(1)) }; n.hasNext(); )
		{
			const int v{ n.next().captured(0).toInt() };
			if (v > 0 && tags.bestRows.size() < 20 && !tags.bestRows.contains(v)) tags.bestRows.append(v);
		}
	}
	if (rowsTag.match(text).hasMatch()) text = text.replace(rowsTag, "\n").trimmed();
	if (const auto m{ choicesTag.match(text) }; m.hasMatch())
	{
		for (const QString& part : m.captured(1).split('|', Qt::SkipEmptyParts))
		{
			QString c{ part.trimmed() };
			if (!c.startsWith("\\\\")) c.replace("\\\\", "\\");   // "Documents\\X" written as in JSON
			if (!c.isEmpty() && tags.choices.size() < 6 && !tags.choices.contains(c)) tags.choices << c;
		}
		text = text.replace(choicesTag, "\n").trimmed();
	}
	return tags;
}

QStringList ToolCalls::FolderChoices(const QString& answer, bool english)
{
	static const QRegularExpression asks{ QString::fromUtf8(
		R"(\b(where|which (folder|place|location))\b[^.?!\n]*\b(save|copy|copied|put|move|store|go)\b[^?\n]*\?)"
		R"(|\b(should|shall) I (create|use|save|copy)\b[^?\n]*[\\/][^?\n]*\?)"
		R"(|(どこ|どの(場所|フォルダ)|どちらのフォルダ)[^。？?\n]*(保存|コピー|移動|入れ)[^。？?\n]*(？|\?|か。)|(保存先|コピー先|移動先)[^。？?\n]*(どこ|どちら|どの|どう)[^。？?\n]*(？|\?|か。))"),
		QRegularExpression::CaseInsensitiveOption };
	// Several questions at once: a button would answer only one of them.
	if (!asks.match(answer).hasMatch() || answer.count('?') + answer.count(QChar(0xFF1F)) > 1) return {};
	QStringList out;
	// The folder the answer itself proposes, if it names one.
	static const QRegularExpression path{ R"(`([A-Za-z]:[\\/][^`\n<>|]+)`)" };
	if (const auto m{ path.match(answer) }; m.hasMatch())
	{
		QString p{ QString(m.captured(1)).replace('/', '\\').trimmed() };
		while (p.size() > 3 && p.endsWith('\\')) p.chop(1);
		out << p + (english ? " (suggested)" : QString::fromUtf8("（おすすめ）"));
	}
	out << (english ? QStringList{ "Documents", "Desktop" } : QStringList{ QString::fromUtf8("ドキュメント"), QString::fromUtf8("デスクトップ") }) << "@browse";
	return out;
}
