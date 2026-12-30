#include "ChatHistory.h"
#include "ChatText.h"
#include "I18n.h"

#include <QDir>
#include <QJsonDocument>
#include <QRegularExpression>
#include <algorithm>

using namespace ChatHistory;
using namespace ChatText;

int ChatHistory::IndexOf(const QList<Turn>& turns, int id)
{
	for (int i{ 0 }; i < turns.size(); i++)
		if (turns[i].id == id) return i;
	return (int)turns.size();
}

QString ChatHistory::PlanMemory(const Turn& h, int maxPaths)
{
	const QJsonObject& p{ h.nasPlan };
	QString line{ QString("action=%1, items=%2, state=%3")
		.arg(p.value("action").toString(p.value("operation_type").toString()))
		.arg(p.value("total_planned_items").toInt((int)p.value("items").toArray().size()))
		.arg(h.nasPlanState.isEmpty() ? QString("pending") : h.nasPlanState) };
	if (!h.nasOpId.isEmpty()) line += ", op=" + h.nasOpId;
	if (!p.value("destination_root").toString().isEmpty()) line += ", destination_root=" + p.value("destination_root").toString();
	if (!h.nasOpSummary.isEmpty()) line += ", result=" + h.nasOpSummary.simplified().left(160);
	QStringList moved;
	int okCount{ 0 };
	for (const QJsonValue& v : p.value("items").toArray())
	{
		const QJsonObject it{ v.toObject() };
		if (it.value("status").toString() != "ok" || it.value("destination").toString().isEmpty()) continue;
		if (++okCount <= maxPaths) moved << it.value("source").toString() + " -> " + it.value("destination").toString();
	}
	if (!moved.isEmpty())
		line += "; paths: " + moved.join(" | ") + (okCount > maxPaths ? QString(" | (+%1 more)").arg(okCount - maxPaths) : QString());
	return line;
}

