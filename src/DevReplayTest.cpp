// Developer hook: Skippy.exe --test-replay <scenario.json> <out.json>
// Plays a whole chat without any AI or server: the answers of the AI and the results of the tools come from the scenario
// file. Writes what Skippy sent (AI messages, tool calls) and the resulting turns, so a change that must not alter the
// behaviour can be compared with tests/fixtures/replay/expected (see tests/run_replay.py). Needs SKIPPY_TEST_PROFILE.
//
// Scenario: { "language": "ja"|"en", "size": [w, h] (pictures only), "steps": [ step… ] }
//   { "ask": "question", "mode": "local", "provider": "claude", "llm": [answer…], "tools": [result…], "docs": [[name, text]…] }
//   { "op": "retry|execute|undo|refs|sweep|cancel_plan|page|act|pipeline|pipeline_plan|loose|sort_plan|history|history_undo|stop|reload|labels|claude_offer|claude_update|claude_later", … }
//     "labels" records the buttons of the start screen, of the folder question and of the saved searches as Qt shows them.
//   "shot": "name" on a step saves a picture of the window to %SKIPPY_TEST_SHOT%/name.png.
// llm answer: "text" or { "fail": "error" } or { "wait": true }.
// tool result: { "tool": "name", "result": {…} | "error": "…" | "wait": true, "progress": {…} }; "{HOME}" = the user folder.
#include "DevReplayTest.h"
#if !defined(NDEBUG) || defined(SKIPPY_DEV_TOOLS)
#include "ChatStore.h"
#include "ChatWindow.h"
#include "DocMerge.h"
#include "HistoryDialog.h"
#include "I18n.h"
#include "LlmClient.h"
#include "NasMcpClient.h"

#include <QAbstractButton>
#include <QComboBox>
#include <QApplication>
#include <QDir>
#include <QElapsedTimer>
#include <QEventLoop>
#include <QFile>
#include <QJsonArray>
#include <QJsonDocument>
#include <QMenu>
#include <QMessageBox>
#include <QPushButton>
#include <QRegularExpression>
#include <QSettings>
#include <QTimer>

namespace
{
	QJsonObject g_scenario;

	// Puts this PC's user folder in place of {HOME}. An AI answer is text with JSON inside: \ is written \\ there.
	QJsonValue WithHome(const QJsonValue& v, bool aiAnswer)
	{
		if (v.isString())
			return QString(v.toString()).replace("{HOME}", QString(QDir::homePath()).replace('/', aiAnswer ? "\\\\" : "\\"));
		if (v.isArray())
		{
			QJsonArray a;
			for (const QJsonValue& x : v.toArray()) a.append(WithHome(x, aiAnswer));
			return a;
		}
		if (!v.isObject()) return v;
		QJsonObject o;
		const QJsonObject in{ v.toObject() };
		for (auto it{ in.begin() }; it != in.end(); ++it) o.insert(WithHome(it.key(), false).toString(), WithHome(it.value(), aiAnswer || it.key() == "llm"));
		return o;
	}
}

struct DevReplayTest
{
	ChatWindow& w;
	QJsonArray events, llm, tools;
	QStringList system;
	QHash<int, int> seenMessages;
	QMessageBox::StandardButton answer{ QMessageBox::Yes };
	int open{ 0 };        // answers on their way
	bool held{ false };   // an answer that never comes ("wait")
	QStringList problems;

	explicit DevReplayTest(ChatWindow& win) : w(win) {}

	static QString KindOf(int reqId)
	{
		switch (RequestId::Of(reqId).kind)
		{
		case Req::Chat: return "chat";
		case Req::Execute: return "execute";
		case Req::Undo: return "undo";
		case Req::References: return "refs";
		case Req::Page: return "page";
		case Req::Plan: return "plan";
		case Req::LooseSort: return "loose";
		case Req::PipelineRun: return "pipeline";
		case Req::LocalStatus: return "status";
		case Req::LocalRefresh: return "refresh";
		case Req::LocalContentRefresh: return "content_refresh";
		case Req::HistoryList: return "history_list";
		case Req::HistoryUndo: return "history_undo";
		case Req::RulesCheck: return "rules";
		case Req::SortingList: return "sorting_list";
		case Req::TagsList: return "tags";
		case Req::Dashboard: return "dashboard";
		case Req::PipelineSave: return "pipeline_save";
		default: return "sorting_pipe";
		}
	}

