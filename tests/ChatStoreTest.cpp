// Checklist D2: search, rename and export of chats. Chats of the modes that no longer exist open read-only.
// Checklist C4: a chat (or the list of running operations) that cannot be read is never treated as empty.
// Usage: ChatStoreTest (no arguments; writes only to a test folder of its own).
#include "Check.h"
#include "ChatExport.h"
#include "ChatStore.h"
#include "OpLock.h"
#include "Projects.h"

#include <QCoreApplication>

namespace
{
	// Holds a file the way another program does: nobody else may open it.
	struct InUse
	{
		HANDLE h;
		explicit InUse(const QString& path) : h{ CreateFileW(reinterpret_cast<const wchar_t*>(QDir::toNativeSeparators(path).utf16()), GENERIC_READ, 0, nullptr, OPEN_EXISTING, 0, nullptr) } {}
		~InUse() { CloseHandle(h); }
	};

	QByteArray Bytes(const QString& path) { QFile f(path); return f.open(QIODevice::ReadOnly) ? f.readAll() : QByteArray(); }
	void Write(const QString& path, const QByteArray& b) { QFile f(path); if (f.open(QIODevice::WriteOnly)) f.write(b); }
	QStringList Titles() { QStringList t; for (const auto& e : ChatStore::ListChats()) t << (e.unreadable ? "?" : e.title); t.sort(); return t; }
}

