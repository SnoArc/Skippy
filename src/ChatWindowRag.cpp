// ChatWindow: knowledge base (RAG) and normal chat.
#include "ChatWindow.h"
#include "AppConfig.h"
#include "I18n.h"
#include "Prompts.h"
#include "PromptText.h"
#include "PromptsEn.h"
#include "RagPanel.h"
#include "Memory.h"
#include "UserName.h"

#include <QJsonArray>
#include <QJsonObject>
#include <QMap>
#include <QRegularExpression>

// ------------------------------------------------------------------ RAG & Normal conversation

void ChatWindow::FormatRagParts(const QJsonArray& parts, QString& excerpts, QStringList& src)
{
	for (const QJsonValue& pv : parts)
	{
		QJsonObject part{ pv.toObject() };
		QString block;
		QStringList seen;
		int n{ 1 };
		QMap<QString, QList<QJsonObject>> byDoc;
		QStringList order;
		for (const QJsonValue& cv : part.value("chunks").toArray())
		{
			QJsonObject c{ cv.toObject() };
			QString id{ c.value("doc_id").toString() };
			if (!byDoc.contains(id)) order << id;
			byDoc[id] << c;
		}
		for (const QString& id : order)
		{
			const QJsonObject& first{ byDoc[id].first() };
			QString title{ first.value("doc_title").toString() };
			QString source{ first.value("source").toString() };
			block += "## " + title + (source.startsWith("http") ? " (" + source + ")" : QString()) + "\n";
			for (const QJsonObject& c : byDoc[id])
			{
				QStringList heads{ c.value("heading").toString().split(" > ", Qt::SkipEmptyParts) };
				QString where{ heads.mid(qMax(0, (int)heads.size() - 2)).join(" > ") };
				if (c.value("page").toInt() > 0) where += QString(" (p.%1)").arg(c.value("page").toInt());
				block += QString("[%1] %2\n%3\n\n").arg(n++).arg(where, PromptText::Inside(c.value("text").toString().trimmed()));
			}
			seen << title;
		}
		if (!block.isEmpty())
		{
			excerpts += QString("<doc_excerpts section=\"%1\">\n").arg(part.value("title").toString()) + block + "</doc_excerpts>\n\n";
			src << part.value("title").toString() + ": " + seen.join(", ");
		}
	}
}