	static int TurnOf(int reqId) { return RequestId::Of(reqId).turn; }

	static bool Wait(const std::function<bool()>& done, int ms)
	{
		QElapsedTimer t;
		t.start();
		while (!done())
		{
			if (t.elapsed() > ms) return false;
			QEventLoop loop;
			QTimer::singleShot(5, &loop, &QEventLoop::quit);
			loop.exec();
		}
		return true;
	}

	void OnSend(int id, const LlmRequest& req)
	{
		QJsonArray msgs;
		int& seen{ seenMessages[id] };
		for (int i{ seen }; i < req.messages.size(); i++)
			msgs.append(QJsonObject{ { "role", req.messages[i].role }, { "text", req.messages[i].text } });
		seen = (int)req.messages.size();
		events.append(QJsonObject{ { "send", QJsonObject{ { "turn", id }, { "provider", req.provider }, { "messages", (int)req.messages.size() },
			{ "new", msgs }, { "purpose", req.purpose } } } });
		if (!system.contains(req.system)) system << req.system;
		const QJsonValue a{ llm.isEmpty() ? QJsonValue("(no more answers in the scenario)") : llm.takeAt(0) };
		if (a.toObject().value("wait").toBool()) { held = true; return; }
		open++;
		QTimer::singleShot(0, &w, [this, id, a]
			{
				open--;
				if (a.isObject() && a.toObject().contains("fail")) { emit w.m_llm.Failed(id, a.toObject().value("fail").toString()); return; }
				emit w.m_llm.Finished(id, a.toString(), a.toObject().value("thinking").toString(), "replay");
			});
	}

	void OnCall(NasMcpClient& mcp, int reqId, const QString& tool, const QJsonObject& args)
	{
		const QString kind{ KindOf(reqId) };
		if (tool == "<cancel>")
		{
			if (!mcp.HasPendingRequest(reqId)) return;
			events.append(QJsonObject{ { "cancel", kind }, { "turn", TurnOf(reqId) } });
			held = false;
			open++;
			QTimer::singleShot(0, &w, [this, &mcp, reqId] { open--; mcp.TestReply(reqId, {}, "cancelled"); });
			return;
		}
		// Background checks of the header and the menus: always answered, never part of the comparison.
		if (kind == "status" || kind == "refresh" || kind == "content_refresh" || kind == "rules" || kind == "tags" || kind == "dashboard")
		{
			QTimer::singleShot(0, &w, [&mcp, reqId] { mcp.TestReply(reqId, {}); });
			return;
		}
		events.append(QJsonObject{ { "call", tool }, { "kind", kind }, { "turn", TurnOf(reqId) }, { "args", args } });
		if (tools.isEmpty()) problems << "no result in the scenario for " + tool;
		const QJsonObject r{ tools.isEmpty() ? QJsonObject{ { "error", "no result in the scenario" } } : tools.takeAt(0).toObject() };
		if (!r.value("tool").toString().isEmpty() && r.value("tool").toString() != tool)
			problems << QString("the scenario expected %1, Skippy called %2").arg(r.value("tool").toString(), tool);
		if (r.contains("progress")) QTimer::singleShot(0, &w, [&mcp, reqId, r] { mcp.TestProgress(reqId, r.value("progress").toObject()); });
		if (r.value("wait").toBool()) { held = true; return; }
		open++;
		QTimer::singleShot(0, &w, [this, &mcp, reqId, r] { open--; mcp.TestReply(reqId, r.value("result").toObject(), r.value("error").toString()); });
	}

