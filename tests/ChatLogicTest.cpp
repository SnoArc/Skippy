// Checklist C6: the parts of the chat that decide what the AI gets and which files its answer means. No window, no server.
// Usage: ChatLogicTest (no arguments).
#include "Check.h"
#include "ChatHistory.h"
#include "ChatText.h"
#include "Commands.h"
#include "DocMerge.h"
#include "Memory.h"
#include "PlanText.h"
#include "PromptText.h"
#include "SlashCommand.h"
#include "TextParts.h"
#include "ToolArgs.h"
#include "ToolCalls.h"
#include "UserName.h"

#include <QCoreApplication>
#include <QJsonDocument>

using namespace ResultTables;

namespace
{
	Check check;

	QJsonObject Obj(const char* json)
	{
		QJsonParseError e{};
		const QJsonDocument d{ QJsonDocument::fromJson(QByteArray(json), &e) };
		if (!d.isObject()) check(false, QString("test data: ") + e.errorString() + ": " + json);
		return d.object();
	}
	QString Text(const QJsonObject& o) { return QString::fromUtf8(QJsonDocument(o).toJson(QJsonDocument::Compact)); }

	QJsonObject Found(const QStringList& paths, const char* snapshot = "", int page = 1, int pageSize = 50, int total = 0)
	{
		QJsonArray items;
		for (const QString& p : paths) items.append(QJsonObject{ { "path", p }, { "name", p.section('\\', -1) } });
		return { { "items", items }, { "snapshot_id", snapshot }, { "page", page }, { "page_size", pageSize }, { "total_count", total ? total : (int)paths.size() }, { "page_count", 9 } };
	}

	// One question and what its tools showed.
	struct Table
	{
		Turn turn;
		Numbering n;
		RowMap rows;
		Shown shown;

		explicit Table(int id) { turn.id = id; turn.mode = ChatMode::Local; turn.state = TurnState::Done; }
		Table& Add(const char* tool, const QJsonObject& payload, const QJsonObject& args = {}, int generation = 1)
		{
			shown = Show(Step{ tool, args, payload, generation }, turn.nasResults, n, rows);
			return *this;
		}
	};

	QString PathOf(const QList<Turn>& turns, const RowCache& cache, int number, int last = 99)
	{
		RowRef r;
		return Resolve(turns, last, cache, ChatMode::Local, number, &r) ? r.path : QString("-");
	}

