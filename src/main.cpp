// Skippy — このPC のファイル操作 & RAG チャット (Qt6 Widgets, C++20).

#include "ChatWindow.h"
#include "DevReplayTest.h"
#include "DevWindowTest.h"
#include "AppConfig.h"
#include "NasMcpClient.h"
#include "QuickOpen.h"
#include "Theme.h"
#include "AiSetup.h"
#include "SetupDialog.h"
#include <QElapsedTimer>

#include <QApplication>
#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QFont>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QPalette>
#include <QPushButton>
#include <QSettings>
#include <QStyleFactory>
#include <QElapsedTimer>
#include <QTimer>

#include <windows.h>

#if defined(SKIPPY_DEV_TOOLS)
#include <dbghelp.h>
#include <cstdio>
#pragma comment(lib, "dbghelp.lib")
namespace
{
	// Developer builds: an unhandled crash prints its call stack (function names from the .pdb) to stderr.
	LONG WINAPI DevCrashLogger(EXCEPTION_POINTERS* ep)
	{
		HANDLE proc{ GetCurrentProcess() };
		SymSetOptions(SYMOPT_UNDNAME | SYMOPT_DEFERRED_LOADS | SYMOPT_LOAD_LINES);
		SymInitialize(proc, nullptr, TRUE);
		fprintf(stderr, "CRASH code=0x%08lx addr=%p\n", ep->ExceptionRecord->ExceptionCode, ep->ExceptionRecord->ExceptionAddress);
		CONTEXT ctx{ *ep->ContextRecord };
		STACKFRAME64 f{};
		f.AddrPC.Offset = ctx.Rip; f.AddrPC.Mode = AddrModeFlat;
		f.AddrFrame.Offset = ctx.Rbp; f.AddrFrame.Mode = AddrModeFlat;
		f.AddrStack.Offset = ctx.Rsp; f.AddrStack.Mode = AddrModeFlat;
		for (int i{ 0 }; i < 40 && StackWalk64(IMAGE_FILE_MACHINE_AMD64, proc, GetCurrentThread(), &f, &ctx, nullptr,
				SymFunctionTableAccess64, SymGetModuleBase64, nullptr) && f.AddrPC.Offset; i++)
		{
			char buf[sizeof(SYMBOL_INFO) + 512]{};
			auto* s{ reinterpret_cast<SYMBOL_INFO*>(buf) };
			s->SizeOfStruct = sizeof(SYMBOL_INFO); s->MaxNameLen = 511;
			DWORD64 disp{ 0 };
			char mod[MAX_PATH]{};
			GetModuleFileNameA((HMODULE)SymGetModuleBase64(proc, f.AddrPC.Offset), mod, MAX_PATH);
			IMAGEHLP_LINE64 line{ sizeof(IMAGEHLP_LINE64) };
			DWORD ld{ 0 };
			const bool hasLine{ SymGetLineFromAddr64(proc, f.AddrPC.Offset, &ld, &line) != FALSE };
			fprintf(stderr, "  #%d %s!%s %s:%lu\n", i, strrchr(mod, '\\') ? strrchr(mod, '\\') + 1 : mod,
				SymFromAddr(proc, f.AddrPC.Offset, &disp, s) ? s->Name : "?", hasLine ? line.FileName : "", hasLine ? line.LineNumber : 0);
		}
		fflush(stderr);
		return EXCEPTION_CONTINUE_SEARCH;
	}
}
#endif