	int IdOf(const QJsonObject& s) const
	{
		const int i{ s.value("turn").toInt() };
		return i >= 0 && i < w.m_turns.size() ? w.m_turns[i].id : -1;
	}

	void Step(const QJsonObject& s)
	{
		llm = s.value("llm").toArray();
		tools = s.value("tools").toArray();
		held = false;
		answer = s.value("answer").toString() == "no" ? QMessageBox::No : QMessageBox::Yes;
		events.append(QJsonObject{ { "step", s.contains("ask") ? s.value("ask") : s.value("op") } });
		const QString op{ s.value("op").toString() };
		auto select = [](QComboBox* box, const QString& v) { if (const int i{ box->findData(v) }; !v.isEmpty() && i >= 0) box->setCurrentIndex(i); };
		select(w.m_mode, s.value("mode").toString());
		if (s.contains("provider")) select(w.m_provider, s.value("provider").toString());
		if (s.contains("ask"))
		{
			Turn t;
			t.id = w.m_nextId++;
			t.question = s.value("ask").toString();
			t.mode = ChatModeFromString(s.value("mode").toString("local"));
			t.provider = s.value("provider").toString("claude");
			t.model = "test";
			t.docText = s.value("doc").toString();
			if (!t.docText.isEmpty()) t.docName = "doc.pdf";
			if (const QJsonArray docs{ s.value("docs").toArray() }; !docs.isEmpty())   // several files, as Send() does it
			{
				DocMerge::Files files;
				for (const QJsonValue& d : docs) files.append({ d.toArray()[0].toString(), d.toArray()[1].toString() });
				t.docName = DocMerge::Names(files);
				t.docText = DocMerge::Merge(files);
			}
			w.m_turns.append(t);
			w.AddBubbles(w.m_turns.last());
			w.Render(w.m_turns.last());
			w.SaveChat();
			w.SetBusyUi();
			w.Dispatch(w.m_turns.last());
		}
		else if (op == "retry") w.Retry(IdOf(s));
		else if (op == "execute") w.ExecuteNasPlan(IdOf(s));
		else if (op == "undo") w.UndoNasOp(IdOf(s));
		else if (op == "refs") w.UpdateNasRefs(IdOf(s));
		else if (op == "sweep") w.SweepEmptiedFolders(IdOf(s));
		else if (op == "cancel_plan") w.CancelNasPlan(IdOf(s));
		else if (op == "page") w.ChangeNasPage(IdOf(s), s.value("page").toInt());
		else if (op == "act")
		{
			for (const QJsonValue& v : s.value("keeps").toArray()) w.m_pendingDupKeeps << v.toString();
			w.ActSelectedNasResults(IdOf(s), s.value("action").toString(), s.value("paths").toVariant().toStringList());
		}
		else if (op == "pipeline") w.StartPipelineRun(s.value("preset").toString(), s.value("folder").toString(), s.value("stages").toArray(), s.value("label").toString());
		else if (op == "pipeline_plan") w.RequestPipelineOutputPlan(s.value("args").toObject(), s.value("question").toString());
		else if (op == "loose") w.StartLooseSort(s.value("question").toString());
		else if (op == "sort_plan")
		{
			QList<QPair<QString, QString>> items;
			for (const QJsonValue& v : s.value("items").toArray()) items.append({ v.toArray()[0].toString(), v.toArray()[1].toString() });
			w.SubmitSortingOrganizePlan(s.value("operation").toString(), items);
		}
		else if (op == "history") w.OpenHistory();
		else if (op == "history_undo") emit w.m_history->undoRequested(s.value("op_id").toString(), s.value("label").toString(), s.value("paths").toVariant().toStringList());
		else if (op == "stop") w.CancelCurrent();
		else if (op == "reload") { w.SaveChat(); w.OpenChat(w.m_chatId.isEmpty() ? QString() : Reopen()); }
		else if (op == "claude_offer") { w.m_newClaude = "9.9.9"; w.UpdateAiAvailability(); }   // as if a newer CLI was found
		else if (op == "claude_update") { if (w.m_claudeUpdate->isVisible()) w.m_claudeUpdate->click(); else problems << "no update offered"; }
		else if (op == "claude_later") { if (w.m_claudeLater->isVisible()) w.m_claudeLater->click(); else problems << "no update offered"; }
		else if (op == "labels") events.append(QJsonObject{ { "labels", Labels() } });
		else problems << "unknown step " + op;
		if (!Wait([this] { return open == 0 && (held || !w.Busy()); }, 15000)) problems << "still busy after 15 s: " + s.value("ask").toString(op);
		Wait([] { return false; }, 40);   // late follow-ups (message boxes, notes)
		if (!llm.isEmpty()) problems << QString("%1 AI answers were not used").arg(llm.size());
		if (!tools.isEmpty()) problems << QString("%1 tool results were not used").arg(tools.size());
	}