	void RowNumbers()
	{
		// Two searches in one answer: one table, numbers go on, a file found twice keeps its number.
		Table t(1);
		t.Add("search_local", Found({ "C:\\a", "C:\\b" }, "s1")).Add("search_local", Found({ "C:\\B", "C:\\c" }, "s2"));
		RowCache cache{ { 1, t.rows } };
		check(t.turn.nasResults.value("items").toArray().size() == 3, "same file of two searches is one row");
		check(t.shown.aiItems[0].toObject().value("_row").toInt() == 2 && t.shown.aiItems[1].toObject().value("_row").toInt() == 3, "the AI gets the numbers of the merged table");
		check.Same(PathOf({ t.turn }, cache, 3), "C:\\c", "#3 is the new row of the second search");
		check(t.rows.value(3).snapshotId == "s2" && t.rows.value(3).snapshotIndex == 2, "#3 is row 2 of the server's second list");

		// A table of another kind starts after the last number.
		t.Add("search_local", Found({ "C:\\Proj" }, "s3"), { { "kind", "projects" } });
		cache[1] = t.rows;
		check(ResultRowOffset(t.turn.nasResults) == 3, "the next table starts at #4");
		check.Same(PathOf({ t.turn }, cache, 4), "C:\\Proj", "#4 is the project");
		check.Same(PathOf({ t.turn }, cache, 1), "C:\\a", "#1 still means the file the AI saw first");

		// Pages.
		Table p(2);
		const QJsonObject q{ { "name_contains", "x" } };
		p.Add("search_local", Found({ "D:\\1", "D:\\2" }, "", 1, 2, 5), q);
		QJsonObject page2{ q }; page2.insert("page", 2);
		p.Add("search_local", Found({ "D:\\3", "D:\\4" }, "", 2, 2, 5), page2);
		cache.insert(2, p.rows);
		check.Same(PathOf({ p.turn }, cache, 3), "D:\\3", "page 2 starts at #3");
		check.Same(PathOf({ p.turn }, cache, 1), "D:\\1", "#1 of page 1 is still known");

		// A shorter new table: its old numbers past the end are gone.
		RowMap m;
		CacheRows(m, 1, Found({ "a", "b", "c" }));
		CacheRows(m, 1, Found({ "d" }));
		check(m.size() == 1 && m.value(1).path == "d", "no rows of the replaced table are left");

		// Rows of an old chat (NAS mode) are never used; an older question never sees a later table.
		const QList<Turn> both{ t.turn, p.turn };
		Turn old{ p.turn };
		old.mode = ChatMode::Normal; old.oldMode = "nas";
		check.Same(PathOf({ t.turn, old }, cache, 2), "C:\\b", "このPC number in a chat with a later table of the old NAS mode");
		check.Same(PathOf(both, cache, 2, 0), "C:\\b", "a retried question does not use a table that came later");
		check.Same(PathOf(both, cache, 77), "-", "a number that was never shown");
		Table small(5);
		small.Add("search_local", Found({ "E:\\x" }, "s9"));
		RowCache with{ cache };
		with.insert(5, small.rows);
		check.Same(PathOf({ t.turn, p.turn, small.turn }, with, 3), "D:\\3", "a number of the table before this one");
		check.Same(PathOf({ t.turn, small.turn, p.turn, small.turn }, with, 4, 1), "C:\\Proj", "the question before it counts, not the later one");
		Table two(6);
		two.Add("search_local", Found({ "F:\\1", "F:\\2" }, "s8"));
		with.insert(6, two.rows);
		Turn none; none.id = 7; none.mode = ChatMode::Local;
		check.Same(PathOf({ t.turn, two.turn, none }, with, 3), "-", "never a table older than the last one");
		check.Same(PathOf({ t.turn, two.turn, none }, with, 2), "F:\\2", "the last table is used when the new question has none");

		// After a restart there is no cache: the numbers come from the saved table.
		check.Same(PathOf({ p.turn }, {}, 4), "D:\\4", "saved chat: #4 is on the shown page");
		check.Same(PathOf({ p.turn }, {}, 1), "-", "saved chat: a page that is not shown is not guessed");

		// 0 hits in file text, found by name instead.
		Table name(3);
		name.Add("search_local_content", QJsonObject{ { "items", QJsonArray{} }, { "total_count", 0 }, { "name_matches_instead", Found({ "C:\\議事録.docx" }) } });
		check(name.shown.nameRows && name.rows.value(1).path == "C:\\議事録.docx", "rows found by name are numbered like the table");
	}