int main(int argc, char** argv)
{
#if defined(SKIPPY_DEV_TOOLS)
	SetUnhandledExceptionFilter(DevCrashLogger);
#endif
	QApplication app(argc, argv);
	QApplication::setOrganizationName("Skippy");
	QApplication::setApplicationName("Skippy");
#if !defined(NDEBUG) || defined(SKIPPY_DEV_TOOLS)
	// Developer hook: a separate settings key and data folder, to see what a new user sees.
	if (const QString test{ qEnvironmentVariable("SKIPPY_TEST_PROFILE") }; !test.isEmpty())
		QApplication::setOrganizationName("SkippyTest_" + test);
#endif
	QApplication::setStyle(QStyleFactory::create("Fusion"));

	// Portable bundle mode: when a "settings" folder sits next to the exe, keep the settings there
	{
		QString appDir{ QCoreApplication::applicationDirPath() };
		if (QFileInfo(appDir + "/settings").isDir())
		{
			QSettings::setDefaultFormat(QSettings::IniFormat);
			QSettings::setPath(QSettings::IniFormat, QSettings::UserScope, appDir + "/settings");
			QSettings s;
			s.setValue("backendDir", appDir + "/backend");
			if (QFileInfo::exists(appDir + "/DrawingOcr/DrawingOcr.exe"))
				s.setValue("drawingOcr", appDir + "/DrawingOcr/DrawingOcr.exe");
		}
	}

	// First start of a new user: the language follows Windows (Japanese or English), like the setup program does.
	// Later it changes only in Settings.
	if (QSettings st; argc == 1 && !st.contains("provider") && !st.contains("setupShown") && !st.contains("uiLanguage"))
		st.setValue("uiLanguage", PRIMARYLANGID(GetUserDefaultUILanguage()) == LANG_JAPANESE ? "ja" : "en");

	QPalette p;
	p.setColor(QPalette::Window, QColor("#14171f"));
	p.setColor(QPalette::WindowText, QColor("#cbd5e1"));
	p.setColor(QPalette::Base, QColor("#1a1f2b"));
	p.setColor(QPalette::AlternateBase, QColor("#161a24"));
	p.setColor(QPalette::Text, QColor("#cbd5e1"));
	p.setColor(QPalette::Button, QColor("#1a1f2b"));
	p.setColor(QPalette::ButtonText, QColor("#d4dce8"));
	p.setColor(QPalette::Highlight, QColor("#263d66"));
	p.setColor(QPalette::HighlightedText, QColor("#eef2f7"));
	p.setColor(QPalette::Link, QColor("#8cb2f0"));
	p.setColor(QPalette::PlaceholderText, QColor("#677489"));
	p.setColor(QPalette::ToolTipBase, QColor("#1c2230"));
	p.setColor(QPalette::ToolTipText, QColor("#dce4f0"));
	QApplication::setPalette(p);
	QApplication::setFont(Theme::MakeFont(Theme::ReadFontSettings()));

#if !defined(NDEBUG) || defined(SKIPPY_DEV_TOOLS)
	// Developer hook: Skippy.exe --test-aisetup <out.json>: PC detection (cached), where the CLIs are found, and which
	// knowledge-base folder is used (install-code review checks; downloads nothing).
	if (argc == 3 && QString(argv[1]) == "--test-aisetup")
	{
		QElapsedTimer t1; t1.start();
		const AiSetup::PcInfo pc{ AiSetup::DetectPc() };
		const qint64 first{ t1.elapsed() };
		QElapsedTimer t2; t2.start();
		AiSetup::DetectPc();
		const qint64 second{ t2.elapsed() };
		const QJsonObject o{
			{ "ram_gb", pc.ramGb }, { "gpu", pc.gpuName }, { "vram_gb", pc.vramGb }, { "cuda_major", pc.cudaMajor },
			{ "detect_ms_first", first }, { "detect_ms_second", second },
			{ "suggested_model", AiSetup::SuggestedModelKey(pc) },
			{ "claude_found", AiSetup::FindInstalledExe(AiSetup::ClaudeExePath(), "claude.exe") },
			{ "agy_found", AiSetup::FindInstalledExe(AiSetup::AntigravityExePath(), "agy.exe") },
			{ "agy_via_path_only", AiSetup::FindInstalledExe("C:/nowhere/agy.exe", "agy.exe") },
			{ "shared_rag_dir", AppConfig::SharedRagDir() },
			{ "program_files_writable", AppConfig::IsWritableDir(qEnvironmentVariable("ProgramFiles") + "/Skippy_write_test") },
			{ "appdata_writable", AppConfig::IsWritableDir(QStandardPaths::writableLocation(QStandardPaths::AppDataLocation)) },
		};
		QFile f(QString::fromLocal8Bit(argv[2]));
		if (f.open(QIODevice::WriteOnly)) f.write(QJsonDocument(o).toJson());
		return 0;
	}
	// Developer hook: Skippy.exe --test-server-lang <out.txt> <LocalFiles.Mcp.exe> <lang>
	// Starts that server with --lang <lang> as Skippy does and records the initialize result / ServerNotice.
	if (argc == 5 && QString(argv[1]) == "--test-server-lang")
	{
		const QString outPath{ QString::fromLocal8Bit(argv[2]) };
		auto* client{ new NasMcpClient(&app) };
		client->SetLabel("このPC");
		client->SetExtraArguments({ "--no-auto-scan", "--no-watchers", "--lang", QString::fromLocal8Bit(argv[4]) });
		auto notices{ std::make_shared<QStringList>() };
		QObject::connect(client, &NasMcpClient::ServerNotice, &app, [notices](const QString& t) { notices->append(t); });
		auto finish = [client, outPath, notices](const QString& line)
			{
				QFile f(outPath);
				if (f.open(QIODevice::WriteOnly)) f.write((line + "\nnotices=" + QString::number(notices->size()) + "\n" + notices->join("\n") + "\n").toUtf8());
				client->Stop(false);
				QApplication::quit();
			};
		QObject::connect(client, &NasMcpClient::ToolResult, &app, [finish](int, const QString&, const QJsonObject& p)
			{
				finish("OK type=" + p.value("items").toArray().first().toObject().value("type").toString());
			});
		QObject::connect(client, &NasMcpClient::ToolError, &app, [finish](int, const QString&, const QString& e) { finish("ERR " + e); });
		QString err;
		if (!client->EnsureStarted(QString::fromLocal8Bit(argv[3]), &err)) { finish("START_ERR " + err); }
		else client->CallTool(1, "list_folder", QJsonObject{ { "path", QDir::homePath() }, { "limit", 3 } });
		return app.exec();
	}
	// Developer hook: Skippy.exe --test-undo <out.txt> <LocalFiles.Mcp.exe> <testFolder> <auditLog>
	// moves <testFolder>\src\dummy.txt to <testFolder>\dest through the app's own client calls, tries an
	// Undo without a token (must be refused), then the app's UndoOperation (per-operation token).
	if (argc == 6 && QString(argv[1]) == "--test-undo")
	{
		const QString outPath{ QString::fromLocal8Bit(argv[2]) }, dir{ QString::fromLocal8Bit(argv[4]) };
		auto* client{ new NasMcpClient(&app) };
		client->SetLabel("このPC");
		client->SetExtraArguments({ "--no-auto-scan", "--no-watchers", "--audit-log", QString::fromLocal8Bit(argv[5]) });
		auto log{ std::make_shared<QStringList>() };
		auto opId{ std::make_shared<QString>() };
		auto finish = [client, outPath, log]
			{
				QFile f(outPath);
				if (f.open(QIODevice::WriteOnly)) f.write((log->join("\n") + "\n").toUtf8());
				client->Stop(false);
				QApplication::quit();
			};
		QObject::connect(client, &NasMcpClient::ToolResult, &app, [=](int reqId, const QString& tool, const QJsonObject& p)
			{
				if (reqId == 1)
				{
					log->append("plan ok can_execute=" + QString(p.value("can_execute").toBool() ? "true" : "false") + " token_to_model=" + (p.value("confirm_token").isString() ? "yes" : "no"));
					client->ExecutePlan(2, p.value("plan_id").toString());
				}
				else if (reqId == 2)
				{
					*opId = p.value("op_id").toString();
					log->append("execute ok=" + QString(p.value("ok").toBool() ? "true" : "false") + " op=" + *opId);
					client->CallTool(3, "undo_operation", QJsonObject{ { "op_id", *opId } });   // no token: as the model would
				}
				else if (reqId == 3) { log->append("UNDO WITHOUT TOKEN WAS ACCEPTED: " + p.value("summary").toString()); client->UndoOperation(4, *opId); }
				else if (reqId == 4) { log->append("app undo ok=" + QString(p.value("ok").toBool() ? "true" : "false") + " summary=" + p.value("summary").toString()); finish(); }
				Q_UNUSED(tool);
			});
		QObject::connect(client, &NasMcpClient::ToolError, &app, [=](int reqId, const QString& tool, const QString& e)
			{
				log->append(QString("error req=%1 %2: %3").arg(reqId).arg(tool, e));
				if (reqId == 3) client->UndoOperation(4, *opId);   // expected: refused without a token
				else finish();
			});
		QString err;
		if (!client->EnsureStarted(QString::fromLocal8Bit(argv[3]), &err)) { log->append("START_ERR " + err); finish(); }
		else client->CallTool(1, "plan_move", QJsonObject{ { "sources", QJsonArray{ QDir(dir).filePath("src/dummy.txt") } },
			{ "destination_dir", QDir(dir).filePath("dest") } });
		return app.exec();
	}
#endif

#if !defined(NDEBUG) || defined(SKIPPY_DEV_TOOLS)
	const bool replay{ argc == 4 && QString(argv[1]) == "--test-replay" };
	if (replay && !DevReplay::Arm(QString::fromLocal8Bit(argv[2]))) return 2;
#endif
	if (argc == 1 && QuickOpen::ShowHidden()) return 0;   // Skippy was in the tray: it is open now
	QApplication::setWindowIcon(ChatWindow::AppIcon());
	ChatWindow w;
	w.show();
	if (argc == 1)
	{
		w.StartQuickOpen();
		w.StartNewFileAlerts();
		w.ShowFirstSetup();
	}
#if !defined(NDEBUG) || defined(SKIPPY_DEV_TOOLS)
	// Developer hook: Skippy.exe --test-chat <out.json> <local|normal|rag> <provider> <model|-> <timeoutSec> <question> [question …]
	// Runs each question as a turn of one fresh chat (plans are created, never executed), writes JSON, deletes the chat.
	if (argc >= 8 && QString(argv[1]) == "--test-chat")
	{
		QStringList qs;
		for (int i{ 7 }; i < argc; i++)
		{
			const QString a{ QString::fromLocal8Bit(argv[i]) };
			// @file.txt: one question per line, UTF-8 (Japanese questions survive the command line this way)
			if (a.startsWith('@'))
			{
				QFile qf(a.mid(1));
				if (qf.open(QIODevice::ReadOnly))
					for (const QString& line : QString::fromUtf8(qf.readAll()).split('\n'))
						if (!line.trimmed().isEmpty()) qs << line.trimmed();
			}
			else qs << a;
		}
		const QString model{ QString::fromLocal8Bit(argv[5]) };
		w.RunTestChat(qs, QString::fromLocal8Bit(argv[3]), QString::fromLocal8Bit(argv[4]), model == "-" ? QString() : model,
			QString::fromLocal8Bit(argv[2]), QString::fromLocal8Bit(argv[6]).toInt());
	}
	// Developer hook: Skippy.exe --test-sort <outBase> <folder|-> <0|1 subfolders> [profileDestination]
	if ((argc == 5 || argc == 6) && QString(argv[1]) == "--test-sort")
	{
		const QString folder{ QString::fromLocal8Bit(argv[3]) };
		w.RunTestSort(QString::fromLocal8Bit(argv[2]), folder == "-" ? QString() : folder, QString(argv[4]) == "1",
			argc == 6 ? QString::fromLocal8Bit(argv[5]) : QString());
	}
	// Developer hook: Skippy.exe --test-ui-gaps <out.txt> <seconds>: how long the window stops reacting after start
	// (a 20 ms timer; any gap over 200 ms is the UI thread being busy).
	if (argc == 4 && QString(argv[1]) == "--test-ui-gaps")
	{
		const QString outPath{ QString::fromLocal8Bit(argv[2]) };
		const int secs{ QString(argv[3]).toInt() };
		auto started{ std::make_shared<QElapsedTimer>() };
		started->start();
		auto last{ std::make_shared<qint64>(0) };
		auto gaps{ std::make_shared<QStringList>() };
		auto* t{ new QTimer(&w) };
		QObject::connect(t, &QTimer::timeout, &w, [=, &w]
			{
				const qint64 now{ started->elapsed() };
				if (now - *last > 200) gaps->append(QString("at %1 ms: %2 ms").arg(*last).arg(now - *last));
				*last = now;
				if (now > secs * 1000)
				{
					QFile f(outPath);
					if (f.open(QIODevice::WriteOnly)) f.write((gaps->isEmpty() ? QString("no gap over 200 ms") : gaps->join("\n")).toUtf8());
					w.close();
					QApplication::quit();
				}
			});
		t->start(20);
	}
	// Developer hook: Skippy.exe --test-windows <out.txt> <work folder> <rag|settings|filter|chats|broken> (see DevWindowTest.cpp)
	if (argc == 5 && QString(argv[1]) == "--test-windows")
		QTimer::singleShot(1500, &w, [&w, argv] { QApplication::exit(RunWindowTests(w, QString::fromLocal8Bit(argv[2]), QString::fromLocal8Bit(argv[3]), QString(argv[4]))); });
	// Developer hook: Skippy.exe --test-replay <scenario.json> <out.json> (see DevReplayTest.cpp)
	if (replay) QTimer::singleShot(300, &w, [&w, argv] { DevReplay::Run(w, QString::fromLocal8Bit(argv[3])); });
	// Developer hook: Skippy.exe --test-pipeline <outBase> <preset> <folder> <planDir>
	if (argc == 6 && QString(argv[1]) == "--test-pipeline")
		w.RunTestPipeline(QString::fromLocal8Bit(argv[2]), QString::fromLocal8Bit(argv[3]), QString::fromLocal8Bit(argv[4]), QString::fromLocal8Bit(argv[5]));
	// Developer hook: Skippy.exe --test-quick-close <ms>  (closes the window after <ms>, like a user closing it quickly)
	if (argc == 3 && QString(argv[1]) == "--test-quick-close")
	{
		const int ms{ QString(argv[2]).toInt() };
		QTimer::singleShot(ms, &w, [&w] { w.close(); QApplication::quit(); });
	}
	// Developer hook: Skippy.exe --test-setup <out.png> [AI name]: the first-start window after its checks. With a name
	// ("Claude"), presses that AI's button once and saves <out>_1.png (at once) and <out>_2.png (8 s later). Use it only
	// with a stand-in program in the test profile: the real button installs or signs in.
	if ((argc == 3 || argc == 4) && QString(argv[1]) == "--test-setup")
	{
		const QString outPath{ QString::fromLocal8Bit(argv[2]) }, press{ argc == 4 ? QString::fromLocal8Bit(argv[3]) : QString() };
		auto* d{ new SetupDialog(&w) };
		d->show();
		QTimer::singleShot(9000, d, [d, outPath, press]
			{
				d->grab().save(outPath, "PNG");
				if (press.isEmpty()) { QApplication::quit(); return; }
				for (QPushButton* b : d->findChildren<QPushButton*>())
					if (b->accessibleName() == press) b->click();
				QTimer::singleShot(700, d, [d, outPath] { d->grab().save(outPath + "_1.png", "PNG"); });
				QTimer::singleShot(8000, d, [d, outPath] { d->grab().save(outPath + "_2.png", "PNG"); QApplication::quit(); });
			});
	}
	if ((argc == 3 || argc == 4) && QString(argv[1]) == "--dump-ui")   // optional: wait in ms
	{
		QString outPath{ QString::fromLocal8Bit(argv[2]) };
		QTimer::singleShot(argc == 4 ? QString(argv[3]).toInt() : 400, &w, [&w, outPath]
			{
				w.grab().save(outPath, "PNG");
				QApplication::quit();
			});
	}
#endif
	return app.exec();
}