	// A single "&" is a shortcut mark that Qt does not show; "&&" is shown as "&".
	QJsonArray Labels()
	{
		QStringList texts;
		for (const QPushButton* b : w.m_quickChips) if (b->isVisible()) texts << b->text();
		for (const QPushButton* b : w.findChildren<QPushButton*>("choiceButton")) if (b->isVisible()) texts << b->text();
		QSettings().setValue("savedSearches", R"([{"name":"Plans & photos","mode":"local"}])");
		w.RebuildTagsMenu();
		texts << w.m_tagsMenu->title();
		for (const QAction* a : w.m_tagsMenu->actions())
		{
			if (a->text().contains("Plans")) texts << a->text();
			if (a->menu()) for (const QAction* sub : a->menu()->actions()) texts << sub->text();
		}
		static const QRegularExpression mark{ "&(.)" };
		QJsonArray shown;
		for (QString t : texts) shown.append(t.replace(mark, "\\1"));
		return shown;
	}

	// "shot": "name" on a step saves a picture of the window to %SKIPPY_TEST_SHOT%/name.png (pictures for the manuals).
	void Shot(const QString& name)
	{
		const QString dir{ qEnvironmentVariable("SKIPPY_TEST_SHOT") };
		if (name.isEmpty() || dir.isEmpty()) return;
		if (const QJsonArray size{ g_scenario.value("size").toArray() }; size.size() == 2) w.resize(size[0].toInt(), size[1].toInt());
		Wait([] { return false; }, qMax(400, g_scenario.value("shot_wait").toInt()));   // e.g. until the CLIs have answered
		if (!w.grab().save(dir + "/" + name + ".png")) problems << "picture not saved: " + name;
	}

	// OpenChat ignores the chat that is already open.
	QString Reopen()
	{
		const QString id{ w.m_chatId };
		w.ClearView();
		w.m_turns.clear();
		w.m_chatId.clear();
		return id;
	}