int main(int argc, char** argv)
{
	QCoreApplication app(argc, argv);
	QCoreApplication::setOrganizationName("SkippyUnitTest");
	QCoreApplication::setApplicationName("Skippy");
	Check check;
	const QString data{ AppConfig::AppDataDir() };
	if (!data.contains("SkippyUnitTest")) { check(false, "not a test folder: " + data); return check.Result(); }
	QDir(data).removeRecursively();
	QDir().mkpath(data + "/docs");

	auto save = [](const QString& id, const QString& question, const QString& cache = {})
		{
			Turn t; t.id = 1; t.question = question; t.answer = "answer"; t.state = TurnState::Done; t.docCache = cache;
			ChatStore::SaveChat(id, QDateTime::currentDateTime(), { t });
		};
	const QString cache{ data + "/docs/b.ocr.json" };
	Write(cache, "{}");
	{ QFile f(cache); (void)f.open(QIODevice::ReadWrite); f.setFileTime(QDateTime::currentDateTime().addDays(-2), QFileDevice::FileModificationTime); }
	save("a", "first"); save("b", "second", cache);
	int next{ 1 };
	check(ChatStore::LoadChat("a", next).error.isEmpty() && Titles() == QStringList{ "first", "second" }, "two chats");
	check(!ChatStore::LoadChat("gone", next).error.isEmpty(), "a missing file is an error");

	const QString index{ ChatStore::ChatsDir() + "/index.json" };
	{
		InUse held(ChatStore::ChatPath("b"));
		const auto loaded{ ChatStore::LoadChat("b", next) };
		check(!loaded.error.isEmpty() && loaded.turns.isEmpty(), "in use: an error, not an empty chat");
		QFile::remove(index);
		check(Titles() == QStringList{ "?", "first" }, "in use while the list is rebuilt: still listed");
		save("c", "third");
		check(Titles() == QStringList{ "?", "first", "third" }, "and still listed after another chat is saved");
		ChatStore::CleanDocCache({});
		check(QFile::exists(cache), "the text of its attachment is not cleaned up");
		check(!ChatStore::DeleteChat("b") && Titles().size() == 3, "it cannot be deleted, and the list says so");
	}
	check(Titles() == QStringList{ "first", "second", "third" }, "readable again: its title is back");

	const QByteArray good{ Bytes(ChatStore::ChatPath("b")) };
	for (const QByteArray& bad : { good.left(good.size() / 2), QByteArray(), QByteArray("[]") })
	{
		Write(ChatStore::ChatPath("b"), bad);
		check(!ChatStore::LoadChat("b", next).error.isEmpty() && Bytes(ChatStore::ChatPath("b")) == bad, QString("damaged (%1 bytes): an error, the file is not touched").arg(bad.size()));
		ChatStore::CleanDocCache({});
		check(QFile::exists(cache), "its attachment stays");
	}
	check(ChatStore::DeleteChat("b") && Titles() == QStringList{ "first", "third" }, "a damaged chat can be deleted");
	ChatStore::CleanDocCache({});
	check(!QFile::exists(cache), "then its attachment is cleaned up");

	// D2: search, rename, export.
	{
		Turn t; t.id = 1; t.question = "見積の件"; t.answer = "ＡＢＣ商事の **見積書** です"; t.docName = "図面 A-1.pdf"; t.state = TurnState::Done;
		ChatStore::SaveChat("s", QDateTime::currentDateTime(), { t });
		auto found = [](const QString& words) { QStringList ids; for (const auto& e : ChatStore::Search(words)) ids << e.id; ids.sort(); return ids; };
		check(found("abc 見積") == QStringList{ "s" }, "all words, full-width and capital letters are the same");
		check(found("abc third").isEmpty() && found("a-1.PDF") == QStringList{ "s" } && found("third") == QStringList{ "c" }, "every word must be there; attachment names and titles count");
		check(found("  ").size() == 3, "no words: every chat");
		{
			Turn p; p.id = 1; p.question = "q"; p.state = TurnState::Done; p.nasPlanState = "pending";
			p.nasPlan = { { "plan_id", "x" }, { "can_execute", false }, { "actionable_count", 2 }, { "all_items", QJsonArray{ QJsonObject{} } } };
			p.nasResults = { { "loading", true }, { "page", 5 }, { "page_prev", 4 } };
			check(ChatStore::SaveChat("p", QDateTime::currentDateTime(), { p }), "written");
			ChatStore::LoadedChat l{ ChatStore::LoadChat("p", next) };
			check(l.turns.size() == 1 && l.turns[0].nasPlanState == "expired", "a plan with some blocked files expires as well");
			check(l.turns.size() == 1 && l.turns[0].nasResults == QJsonObject{ { "page", 4 } }, "a page that never came: the number of the rows that are there");
			ChatStore::DeleteChat("p");
		}

		check(ChatStore::RenameChat("s", "  山田様\n見積  "), "renamed");
		auto title = [] (const QString& id) { return ChatStore::ReadTitle(id); };
		check(title("s") == "山田様 見積" && found("山田様") == QStringList{ "s" }, "new title in the list and in the search");
		t.answer += " 追加";
		ChatStore::SaveChat("s", QDateTime::currentDateTime(), { t });
		check(title("s") == "山田様 見積" && found("追加") == QStringList{ "s" }, "saving the chat keeps the title; the search sees the new text");
		QFile::remove(index);
		check(title("s") == "山田様 見積" && ChatStore::OwnTitle("s") == "山田様 見積", "also after the list is rebuilt");
		ChatStore::SaveChat("s", QDateTime::currentDateTime(), { t });
		check(title("s") == "山田様 見積", "and saved again");
		t.answer += " もう一度";
		ChatStore::SaveChat("s", QDateTime::currentDateTime(), { t });
		{
			InUse held(ChatStore::ChatPath("s"));
			check(!ChatStore::RenameChat("s", "x") && title("s") == "山田様 見積", "in use: not renamed, and said so");
			check(found("どこにもない語") == QStringList{ "s" }, "in use: it may be the one, so it stays in the results");
		}
		check(ChatStore::RenameChat("s", "") && title("s") == "見積の件" && ChatStore::OwnTitle("s").isEmpty(), "empty: the first question again");
		check(!ChatStore::RenameChat("gone", "x"), "a chat that is gone cannot be renamed");

		t.nasResults = QJsonObject{ { "title", "検索結果" }, { "total_count", 40 }, { "page", 2 }, { "page_size", 20 },
			{ "items", QJsonArray{ QJsonObject{ { "path", "\\\\nas\\a.pdf" } }, QJsonObject{ { "name", "b.pdf" } } } } };
		t.docText = "添付の本文";
		Turn p; p.id = 2; p.question = "コピーして"; p.provider = "claude"; p.nasPlanState = "done"; p.nasOpSummary = "2 件コピーしました";
		p.nasPlan = QJsonObject{ { "items", QJsonArray{ QJsonObject{ { "source", "C:\\a" }, { "destination", "D:\\a" } } } }, { "total_items", 2 } };
		Turn e; e.id = 3; e.question = "?"; e.error = "止まりました"; e.nasPlanState = "";
		const QString text{ ChatExport::PlainText(ChatExport::Parts("題", QDateTime::currentDateTime(), { t, p, e })) };
		check(text.contains("見積の件") && text.contains("見積書") && text.contains("#21  \\\\nas\\a.pdf") && text.contains("#22  b.pdf"), "questions, answers and rows with their numbers");
		check(text.contains("図面 A-1.pdf") && !text.contains("添付の本文"), "the name of an attached file, not its text");
		check(text.contains("C:\\a  →  D:\\a") && text.contains("2 件コピーしました") && text.contains("Claude") && text.contains("止まりました"), "what was done, by which AI, and errors");
		check(ChatExport::FileName(" a/b:c*?\"<>|\n d. ") == "a b c d" && ChatExport::FileName("///") == "chat", "file name");
		ChatStore::DeleteChat("s");
	}

	// A chat of the old NAS and estimate modes: a normal chat to go on with, but its record stays as it was.
	{
		Turn n; n.id = 1; n.question = "図面を探して"; n.answer = "1 件"; n.state = TurnState::Done; n.provider = "copilot"; n.oldMode = "nas";
		n.nasResults = QJsonObject{ { "title", "検索結果" }, { "total_count", 1 }, { "items", QJsonArray{ QJsonObject{ { "path", "\\\\nas\\a.pdf" } } } } };
		Turn e; e.id = 2; e.question = "見積"; e.answer = "表"; e.state = TurnState::Done; e.oldMode = "estimate";
		for (int i{ 0 }; i < 2; i++)   // the second time what was loaded is saved again
		{
			ChatStore::SaveChat("old", QDateTime::currentDateTime(), { n, e });
			const auto old{ ChatStore::LoadChat("old", next) };
			check(old.error.isEmpty() && old.turns.size() == 2, "an old chat opens");
			if (old.turns.size() != 2) break;
			n = old.turns[0]; e = old.turns[1];
			check(n.mode == ChatMode::Normal && n.oldMode == "nas" && n.provider == "copilot" && e.mode == ChatMode::Normal && e.oldMode == "estimate", "as normal chat, with the old mode and AI as names");
			check(ChatExport::OldRecord(n).contains("\\\\nas\\a.pdf"), "its result list is shown as text");
		}
		ChatStore::DeleteChat("old");
	}

	// Projects: a chat keeps its project through saving, renaming and a new list; the files fit a small AI.
	{
		Projects::Project p;
		p.name = "Trip"; p.instructions = "Be brief.";
		p.files = { { "a.txt", "C:\\none\\a.txt", QString(6000, QChar(0x3042)), QDateTime::currentDateTime() }, { "b.txt", "", "short", QDateTime::currentDateTime() } };
		check(Projects::Save(p) && !p.id.isEmpty() && Projects::Get(p.id).files.size() == 2, "a project is saved and read");
		check(Projects::Get("nothing").id.isEmpty() && Projects::Prompt(Projects::Get("nothing"), true).isEmpty(), "one that is gone means none");
		bool cut{ true };
		check(Projects::FilesBlock(p, 0, &cut).size() > 6000 && !cut, "all of it without a limit");
		const QString fitted{ Projects::FilesBlock(p, 1000, &cut) };
		check(cut && fitted.count(QChar(0x3042)) > 900 && fitted.count(QChar(0x3042)) < 1100 && fitted.contains("b.txt") && fitted.endsWith("</project_files>\n\n"), "shortened for a small AI");
		check(Projects::Prompt(p, false).contains("Be brief.") && !Projects::Prompt(p, false).contains("a.txt") && Projects::Prompt(p, true).contains("a.txt"), "instructions; withheld files are named");

		Turn t; t.id = 1; t.question = "q"; t.answer = "a"; t.state = TurnState::Done; t.projectFiles = "a.txt";
		ChatStore::SaveChat("pr", QDateTime::currentDateTime(), { t }, p.id);
		auto listed = [] { for (const auto& e : ChatStore::ListChats()) if (e.id == "pr") return e.project; return QString("?"); };
		check(listed() == p.id && ChatStore::LoadChat("pr", next).project == p.id && ChatStore::LoadChat("pr", next).turns.value(0).projectFiles == "a.txt", "a chat knows its project");
		ChatStore::RenameChat("pr", "new name");
		QFile::remove(index);
		check(listed() == p.id && ChatStore::OwnTitle("pr") == "new name", "after a new name and a new list");
		{
			InUse held(ChatStore::ChatPath("pr"));
			check(!ChatStore::SetProject("pr", {}), "a chat in use is not moved, and that is said");
		}
		check(listed() == p.id && ChatStore::SetProject("pr", {}) && listed().isEmpty() && ChatStore::OwnTitle("pr") == "new name", "moved out");
		{
			InUse held(Projects::Dir() + "/" + p.id + ".json");
			check(!Projects::Remove(p.id), "a project in use is not deleted, and that is said");
		}
		Write(Projects::Dir() + "/" + p.id + ".json", "broken");
		Projects::Project broken{ Projects::Get(p.id) };
		check(broken.unreadable && !Projects::Save(broken) && Bytes(Projects::Dir() + "/" + p.id + ".json") == "broken", "a damaged one is never saved over");
		check(Projects::Remove(p.id) && Projects::List().isEmpty(), "deleted");
		ChatStore::DeleteChat("pr");
	}

	// Two windows, one folder.
	QString error;
	const QString op{ OpLock::Acquire({ "C:\\x\\y" }, "copy", &error) };
	check(!op.isEmpty(), "first operation starts");
	check(OpLock::Acquire({ "C:\\x" }, "move", &error).isEmpty(), "a second one on the same folder does not");
	{
		InUse held(OpLock::RegistryPath());
		error.clear();
		check(OpLock::Acquire({ "C:\\x" }, "move", &error).isEmpty() && error.contains("cannot be read"), "list of running operations in use: not started, with the reason");
	}
	check(OpLock::Acquire({ "C:\\x" }, "move", &error).isEmpty(), "the first operation is still known");
	OpLock::Release(op);
	check(!OpLock::Acquire({ "C:\\x" }, "move", &error).isEmpty(), "free after it has ended");

	QDir(data).removeRecursively();
	return check.Result();
}