void ChatWindow::OnContext(int id, const QJsonObject& ctx)
{
	Turn* t{ Find(id) };
	if (!t || t->state != TurnState::Searching) return;

	bool rag{ t->mode == ChatMode::Rag };
	QString excerpts, sources;

	if (rag && !ctx.value("relevant").toBool(true))
	{
		t->sources = I18n::T("検索対象: ") + m_ragAsked.join(" / ");
		t->answer = QString(I18n::T("**選択中のナレッジベースに関連する記載が見つかりませんでした。**\n\n"
			"検索対象: %1\n\n右側のパネルで別のセクションを選択して、もう一度お試しください。"))
			.arg(m_ragAsked.join(" / "));
		t->state = TurnState::NoRag;
		t->info = QString(I18n::T("関連度しきい値 %1 を超える一致なし（候補 %2件を除外）"))
			.arg(ctx.value("min_score").toDouble()).arg(ctx.value("dropped").toInt());
		Render(*t);
		SaveChat();
		SetBusyUi();
		return;
	}

	if (rag)
	{
		QStringList src;
		FormatRagParts(ctx.value("parts").toArray(), excerpts, src);
		if (excerpts.isEmpty()) excerpts = I18n::T("（選択資料に該当箇所なし）\n\n");
		sources = I18n::T("検索対象: ") + m_ragAsked.join(" / ")
			+ (src.isEmpty() ? QString() : "  ·  " + src.join("  ·  "));
	}
	t->sources = sources;

	LlmRequest req;
	req.provider = t->provider;
	req.model = t->model;
	req.effort = t->effort;
	req.system = rag ? QString::fromUtf8(I18n::English() ? PromptsEn::RagSystem : Prompts::RagSystem)
		: QString::fromUtf8(I18n::English() ? PromptsEn::NormalSystem
			: "あなたは、ユーザー個人の AI ハーネス（デスクトップアプリ）「Skippy」の中のアシスタントです。このアプリには通常チャット（このモード）、このPC（このパソコンのファイルの検索・整理・重複整理・不要ファイル整理。ユーザーが確認して実行する計画方式で、元に戻せます）、RAG（ナレッジベースからの回答）の 3 つのモードがあります。「このアプリ」について聞かれたら、あなた自身の環境ではなく「Skippy」について説明してください。分かりやすく簡潔に、ユーザーと同じ言語で回答してください。");
	req.system += UserName::Prompt(UserName::Get()) + Memory::Prompt() + ProjectPrompt(*t);
	req.purpose = rag ? I18n::T("RAG検索") : I18n::T("通常チャット");

	auto trimAnswer = [](const QString& a, int maxChars) -> QString
		{
			QString s{ a.trimmed() };
			if (s.size() <= maxChars) return s;
			int cut{ (int)s.lastIndexOf('\n', maxChars) };
			if (cut < maxChars / 2) cut = maxChars;
			return s.left(cut).trimmed() + I18n::T("\n… [過去の回答を省略]");
		};
	auto oneLineGist = [](const QString& a) -> QString
		{
			QString s{ a.simplified() };
			int dot{ (int)s.indexOf(QRegularExpression(R"([.。!?！？])")) };
			if (dot > 15 && dot < 150) return s.left(dot + 1);
			return s.left(140) + (s.size() > 140 ? "…" : "");
		};

	QList<const Turn*> allPrev;
	for (const Turn& h : m_turns)
	{
		if (h.id == id) break;   // 再試行 of an older question: later messages are not its context
		if (h.state == TurnState::Done && !h.answer.isEmpty()) allPrev.append(&h);
	}

	QString memoryBlock;
	if (allPrev.size() > 2)
	{
		QStringList lines;
		int budget{ 800 };
		for (qsizetype i{ allPrev.size() - 3 }; i >= 0; i--)   // the newest ones first: the room is for them
		{
			const Turn* h{ allPrev[i] };
			QString line{ QString("- Q: %1 → A: %2").arg(h->question.simplified().left(100), oneLineGist(h->AnswerText())) };
			if (budget - line.size() < 0) break;
			budget -= (int)line.size();
			lines.prepend(line);
		}
		if (!lines.isEmpty())
			memoryBlock = I18n::T("<conversation_memory>\nこれまでの会話の要約:\n")
				+ lines.join("\n") + "\n</conversation_memory>\n\n";
	}

	QList<const Turn*> recent{ allPrev.mid(qMax(0, (int)allPrev.size() - 2)) };
	for (const Turn* h : recent)
	{
		QString prevUser{ h->question };
		if (!h->docName.isEmpty())
			prevUser += QString(I18n::T("\n[添付資料: %1]")).arg(h->docName);
		req.messages.append({ "user", prevUser });
		req.messages.append({ "assistant", trimAnswer(h->AnswerText(), 1000) });
	}

	QString user;
	if (!memoryBlock.isEmpty()) user += memoryBlock;
	if (rag) user += excerpts;
	user += ProjectFilesFor(*t);
	if (!t->docText.isEmpty()) user += "<document file=\"" + t->docName + "\">\n" + PromptText::Inside(t->docText) + "</document>\n\n";
	user += (rag ? I18n::T("質問: ") : "") + t->question;

	req.messages.append({ "user", user });

	t->state = TurnState::Waiting;
	t->info = req.provider == "claude" ? I18n::T("Claude に送信しています…")
		: req.provider == "google" ? I18n::T("Google CLI に送信しています…")
		: I18n::T("llama.cpp（ローカル LLM）に送信しています…");
	Render(*t);
	m_llm.Send(id, req);
}