Context ChatHistory::Before(const QList<Turn>& turns, const Turn& t)
{
	Context c;
	// Include up to the last 2 completed turns so follow-ups ("それらを C:\Temp にコピーして") work naturally.
	// Only turns of the same mode, so result tables and tool hints stay in このPC.
	QList<const Turn*> prev;
	for (const Turn& h : turns)
	{
		if (h.id == t.id) break;   // 再試行 of an older question: later messages are not its context
		if (h.mode == t.mode && h.state == TurnState::Done && !h.answer.isEmpty()) prev.append(&h);
	}
	// What the user said before those two turns still counts (it asked for the file type and the year folders again).
	if (prev.size() > 2)
	{
		QStringList earlier;
		for (qsizetype i{ std::max<qsizetype>(0, prev.size() - 8) }; i < prev.size() - 2; i++)
			if (prev[i]->provider != "llama" || t.provider == "llama")   // questions to the local AI stay on this PC
				earlier << "- " + prev[i]->question.simplified().left(300);
		if (!earlier.isEmpty())
			c.notes << "<earlier_requests> (what the user wrote before in this chat, oldest first; use what still belongs to the current request)\n"
				+ earlier.join("\n") + "\n</earlier_requests>";
		prev = prev.mid(prev.size() - 2);
	}
	// BUG-07: search/table hints go into the NEW user message (not into past assistant turns), and past
	// instant plan summaries are replaced by a factual note, so local models never learn to imitate
	// plan cards or bracketed metadata in prose instead of emitting tool calls.
	for (const Turn* h : prev)
	{
		c.messages.append({ "user", h->question });
		QString ans{ h->answer.trimmed() };
		if (ans.size() > 1400) ans = ans.left(1400) + "\n…";
		if (!h->nasPlan.isEmpty())
			ans = QString("(The app showed a plan card returned by a plan_* tool call: %1)").arg(PlanMemory(*h, 20));
		// The buttons are not part of the answer text, but "yes" means the suggested one.
		else if (!h->choices.isEmpty()) ans += "\n[[choices: " + h->choices.join(" | ") + "]]";
		QString hint;
		// Include the active search filter + numbered table items so follow-ups ("2015年以降に絞って", "全部コピーして", "#1をコピー") work seamlessly.
		const QString qTool{ h->nasResults.value("query_tool").toString() };
		if (!qTool.isEmpty())
		{
			QString argsJson{ QString::fromUtf8(QJsonDocument(h->nasResults.value("query_args").toObject()).toJson(QJsonDocument::Compact)) };
			hint += QString(I18n::T("\n\n[Previous search / 直前の検索条件 (reusable for narrowing or plan_local_results): tool=%1, total=%2, args=%3]"))
				.arg(qTool).arg(h->nasResults.value("total_count").toInt()).arg(argsJson);
		}
		// a follow-up ("also drop ceiling plans", "split those into 4") reuses the same run.
		if (!h->nasResults.value("run_id").toString().isEmpty())
			hint += QString(I18n::T("\n\n[Previous pipeline run / 直前のパイプライン実行: run_id=%1 — run_pipeline action=\"refine\" で条件を変更、plan_pipeline_output で出力計画]"))
				.arg(h->nasResults.value("run_id").toString());
		const QJsonArray prevItems{ h->nasResults.value("items").toArray() };
		if (!prevItems.isEmpty())
		{
			const int offset{ ResultRowOffset(h->nasResults) };
			QStringList tbl;
			// BUG-08: keep the whole page (up to 50) so source_indices never silently drops rows.
			for (int i{ 0 }; i < prevItems.size() && i < 50; i++)
			{
				QJsonObject it{ prevItems[i].toObject() };
				tbl << QString("#%1 %2 (%3, %4)")
					.arg(offset + i + 1)
					.arg(it.value("name").toString(), it.value("type").toString(), it.value("modified").toString().left(10));
			}
			hint += I18n::T("\n\n[Result table shown / 現在表示中の検索結果テーブル（個別指定時は source_indices で番号指定可）]\n") + tbl.join("\n");
		}
		if (!hint.isEmpty()) c.notes << hint.trimmed();
		c.messages.append({ "assistant", ans });
	}

	// U12 operation memory: every executed/undone operation of this chat (not only the last 2 turns),
	// so "where did X go?" is answered from facts, not from a fresh search. Capped: last 10 ops x 8 paths.
	// Later operations are included on 再試行 too: they say where the files are now.
	{
		QStringList ops;
		for (const Turn& h : turns)
			if (h.id != t.id && h.mode == t.mode && !h.nasOpId.isEmpty() && !h.nasPlan.isEmpty())
				ops << "- " + PlanMemory(h, 8);
		if (ops.size() > 10) ops = ops.mid(ops.size() - 10);
		if (!ops.isEmpty())
			c.notes.prepend("<session_operations> (file operations already executed in this chat; state=done means the files ARE at the new paths)\n"
				+ ops.join("\n") + "\n</session_operations>");
	}
	return c;
}

QString ChatHistory::SearchContext(const QList<Turn>& turns, int currentTurnId)
{
	QList<const Turn*> prev;
	for (const Turn& h : turns)
	{
		if (h.id == currentTurnId) break;
		if ((h.state == TurnState::Done || h.state == TurnState::NoRag) && !h.question.isEmpty())
			prev.append(&h);
	}
	if (prev.isEmpty()) return {};
	while (prev.size() > 2) prev.removeFirst();

	QStringList parts;
	for (const Turn* h : prev)
	{
		parts << h->question.simplified().left(90);
		if (!h->docName.isEmpty()) parts << h->docName;
	}
	const QString& lastSrc{ prev.last()->sources };
	int sep{ (int)lastSrc.indexOf("·") };
	if (sep >= 0)
	{
		QString docs{ lastSrc.mid(sep + 1).simplified().left(80) };
		if (!docs.isEmpty()) parts << docs;
	}
	return parts.join(" | ").left(220);
}

// U12: a reply like "1" or "#2" has no letters, so it keeps the language of the previous question.
bool ChatHistory::IsEnglish(const QList<Turn>& turns, const Turn& t)
{
	if (HasWordLetters(t.question)) return LooksEnglish(t.question);
	for (int i{ IndexOf(turns, t.id) - 1 }; i >= 0; i--)
		if (HasWordLetters(turns[i].question)) return LooksEnglish(turns[i].question);
	return false;
}
