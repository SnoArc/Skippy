// New files in the inbox folders: who is news, and when (NewFilesTest, no arguments; writes only to a temporary folder).
#include "Check.h"
#include "NewFiles.h"
#include "PathInside.h"

#include <QCoreApplication>
#include <QDir>
#include <QFile>
#include <QJsonArray>
#include <QProcess>
#include <QTemporaryDir>

int main(int argc, char** argv)
{
	QCoreApplication app(argc, argv);
	QCoreApplication::setOrganizationName("SkippyUnitTest");
	QCoreApplication::setApplicationName("Skippy");
	Check check;
	QTemporaryDir tmp;
	const QString in{ QDir(tmp.path()).canonicalPath() + "/In" }, state{ tmp.path() + "/state.json" };
	QDir().mkpath(in + "/Secret");
	auto put = [&](const QString& name) { QFile f(in + "/" + name); if (f.open(QIODevice::WriteOnly)) f.write("x"); };
	auto names = [](const QList<NewFiles::Alert>& l) { QStringList n; for (const auto& a : l) n << a.names; n.sort(); return n.join(' '); };
	const QDateTime later{ QDateTime::currentDateTime().addSecs(10 * 60) }, muchLater{ QDateTime::currentDateTime().addSecs(3 * 60 * 60) };
	QJsonObject profile{ { "inboxFolders", QJsonArray{ QDir::toNativeSeparators(in), "\\\\server\\share", "", "C:\\does\\not\\exist" } } };

	qputenv("SKIPPY_T_A", "x%SKIPPY_T_B%y");
	qputenv("SKIPPY_T_B", "%SKIPPY_T_B%");
	check.Same(ExpandEnvPath("%SKIPPY_T_A%\\%SKIPPY_T_B%\\100%"), "x%SKIPPY_T_B%y\\%SKIPPY_T_B%\\100%", "a value that looks like a variable is not replaced again");
	check.Same(ExpandEnvPath("50% %no_such%SKIPPY_T_B%"), "50% %no_such%SKIPPY_T_B%", "what is no variable stays");

	qputenv("SKIPPY_T_DIR", QDir::toNativeSeparators(in).toUtf8());
	check(PathInside(in + "/x.pdf", { "%SKIPPY_T_DIR%\\" }), "a variable and \\ at the end");
	check(PathInside(in + "/Secret/../x.pdf", { QDir::toNativeSeparators(in).toUpper() }), "capital letters and ..");
	check(!PathInside(in + "2/x.pdf", { in }), "a longer name is another folder");
	check(PathInside(in, { in.left(2) }) && PathInside(in, { in.left(3) }), "a whole drive");
	check(PathInside(QDir::homePath() + "/Desktop/x", { "Desktop" }), "without a drive: below the user's folder");
	{
		const QString link{ QFileInfo(in).path() + "/linked" };
		QProcess::execute("cmd.exe", { "/c", "mklink", "/J", QDir::toNativeSeparators(link), QDir::toNativeSeparators(in) });
		check(PathInside(link + "/new/x.pdf", { in }) && PathInside(in + "/x.pdf", { link }), "through a link, also to what does not exist yet");
		check(QDir().rmdir(link), "the link is removed");
	}

	put("old.pdf");
	{
		NewFiles n(state);
		check(n.Look(profile, {}, later).isEmpty(), "the files of the first look are no news");
		put("a.pdf"); put("b.PDF"); put("c.jpg");
		for (const char* s : { "d.crdownload", "~$e.docx", "f.lnk", ".g", "h.tmp" }) put(s);
		check(n.Look(profile, {}).isEmpty(), "a file that was just saved is not news yet");
		check.Same(names(n.Look(profile, {}, later)), "a.pdf b.PDF c.jpg", "new files; no downloads in progress, lock files and shortcuts");
		check(n.Look(profile, { in }, later).isEmpty(), "nothing about private folders");
		QJsonObject never{ profile };
		never.insert("neverOrganize", QJsonArray{ QDir(in + "/..").absolutePath() });
		check(n.Look(never, {}, later).isEmpty(), "nor about folders that are never organized");
	}
	{
		NewFiles n(state);
		const auto l{ n.Look(profile, {}, later) };
		check.Same(names(l), "a.pdf b.PDF c.jpg", "not answered: still news after a new start");
		if (!l.isEmpty()) n.Told(l.first());
		check(n.Look(profile, {}, later).isEmpty(), "answered: not mentioned again");
	}
	{
		NewFiles n(state);
		check(n.Look(profile, {}, later).isEmpty(), "nor after a new start");
		QFile::remove(in + "/a.pdf");
		n.Look(profile, {}, later);
		put("a.pdf"); put("z.pdf"); put("y.jpg"); put("x.pdf");
		QJsonObject r{ profile };
		r.insert("rules", QJsonArray{ QJsonObject{ { "name", "PDFs" }, { "source", in }, { "minAgeMinutes", 60 },
			{ "buckets", QJsonArray{ QJsonObject{ { "extensions", QJsonArray{ "pdf" } }, { "destination", "D:\\x" } } } } } });
		check.Same(names(n.Look(r, {}, later)), "y.jpg", "a file of a rule waits as long as the rule does");
		const auto l{ n.Look(r, {}, muchLater) };
		check.Same(names(l), "a.pdf x.pdf y.jpg z.pdf", "one that came back is new again");
		check(l.size() == 1 && l[0].rule == "PDFs" && l[0].forRule == 3, "the rule that takes them is named");
		put("just downloaded.txt");   // not seen by a look yet
		n.BeforeOwnChanges();
		put("moved by skippy.txt");
		n.KnowOwnChanges();
		check.Same(names(n.Look(r, {}, muchLater)), "a.pdf just downloaded.txt x.pdf y.jpg z.pdf", "what Skippy put there is no news, the rest still is");
		QFile::remove(in + "/just downloaded.txt");
		NewFiles started(state);
		started.BeforeOwnChanges();
		put("moved at the start.txt");
		started.KnowOwnChanges();
		check.Same(names(started.Look(r, {}, muchLater)), "a.pdf x.pdf y.jpg z.pdf", "also right after the start");
	}
	{
		QFile f(state);
		if (f.open(QIODevice::WriteOnly)) f.write("broken");
		f.close();
		NewFiles n(state);
		check(n.Look(profile, {}, muchLater).isEmpty(), "a damaged list: looked at for the first time again");
	}
	return check.Result();
}