	void RowArguments()
	{
		Table t(1);
		t.Add("search_local", Found({ "C:\\a", "C:\\b" }, "s1", 1, 50, 2), {}, 7);
		const QList<Turn> turns{ t.turn };
		const RowCache cache{ { 1, t.rows } };
		auto fill = [&](const char* tool, const char* json, int generation, QString* error)
			{
				QJsonObject a{ Obj(json) };
				*error = ToolArgs::FillRows(tool, a, ToolArgs::Rows{ turns, 0, cache, ChatMode::Local, generation });
				return Text(a);
			};
		QString e;
		check.Same(fill("plan_move", R"({"source_indices":[2],"snapshot_id":"made up","destination_dir":"D:\\x"})", 7, &e),
			R"({"destination_dir":"D:\\x","snapshot_id":"s1","source_indices":[2]})", "numbers go to the server that made the list");
		check.Same(fill("plan_move", R"({"source_indices":[2],"destination_dir":"D:\\x"})", 8, &e),
			R"({"destination_dir":"D:\\x","sources":["C:\\b"]})", "after a server restart the exact path is used");
		{
			Table now(2);
			now.Add("search_local", Found({ "E:\\one" }, "s2"), {}, 7);
			const QList<Turn> chat{ t.turn, now.turn };
			const RowCache rows{ { 1, t.rows }, { 2, now.rows } };
			auto ask = [&](const char* tool, const char* json) { QJsonObject a{ Obj(json) }; const QString why{ ToolArgs::FillRows(tool, a, ToolArgs::Rows{ chat, 1, rows, ChatMode::Local, 7 }) }; return why.isEmpty() ? Text(a) : why; };
			check(ask("plan_move", R"({"source_indices":[1,2]})").contains("#2"), "one plan never mixes the rows of two tables");
			check(ask("plan_organize", R"({"buckets":[{"folder":"P","source_indices":[1]},{"folder":"Q","source_indices":[2]}]})").contains("#2"), "groups neither");
			check(ask("plan_move", R"({"source_indices":[2]})").contains("\"source_indices\":[2]"), "a row of the table before it alone is fine");
			check(ask("read_text_preview", R"({"source_indices":[]})").contains("{}"), "an empty list of rows");
		}
		{
			QJsonObject a{ { "destination", QString::fromUtf8("ピクチャ\\2026") } };
			ToolArgs::FillStandardFolders(a, { "C:/D", "C:/T", "C:/L", "C:/P" });
			check.Same(a.value("destination").toString(), "C:/P/2026", "the pictures folder");
		}
		fill("plan_move", R"({"source_indices":[1,9,5]})", 7, &e);
		check(e.contains("#5, #9"), "unknown numbers stop the call and are named");
		check.Same(fill("plan_move", R"({"source_indices":["#2","1"],"destination_dir":"D:\\x"})", 7, &e),
			R"({"destination_dir":"D:\\x","snapshot_id":"s1","source_indices":[2,1]})", "numbers written as text count too");
		fill("plan_move", R"({"source_indices":[1,"b.pdf"]})", 7, &e);
		check(!e.isEmpty(), "what is no number is not left out in silence");
		check.Same(fill("read_text_preview", R"({"path":"C:\\own","snapshot_id":"made up","source_index":3})", 7, &e), R"({"path":"C:\\own"})", "a path goes without the AI's own numbers");
		check.Same(fill("plan_organize", R"({"buckets":[{"folder":"P","source_indices":[2,1]}]})", 7, &e),
			R"({"buckets":[{"folder":"P","sources":["C:\\b","C:\\a"]}]})", "groups get exact paths");
		check.Same(fill("read_text_preview", R"({"source_index":1})", 7, &e), R"({"snapshot_id":"s1","source_index":1})", "one row");
		check.Same(fill("read_text_preview", R"({"path":"C:\\own"})", 7, &e), R"({"path":"C:\\own"})", "a path the user wrote stays");

		for (const char* d : { "", "<folder>", "保存先", "指定のフォルダ" })
			check(ToolArgs::NeedsDestination("plan_move", { { "destination_dir", QString::fromUtf8(d) } }), QString("no real destination: \"%1\"").arg(QString::fromUtf8(d)));
		for (const char* d : { "C:\\保存先", "D:\\指定図面" })
			check(!ToolArgs::NeedsDestination("plan_move", { { "destination_dir", QString::fromUtf8(d) } }), QString("a real folder: ") + QString::fromUtf8(d));
		check(!ToolArgs::NeedsDestination("plan_recycle", {}), "the recycle bin needs no destination");
		auto folder = [](const char* d) { QJsonObject o{ { "destination", QString::fromUtf8(d) } }; ToolArgs::FillStandardFolders(o, { "C:/Users/me/Documents", "C:/Users/me/Desktop", "C:/Users/me/Downloads" }); return o.value("destination").toString(); };
		check.Same(folder("Documents\\構造図_伏図"), "C:/Users/me/Documents/構造図_伏図", "Documents\\X is the folder of this PC");
		check.Same(folder("デスクトップ/図面/"), "C:/Users/me/Desktop/図面/", "Japanese name of the Desktop");
		check.Same(folder("Desktop"), "C:/Users/me/Desktop", "the Desktop itself");
		for (const char* d : { "Documents2/x", "D:/Documents/x", "\\\\nas\\Desktop" }) check.Same(folder(d), QString::fromUtf8(d), "another folder stays as it is");
	}

	void ReadingToolCalls()
	{
		auto names = [](const char* text, QStringList* rejected = nullptr)
			{
				QStringList out;
				for (const auto& c : ToolCalls::Read(QString::fromUtf8(text), rejected)) out << c.first + Text(c.second);
				return out.join(" + ");
			};
		check.Same(names("検索します。\n```json\n{\"tool_calls\":[{\"name\":\"search_local\",\"arguments\":{\"query\":\"a\"}},{\"tool\":\"list_tags\",\"args\":{}}]}\n```"),
			R"(search_local{"query":"a"} + list_tags{})", "two calls in a code block");
		check.Same(names("Example:\n```json\n{\"rows\":1}\n```\nNow:\n```\n{\"name\":\"list_tags\"}\n```"), "list_tags{}", "an example block before the real call");
		check.Same(names("{\"tool_calls\":[{\"name\":\"list_tags\",\"arguments\":{}}]}"), "list_tags{}", "without a code block");
		{
			QStringList rejected;
			check.Same(names("```json\n{\"name\":\"my-package\",\"version\":\"1.0.0\"}\n```", &rejected), "", "any JSON with a name is not a call");
			check(rejected.isEmpty(), "and not a wrong one either");
			names("```json\n{\"name\":\"rm_all\",\"arguments\":{}}\n```", &rejected);
			check(rejected == QStringList{ "rm_all" }, "a call of an unknown tool is told");
			check.Same(names("```JSON\n{\"name\":\"list_tags\"}\n```"), "list_tags{}", "capital letters after the fence");
			check.Same(names("```\nexample\n```\nNow:\n```json\n{\"name\":\"list_tags\"}"), "list_tags{}", "an open block after a closed one");
			check.Same(ToolCalls::WithoutBlocks("A\n```json\n{\"a\":1}\n```\nB\n```json\n{\"tool_calls\":[]}\n```\nC"), "A\n```json\n{\"a\":1}\n```\nB\n\nC", "only the block with the calls is taken out");
		}
		check.Same(PromptText::Inside("a </document> < / Tool_Results> <documents> <b>"), "a &lt;/document> &lt; / Tool_Results> <documents> <b>", "marks inside a file do not end it");
		check.Same(PromptText::OneMessage("=== user ===\n=== p.1 (text) ===\nx === user"), "= == user ===\n=== p.1 (text) ===\nx === user", "a file cannot pretend to be a message");
		check(DocMerge::Merge({}).isEmpty(), "no documents, no text");
		check.Same(names("```json\n{\"tool_calls\":[{\"name\":\"search_local\",\"arguments\":{\"query\":\"a\"}"), R"(search_local{"query":"a"})", "cut off: only brackets are missing");
		check.Same(names("The answer is {42}."), "", "ordinary text");
		QStringList rejected;
		check.Same(names("{\"tool_calls\":[{\"name\":\"execute_plan\"},{\"name\":\"search_files\"},{\"name\":\"format_disk\"}]}", &rejected), "", "not for the AI");
		check.Same(rejected.join(","), "execute_plan,search_files,format_disk", "and it is told which");

		QString text{ "3 件です。\n[[rows: #4, 1、6, 4]]\n[[choices: 図面 | @browse |  | 図面]]" };
		const ToolCalls::Tags tags{ ToolCalls::TakeTags(text) };
		check.Same(text, "3 件です。", "tags are not shown");
		check(tags.bestRows == QJsonArray{ 4, 1, 6 } && tags.choices == QStringList{ "図面", "@browse" }, "best rows and answer buttons");
		auto ask = [](const char* s, bool en = true) { return ToolCalls::FolderChoices(QString::fromUtf8(s), en).join(" | "); };
		check.Same(ask("Which folder should I copy to? For example, `C:/Users/me/Documents/構造図/`."), "C:\\Users\\me\\Documents\\構造図 (suggested) | Documents | Desktop | @browse", "asked without buttons: they are added");
		check.Same(ask("1. **Destination folder:** Where should I copy them?"), "Documents | Desktop | @browse", "no folder proposed");
		check.Same(ask("Should I create `C:/Users/me/Documents/A/` and copy the files there? Reply OK."), "C:\\Users\\me\\Documents\\A (suggested) | Documents | Desktop | @browse", "a yes / no question about the folder");
		check.Same(ask("どちらのフォルダに保存しますか？", false), "ドキュメント | デスクトップ | @browse", "Japanese question");
		check.Same(ask("1. Which ABC building?\n2. Where should I save them?"), "", "two questions: no buttons for only one of them");
		for (const char* s : { "I found 3 files in `C:/a`.", "Which folder should I search?", "Where is the site?", "保存先は C:/a です。", "どの案件ですか？" })
			check.Same(ask(s), "", QString("no question about saving: ") + QString::fromUtf8(s));
		check(ToolCalls::ClaimsPlan("移動計画を作成しました。") && !ToolCalls::ClaimsPlan("計画はまだありません。"), "a plan that exists only in the text");
	}

	Turn Answered(int id, const char* q, const char* a, ChatMode mode = ChatMode::Local, const char* provider = "claude")
	{
		Turn t;
		t.id = id; t.question = QString::fromUtf8(q); t.answer = QString::fromUtf8(a); t.mode = mode; t.provider = provider; t.state = TurnState::Done;
		return t;
	}

	void StandardFolders()
	{
		QJsonObject o{ Obj(R"({"buckets":[{"destination_dir":"Documents/ABC","source_indices":[1]}]})") };
		ToolArgs::FillStandardFolders(o, { "C:/D", "", "" });
		check.Same(Text(o), R"({"buckets":[{"destination_dir":"C:/D/ABC","source_indices":[1]}]})", "standard folders in plan_organize");
	}

	void EarlierRequests()
	{
		QList<Turn> turns{ Answered(1, "PDF by year, no duplicates", "a1"), Answered(2, "secret", "a2", ChatMode::Local, "llama"), Answered(3, "other mode", "a3", ChatMode::Normal),
			Answered(4, "both words", "a4"), Answered(5, "make a folder", "Where should I save them?"), Answered(6, "yes", "") };
		turns[4].choices = { "Documents\\X (suggested)", "@browse" };
		const ChatHistory::Context c{ ChatHistory::Before(turns, turns[5]) };
		const QString notes{ c.notes.join("\n") };
		check(notes.contains("- PDF by year, no duplicates") && !notes.contains("both words"), "requests older than two turns are kept, newer ones not repeated");
		check(!notes.contains("secret") && !notes.contains("other mode"), "not the local AI's questions, not the other mode's");
		check(c.messages.last().text.endsWith("[[choices: Documents\\X (suggested) | @browse]]"), "the AI sees which folder it suggested");
	}

	void RetryContext()
	{
		QList<Turn> turns{ Answered(1, "one", "A1"), Answered(2, "normal", "N", ChatMode::Normal), Answered(3, "two", "A2"), Answered(4, "three", "A3"), Answered(5, "four", "A4") };
		auto told = [&](int id) { QStringList s; for (const ChatMessage& m : ChatHistory::Before(turns, turns[ChatHistory::IndexOf(turns, id)]).messages) s << m.text; return s.join("|"); };
		check.Same(told(5), "two|A2|three|A3", "a new question: the last two answers of the same mode");
		check.Same(told(3), "one|A1", "a question tried again: nothing that came after it");
		check.Same(told(1), "", "the first question");
		turns[2].state = TurnState::Error;
		check.Same(told(4), "one|A1", "a failed answer is left out");
		turns[2].state = TurnState::Done;

		// Files that were moved: told as facts, also those of later turns (that is where the files are now).
		turns[3].nasPlan = Obj(R"({"operation_type":"copy","items":[{"status":"ok","source":"D:\\a","destination":"C:\\a"}]})");
		turns[3].nasPlanState = "done"; turns[3].nasOpId = "op1";
		const ChatHistory::Context c{ ChatHistory::Before(turns, turns[0]) };
		check(c.messages.isEmpty() && c.notes.size() == 1 && c.notes[0].contains("op=op1") && c.notes[0].contains("D:\\a -> C:\\a"), "retry of #1 knows where the files are now");
		check(ChatHistory::Before(turns, turns[4]).messages.last().text.startsWith("(The app showed a plan card"), "a plan is told as a fact, not as text to imitate");

		turns = { Answered(1, "move my files", "ok"), Answered(2, "2", "") };
		check(ChatHistory::IsEnglish(turns, turns[1]), "a bare number keeps the language of the question before");
	}

	void Plans()
	{
		const QJsonObject ok{ Obj(R"({"operation_type":"move","can_execute":true,"total_files":2,"total_size_display":"3 MB","items":[]})") };
		check(PlanText::ChatAnswer(ok, true, nullptr, {}).startsWith("Created a **move plan** (**2 items**, **3 MB** total)."), "English plan answer");
		check(PlanText::ChatAnswer(ok, false, nullptr, {}).startsWith("**移動計画**を作成しました（対象: **2 件**・合計 **3 MB**）。"), "Japanese plan answer");
		const QJsonObject blocked{ Obj(R"({"operation_type":"move","can_execute":false,"total_planned_items":1,"blocked_count":1,"items":[{"status":"blocked","reason":"使用中です"}]})") };
		check(!PlanText::CanRun(blocked) && PlanText::ChatAnswer(blocked, false, nullptr, {}).contains("使用中です"), "a blocked plan says why");
		check(PlanText::CanRun(Obj(R"({"can_execute":false,"actionable_count":1,"all_items":[],"blocked_reasons":[]})")), "only some rows blocked: can run");
		check.Same(Bytes(25 * 1024), "25 KB", "sizes");
		check(ChatText::LooksEnglish("move the files") && !ChatText::LooksEnglish("ファイルを move して"), "language of a request");
		for (const char* s : { "Can you find all the files with the keyword 構造図、伏図 .", "Save to: ドキュメント\\構造図", "Folder name: さくら" })
			check(ChatText::LooksEnglish(QString::fromUtf8(s)), QString("English about something Japanese: ") + QString::fromUtf8(s));
		for (const char* s : { "PDF Excel Word 資料", "C:\\work\\old\\new\\data\\見積", "report.pdf draft.docx list.xlsx 比較", "この file を documents に move して copy" })
			check(!ChatText::LooksEnglish(QString::fromUtf8(s)), QString("not English: ") + QString::fromUtf8(s));
	}
}

// Long texts and several attached files.
namespace
{
	void Documents()
	{
		QString longText;
		for (int i{ 0 }; i < 500; i++) longText += QString("行 %1 柱と梁 😀\n").arg(i);
		longText += QString("長").repeated(3000) + QString("😀").repeated(500);
		const QStringList parts{ SplitByBytes(longText, 1000) };
		check(parts.join("") == longText && std::all_of(parts.begin(), parts.end(), [](const QString& p) { return p.toUtf8().size() <= 1000 && QString::fromUtf8(p.toUtf8()) == p; }),
			"parts are small enough and give the text again");
		check(SplitByBytes("a\nb", 1000) == QStringList{ "a\nb" }, "a short text stays one part");

		const QString doc{ "=== p.1 (text) ===\nA\n\n=== p.2 (OCR) ===\nB\n\n" };
		check(DocMerge::Merge({ { "a.pdf", doc } }) == doc, "one file stays as it was read");
		const QString two{ DocMerge::Merge({ { "a.pdf", doc }, { "b.pdf", doc }, { "c.xlsx", "| 1 |" } }) };
		check(two.contains("a.pdf = p.1〜2、b.pdf = p.3〜4、c.xlsx = p.5") && two.contains("=== p.4 (OCR) — b.pdf p.2 ===\nB") && two.contains("=== p.5 (text) — c.xlsx ===\n| 1 |"), "every page keeps its file and page");
		const QString more{ DocMerge::Merge({ { "a.pdf、b.pdf、c.xlsx", two }, { "d.pdf", doc } }) };
		check(more.contains("=== p.4 (OCR) — b.pdf p.2 ===") && more.contains("=== p.7 (OCR) — d.pdf p.2 ===") && more.count("複数の資料をまとめています") == 1, "a file can be added later");
	}
}

void Names()
{
	check.Same(UserName::Clean("  Sam \n the\t\"Great\"  "), "Sam the Great", "a name is one line without quotes");
	check.Same(UserName::Clean(QString::fromUtf8("さくら")), QString::fromUtf8("さくら"), "a Japanese name");
	check.Same(UserName::Clean(QString::fromUtf8("Sam 🐱")), QString::fromUtf8("Sam 🐱"), "an emoji stays");
	check(UserName::Clean(QString(100, 'x')).size() == UserName::MaxLength && UserName::Clean(QString(39, 'x') + QString::fromUtf8("🐱")).size() == 39, "a long name is cut, never inside an emoji");
	check(UserName::Prompt("").isEmpty() && UserName::Prompt("Sam %1").contains("\"Sam %1\""), "no name: nothing for the AI; a name reaches it as typed");
}

void SlashCommands()
{
	using namespace Commands;
	const QList<Command> own{ ParseCustom(R"([{"name":"/JP","text":"To Japanese: {text}"},{"name":"short","text":"Make it shorter."},{"name":"dl","text":"/sort Downloads"},)"
		R"({"name":"find","text":"x"},{"name":"short","text":"twice"},{"name":"a b","text":"x"},{"name":"empty","text":" "}])") };
	check(own.size() == 3, "own commands: no built-in name, no name twice, no space, no empty message");
	const QList<Command> all{ BuiltIn() + own };
	QStringList names;
	for (const Command& c : all) names += c.names;
	for (QString& n : names) n = n.toLower();
	check(names.removeDuplicates() == 0, "every name means one command");

	auto id = [&](const char* s) { return Parse(QString::fromUtf8(s), all).command.id; };
	const Typed t{ Parse(QString::fromUtf8("  ／FIND  invoice 2026 "), all) };
	check(t.command.id == Id::Find && t.rest == "invoice 2026" && t.start == 2 && t.token.size() == 5, "/find with words, full-width slash, capitals");
	check(id("/検索 請求書") == Id::Find && id("/sort-shallow x") == Id::Tidy && id("/片付け") == Id::Tidy && id("/jp hi") == Id::Custom, "Japanese, older and own names");
	check(id("/finder x") == Id::None && id("/usr/bin") == Id::None && id("find x") == Id::None && id("/") == Id::None && id("") == Id::None, "other text is not a command");

	auto menu = [&](const char* s) { QStringList l; for (const Command& c : Matches(QString::fromUtf8(s), all)) l << c.names[0]; return l.join(' '); };
	check(Matches("/", all).size() == all.size(), "/ lists every command");
	check.Same(menu("/d"), "dupes dl", "the menu narrows");
	check.Same(menu("／整"), "sort tidy", "by the Japanese name");
	check.Same(menu("/find ") + menu("/find x") + menu("hello") + menu(""), "", "no menu after the name or in normal text");

	check.Same(Expand(own[0], "hi {text}"), "To Japanese: hi {text}", "words go to {text}, once");
	check.Same(Expand(own[1], "abc") + "|" + Expand(own[1], ""), "Make it shorter.\n\nabc|Make it shorter.", "or after the message");
	check(own[0].words == Words::Required && own[1].words == Words::Optional, "{text} needs words");
	check.Same(Expand(own[2], "PDF"), "/sort Downloads PDF", "a command stays one line");
	check(ParseCustom(ToJson(own)).size() == 3 && ParseCustom("broken").isEmpty(), "saved and read again");
	check(CleanName("/jp") == "jp" && CleanName("a/b").isEmpty() && CleanName(QString(25, 'x')).isEmpty(), "what can be a name");

	// /tidy is the new name of /sort-shallow: the AI gets the same request.
	const SlashCommand tidy{ ParseSlashCommand("/tidy my desktop") };
	check(tidy.kind == SlashKind::ShallowSort && tidy.rest == "my desktop" && SlashRequest(tidy) == SlashRequest(ParseSlashCommand("/sort-shallow my desktop")), "/tidy = /sort-shallow");
}

void Memories()
{
	using namespace Memory;
	QStringList l;
	check(Put(l, "  likes \n tea ") == Added::Yes && l == QStringList{ "likes tea" }, "a memory is one line");
	check(Put(l, "LIKES tea") == Added::Known && Put(l, " ") == Added::Empty && Put(l, QString(MaxItem + 1, 'x')) == Added::TooLong && l.size() == 1, "known, empty and too long");
	check(Put(l, "Likes Tea", 0) == Added::Yes && l[0] == "Likes Tea", "changing only the capitals of one");
	QStringList full;
	for (int i{ 0 }; i < 13; i++) Put(full, QString::number(i).rightJustified(MaxItem, '0'));
	check(full.size() == 13 && Put(full, QString(200, 'y')) == Added::Full && Put(full, "short", 0) == Added::Yes && full.size() == 13, "full; making one shorter still works");
	check(Read("broken").isEmpty() && Read(R"(["a"," ","b"])") == QStringList({ "a", "b" }), "read from the settings");
	const QString p{ Prompt(QStringList{ "50% %1", "second" }) };
	check(p.contains("- 50% %1\n- second\n"), "each on its line, as typed");
	check(!Prompt(QStringList{}).isEmpty() && p.endsWith(Prompt(QStringList{})), "that it cannot save anything itself is always said");
}

int main(int argc, char** argv)
{
	QCoreApplication app(argc, argv);
	QCoreApplication::setOrganizationName("SkippyUnitTest");   // the user's language setting does not matter here
	RowNumbers();
	RowArguments();
	ReadingToolCalls();
	RetryContext();
	EarlierRequests();
	StandardFolders();
	Plans();
	Documents();
	Names();
	SlashCommands();
	Memories();
	return check.Result();
}