	static QByteArray Normalized(QString s)
	{
		const QString home{ QDir::homePath() };
		QString back{ home };
		back.replace('/', "\\");
		QString back2{ back };
		back2.replace("\\", "\\\\");
		QString back4{ back2 };
		back4.replace("\\", "\\\\");
		QString back8{ back4 };
		back8.replace("\\", "\\\\");
		for (const QString& h : { back8, back4, back2, back, home }) s.replace(h, "<HOME>", Qt::CaseInsensitive);
		static const QRegularExpression cloud{ R"(<HOME>([\\/]+)OneDrive[^\\/"]*[\\/]+(Documents|Desktop|Downloads))" };   // the same on every PC
		s.replace(cloud, "<HOME>\\1\\2");
		static const QRegularExpression clock{ R"((^|\\n|")\d\d:\d\d:\d\d  )" };
		s.replace(clock, "\\1");
		return s.toUtf8();
	}

	static void Run(ChatWindow& w, const QString& outPath)
	{
		static DevReplayTest t(w);
		w.NewChat();
		NasMcpClient::s_testCall = [](NasMcpClient& mcp, int reqId, const QString& tool, const QJsonObject& args) { t.OnCall(mcp, reqId, tool, args); };
		LlmClient::s_testSend = [](int id, const LlmRequest& req) { t.OnSend(id, req); };
		auto* boxes{ new QTimer(&w) };
		QObject::connect(boxes, &QTimer::timeout, &w, []
			{
				auto* box{ qobject_cast<QMessageBox*>(QApplication::activeModalWidget()) };
				if (!box) return;
				t.events.append(QJsonObject{ { "box", box->windowTitle() }, { "text", box->text() } });
				if (QAbstractButton* b{ box->button(t.answer) }) b->click(); else box->accept();
			});
		boxes->start(10);
		w.m_nextId = 1;
		for (const QJsonValue& s : g_scenario.value("steps").toArray())
		{
			t.Step(s.toObject());
			t.Shot(s.toObject().value("shot").toString());
		}
		w.SaveChat();
		QJsonObject chat;
		if (QFile f(ChatStore::ChatPath(w.m_chatId)); f.open(QIODevice::ReadOnly)) chat = QJsonDocument::fromJson(f.readAll()).object();
		chat.remove("created");
		const QJsonObject out{ { "problems", QJsonArray::fromStringList(t.problems) }, { "events", t.events }, { "chat", chat } };
		if (QFile f(outPath); f.open(QIODevice::WriteOnly)) f.write(Normalized(QString::fromUtf8(QJsonDocument(out).toJson())));
		// The instructions for the AI depend on this PC (date, organization profile): kept in a file of their own.
		if (QFile f(outPath + ".system.txt"); f.open(QIODevice::WriteOnly)) f.write(Normalized(t.system.join("\n\n=====\n\n")));
		ChatStore::DeleteChat(w.m_chatId);
		w.m_turns.clear();
		w.m_chatId.clear();
		QApplication::exit(t.problems.isEmpty() ? 0 : 1);
	}
};

void DevReplay::Run(ChatWindow& w, const QString& outPath) { DevReplayTest::Run(w, outPath); }

bool DevReplay::Arm(const QString& scenarioPath)
{
	if (qEnvironmentVariable("SKIPPY_TEST_PROFILE").isEmpty()) return false;
	QFile f(scenarioPath);
	if (!f.open(QIODevice::ReadOnly)) return false;
	QJsonParseError pe{};
	g_scenario = WithHome(QJsonDocument::fromJson(f.readAll(), &pe).object(), false).toObject();
	if (g_scenario.isEmpty()) { qWarning("%s: %s", qPrintable(scenarioPath), qPrintable(pe.errorString())); return false; }
	QSettings st;
	st.clear();
	st.setValue("uiLanguage", g_scenario.value("language").toString("ja"));
	st.setValue("provider", "claude");   // not a new user: no first-start window
	st.setValue("privatePathsHintShown", true);   // or a PC without private folders opens the settings and waits
	if (const QString name{ g_scenario.value("user_name").toString() }; !name.isEmpty()) st.setValue("userName", name);
	st.setValue("contentBlind", g_scenario.value("content_blind").toBool(true));
	st.setValue("allowContentSend", g_scenario.value("allow_content_send").toBool(true));
	if (const QString rag{ qEnvironmentVariable("SKIPPY_TEST_RAG") }; !rag.isEmpty()) st.setValue("sharedRagDir", rag);
	QDir(ChatStore::ChatsDir()).removeRecursively();
	NasMcpClient::s_testCall = [](NasMcpClient& mcp, int reqId, const QString& tool, const QJsonObject&)
		{
			if (tool != "<cancel>") QTimer::singleShot(0, &mcp, [&mcp, reqId] { mcp.TestReply(reqId, {}); });   // while the window starts
		};
	LlmClient::s_testSend = [](int, const LlmRequest&) {};
	return true;
}

#endif
