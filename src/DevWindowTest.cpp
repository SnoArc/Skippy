// Developer hook: Skippy.exe --test-windows <out.txt> <work folder> <rag|settings|filter|chats|several|broken|links|commands>
// "commands": needs the file server; SKIPPY_TEST_LOCAL_ARGS must give it an index and history of its own.
// Presses the real buttons of the knowledge base, Settings and filter windows and writes one ok/FAIL line per check
// (checklist F1–F3, batch 8). Use it only with SKIPPY_TEST_PROFILE: it saves settings and adds test documents.
// "broken": started from a copy of the program folder whose rag/RagServer.exe cannot run, or is missing, and whose
// LocalFiles.Startup.exe is a stand-in. "links": SKIPPY_TEST_URL is a page on a local web server (tests/run_links.py).
#include "DevWindowTest.h"
#if !defined(NDEBUG) || defined(SKIPPY_DEV_TOOLS)
#include "AiSetup.h"
#include "AppConfig.h"
#include "Bubble.h"
#include "ChatStore.h"
#include "ChatWindow.h"
#include "CommandsDialog.h"
#include "HistoryDialog.h"
#include "LlmClient.h"
#include "LinkPicker.h"
#include "Memory.h"
#include "MemoryDialog.h"
#include "NamesDialog.h"
#include "PhotosDialog.h"
#include "PreviewPanel.h"
#include "ProjectDialog.h"
#include "Projects.h"
#include "QuickOpen.h"
#include "RagIngest.h"
#include "RagPanel.h"
#include "Retriever.h"
#include "SettingsDialog.h"
#include "SetupDialog.h"
#include "SortingDialog.h"

#include <QPageSize>
#include <QLinearGradient>
#include <QPainter>
#include <QRandomGenerator>
#include <QPdfWriter>
#include <QApplication>
#include <QCheckBox>
#include <QComboBox>
#include <QDir>
#include <QElapsedTimer>
#include <QEventLoop>
#include <QFile>
#include <QInputDialog>
#include <QKeyEvent>
#include <QKeySequenceEdit>
#include <QLabel>
#include <QLineEdit>
#include <QListWidget>
#include <QMenu>
#include <QMessageBox>
#include <QPlainTextEdit>
#include <QProcess>
#include <QPushButton>
#include <QRadioButton>
#include <QScrollArea>
#include <QSettings>
#include <QTableWidget>
#include <QTextBrowser>
#include <QTextDocument>
#include <QTimer>
#include <QToolButton>
#include <QStackedWidget>
#include <QSystemTrayIcon>
#include <QTreeWidget>
#include <QTreeWidgetItemIterator>
#include <algorithm>
#include <filesystem>
#include <fstream>
#include <functional>
#include <utility>
#include <windows.h>

struct DevWindowTest
{
	QStringList log;
	QStringList boxes;                                   // texts of the message boxes that appeared
	QMessageBox::StandardButton answer{ QMessageBox::No };
	QString pick;   // presses the button whose text starts like this instead
	QString work;
	int failed{ 0 };
	QString outPath;

	void Check(const QString& name, bool ok, const QString& detail = {})
	{
		if (!ok) failed++;
		log << QString(ok ? "ok   " : "FAIL ") + name + (detail.isEmpty() ? QString() : "   [" + QString(detail).replace('\n', ' ').left(300) + "]");
		QFile f(outPath + ".progress");   // shows where a test that never ends has stopped
		if (f.open(QIODevice::Append)) f.write((log.last() + '\n').toUtf8());
	}

	static bool Wait(const std::function<bool()>& done, int ms = 60000)
	{
		QElapsedTimer t;
		t.start();
		while (!done())
		{
			if (t.elapsed() > ms) return false;
			QEventLoop loop;
			QTimer::singleShot(20, &loop, &QEventLoop::quit);
			loop.exec();
		}
		return true;
	}

	// Answers every message box after noting its text.
	void AnswerBoxes(QObject* owner)
	{
		auto* t{ new QTimer(owner) };
		QObject::connect(t, &QTimer::timeout, owner, [this]
			{
				auto* box{ qobject_cast<QMessageBox*>(QApplication::activeModalWidget()) };
				if (!box) return;
				boxes << box->text();
				QAbstractButton* b{ box->button(answer) };
				if (!pick.isEmpty()) for (QAbstractButton* x : box->buttons()) if (x->text().startsWith(pick)) b = x;
				if (b) b->click(); else box->accept();
			});
		t->start(60);
	}

	QString File(const QString& name, const QString& text) const
	{
		QFile f(work + "/" + name);
		if (f.open(QIODevice::WriteOnly)) f.write(text.toUtf8());
		return QFileInfo(f).absoluteFilePath();
	}

	void Rag()
	{
		QSettings().setValue("sharedRagDir", work + "/shared");
		QSettings().setValue("ragUnchecked", QStringList{ "s999:doc:gone", "docs:section:s998" });
		QDir().mkpath(work + "/shared");
		Retriever r;
		RagPanel panel;
		panel.SetBackend(&r);
		panel.show();
		QJsonObject last;
		QString lastError;
		int lastId{ -1 };
		QObject::connect(&r, &Retriever::Result, &panel, [&](int id, const QJsonObject& o) { lastId = id; last = o; });
		QObject::connect(&r, &Retriever::Error, &panel, [&](int id, const QString& e) { if (id >= 0) { lastId = id; lastError = e; } });
		r.Op(1, QJsonObject{ { "op", "add_section" }, { "title", "田中太郎の資料" }, { "scope", "shared" } });
		Check("section created", Wait([&] { return lastId == 1; }) && lastError.isEmpty(), lastError);
		const QString sid{ last.value("section").toString() };
		panel.Load();
		const auto sections{ panel.UserSections() };
		Check("section listed", sections.size() == 1);

		// R11b: loaded text is not thrown away without asking.
		{
			AddDocDialog d(&r, sections, sid, &panel);
			d.m_fromText->setChecked(true);
			d.m_paste->setPlainText("# 担当\n\n担当は**田中**太郎です。[写真](file:///C:/Windows/notepad.exe) ![x](file:///C:/Windows/Web/Wallpaper/Windows/img0.jpg)\n\n# 連絡先\n\n電話 012-123-4567");
			d.m_clean->setChecked(false);
			d.open();
			d.m_start->click();
			Wait([&] { return !d.m_busy; });
			boxes.clear();
			answer = QMessageBox::No;
			d.reject();
			Check("R11b cancel asks first", boxes.size() == 1 && d.isVisible(), boxes.join(" / "));
			d.m_save->click();
			Check("document saved", Wait([&] { return !d.isVisible(); }) && d.AnySaved(), d.m_status->text());
		}

		// R15: text corrected while the other documents are still read is kept.
		// R11: closing during saving finishes the current document and the panel knows about it.
		{
			AddDocDialog d(&r, sections, sid, &panel);
			d.m_fromFile->setChecked(true);
			d.m_files = { File("a.txt", "一つ目"), File("b.txt", "二つ目"), File("c.txt", "三つ目") };
			d.m_clean->setChecked(false);
			d.open();
			d.m_start->click();
			Wait([&] { return d.m_items.size() == 3 && d.m_items[0].ready; });
			d.m_list->setCurrentRow(1);   // a finished document can be corrected after selecting it
			d.m_list->setCurrentRow(0);
			const bool editing{ d.m_busy && !d.m_preview->isReadOnly() };
			d.m_preview->setPlainText("一つ目 修正済み");
			Wait([&] { return !d.m_busy; });
			Check("R15 correction kept", editing && d.m_preview->toPlainText() == "一つ目 修正済み" && d.m_items[0].md == "一つ目 修正済み",
				QString("editing=%1 ").arg(editing) + d.m_preview->toPlainText());
			boxes.clear();
			d.m_save->click();
			d.reject();
			const bool stillOpen{ d.isVisible() };
			Check("R11 closing waits for the document being saved", Wait([&] { return !d.isVisible(); }) && stillOpen && d.m_items[0].saved && !d.m_items[1].saved
				&& d.AnySaved() && boxes.isEmpty(), d.m_items[0].status + " / " + d.m_items[1].status);
		}
		panel.Load();

		// R12: in update mode the source cannot be exchanged.
		{
			const QString src{ File("a.txt", "一つ目 新しい版") };
			AddDocDialog d(&r, sections, sid, &panel, QJsonObject{ { "id", "x" }, { "title", "a" }, { "source", src } });
			d.m_clean->setChecked(false);
			Check("R12 source locked", !d.m_fromUrl->isEnabled() && !d.m_fromText->isEnabled() && !d.m_browse->isEnabled() && d.m_urls->isReadOnly());
		}

		// R24
		QStringList wrong;
		for (const char* u : { "http://192.168.1.5/a", "http://10.0.0.8:8080/", "http://172.20.1.1/", "http://intranet/wiki", "http://files.local/", "http://localhost:3000/", "http://[fe80::1]/", "http://localhost./", "http://2130706433/", "http://[::ffff:10.0.0.1]/", "http://0.0.0.0/" })
			if (!AddDocDialog::IsInternalUrl(QUrl(u))) wrong << u;
		for (const char* u : { "https://example.com/", "http://172.32.0.1/", "http://8.8.8.8/", "https://www.mlit.go.jp/a" })
			if (AddDocDialog::IsInternalUrl(QUrl(u))) wrong << u;
		Check("R24 internal addresses", wrong.isEmpty(), wrong.join(" "));
		{
			AddDocDialog d(&r, sections, sid, &panel);
			d.m_urls->setPlainText("http://192.168.250.250/x");
			d.m_clean->setChecked(true);
			d.m_cleanProvider->setCurrentIndex(d.m_cleanProvider->findData("google"));
			d.open();
			boxes.clear();
			answer = QMessageBox::Cancel;
			d.m_start->click();
			Check("R24 asks before an internal page goes to a cloud AI", boxes.size() == 1 && !d.m_busy, boxes.join(" / "));
			answer = QMessageBox::No;
		}

		// R8: the preview and the text for the AI hide the marked name.
		lastId = -1;
		r.Op(2, QJsonObject{ { "op", "redact" }, { "section", sid }, { "text", "田中太郎" } });
		Wait([&] { return lastId == 2; });
		panel.Load();
		QTreeWidgetItem* root{};
		for (int i{ 0 }; i < panel.m_tree->topLevelItemCount(); i++)
			if (panel.m_tree->topLevelItem(i)->childCount() > 0) root = panel.m_tree->topLevelItem(i);
		Check("documents in the tree", root && root->childCount() == 2, root ? QString::number(root->childCount()) : QString("none"));
		if (root)
		{
			panel.ShowContent(root->child(0));
			const QString shown{ panel.m_view->toPlainText() };
			Check("R8 preview", shown.contains("■■") && !shown.contains("田中") && !shown.contains("太郎"), shown);
			Check("R9 no pictures or files from a document", !panel.m_view->loadResource(QTextDocument::ImageResource, QUrl("file:///C:/Windows/Web/Wallpaper/Windows/img0.jpg")).isValid()
				&& !panel.m_view->openLinks());
			lastId = -1;
			r.RagSearch(3, { "担当は誰ですか" }, panel.Selection(), 6, {});
			Wait([&] { return lastId == 3; }, 120000);
			const QString sent{ QString::fromUtf8(QJsonDocument(last).toJson()) };
			Check("R8 search result", sent.contains("■■") && !sent.contains("田中") && !sent.contains("太郎"), sent.left(250));

			// R6: choices of sections that are not shown now (offline folder) survive a change.
			root->child(0)->setCheckState(0, Qt::Unchecked);
			const QStringList off{ QSettings().value("ragUnchecked").toStringList() };
			Check("R6 other choices kept", off.contains("s999:doc:gone") && off.size() >= 2, off.join(" "));
		}

		Backup(panel, r, sid);

		// R10: a question waiting for the search engine gets an answer when the settings change.
		lastId = -1;
		lastError.clear();
		r.RagSearch(4, { "x" }, panel.Selection(), 6, {});
		r.Stop(300, true);
		Check("R10 waiting question is told", lastId == 4 && !lastError.isEmpty(), lastError);
		r.Stop();
	}

	void Broken(ChatWindow& window)
	{
		// R1: programs that cannot start.
		Retriever r;
		RagPanel panel;
		panel.SetBackend(&r);
		panel.m_retriever = &r;
		boxes.clear();
		auto* sec{ new QTreeWidgetItem(panel.m_tree, { "A" }) };
		sec->setData(0, Qt::UserRole, "section");
		sec->setData(0, Qt::UserRole + 1, "docs");
		sec->setData(0, Qt::UserRole + 2, "s1");
		panel.m_tree->setCurrentItem(sec);
		panel.UpdateCurrent();
		const bool told{ Wait([&] { return !boxes.isEmpty(); }, 5000) };
		Check("R1 update check reports the failure", told && !panel.m_busy->isVisibleTo(&panel), boxes.join(" / "));
		const int boxesBefore{ (int)boxes.size() };
		panel.Backup(work + "/never.zip");
		Check("D6 backup reports the failure", Wait([&] { return boxes.size() > boxesBefore; }, 5000) && panel.m_backup->isEnabled() && !panel.m_busy->isVisibleTo(&panel), boxes.last());
		boxes.clear();
		ChatWindow& w{ window };
		w.AttachFiles({ File("attach.txt", "text") });
		Check("D1 a text file reports the failure", Wait([&] { return !boxes.isEmpty(); }, 5000) && w.m_attachments.isEmpty(), boxes.join(" / "));
		if (AppConfig::RagServerExe().isEmpty())
		{
			// C5: there is no second engine; a missing program is named in plain words, also by a search.
			QString error;
			QObject::connect(&r, &Retriever::Error, &panel, [&](int, const QString& e) { error = e; });
			r.RagSearch(1, { "a" }, {});
			Check("C5 the missing program is named", boxes.join(" ").contains(AppConfig::RagServerMissing()) && error == AppConfig::RagServerMissing(), error);
		}

		AddDocDialog d(&r, { { "s1", "A" } }, "s1", &panel);
		d.m_fromFile->setChecked(true);
		d.m_files = { File("a.txt", "a"), File("b.txt", "b") };
		d.m_clean->setChecked(false);
		d.open();
		d.m_start->click();
		Check("R1 import reports the failure", Wait([&] { return !d.m_busy; }, 5000) && d.m_items.size() == 2 && !d.m_items[1].error.isEmpty(), d.m_items.value(0).error);
		d.m_fromUrl->setChecked(true);
		d.m_urls->setPlainText("http://localhost:9/");
		d.m_subLinks->setChecked(true);
		d.m_start->click();
		Check("R1 sub links report the failure", Wait([&] { return !d.m_busy; }, 5000) && d.m_status->text().contains("⚠"), d.m_status->text());
		d.reject();

		// S9: the stand-in needs 3 s and answers 1. Never the real program: it would change this PC's logon task.
		const bool standIn{ QFileInfo(AppConfig::FindLocalStartupExe()).absolutePath() == QCoreApplication::applicationDirPath() && QFile::exists(QCoreApplication::applicationDirPath() + "/stand-in.txt") };
		Check("S9 stand-in present", standIn);
		if (!standIn) return;
		SettingsDialog s;
		s.open();
		for (const char* name : { "ログオン自動更新を登録", "登録解除" })
		{
			QPushButton* b{};
			for (QPushButton* x : s.findChildren<QPushButton*>()) if (x->text() == I18nText(name)) b = x;
			boxes.clear();
			QElapsedTimer t;
			t.start();
			if (b) b->click();
			const qint64 blocked{ t.elapsed() };
			Check(QString("S9 failure is told, window not blocked"), b && blocked < 500 && Wait([&] { return !boxes.isEmpty(); }, 10000)
				&& boxes.first().contains("ポリシー") && b->isEnabled(), QString("%1 ms ").arg(blocked) + boxes.join(" / "));
		}
		s.reject();
	}

	// Sub links: the pages outside the folder of the start page are offered in a list, nothing of them is ticked.
	void Links()
	{
		Retriever r;
		AddDocDialog d(&r, { { "s1", "A" } }, "s1");
		const QString start{ qEnvironmentVariable("SKIPPY_TEST_URL") };
		bool accept{ false }, tick{ false };
		QString seen, count;
		QTimer t;
		QObject::connect(&t, &QTimer::timeout, &d, [&]
			{
				auto* p{ qobject_cast<LinkPicker*>(QApplication::activeModalWidget()) };
				if (!p) return;
				QStringList rows;
				for (int i{ 0 }; i < p->m_tree->topLevelItemCount(); i++)
				{
					QTreeWidgetItem* g{ p->m_tree->topLevelItem(i) };
					rows << g->text(0).section('/', 1) + ":" + g->text(1) + (g->checkState(0) == Qt::Checked ? "+" : "-") + QString::number(g->childCount());
					if (tick && g->text(0).endsWith("/kanji/")) g->child(0)->setCheckState(0, Qt::Checked);
				}
				seen = rows.join(" ");
				if (const QString shot{ qEnvironmentVariable("SKIPPY_TEST_SHOT") }; !shot.isEmpty()) p->grab().save(shot + ".list.png");
				Wait([] { return false; }, 100);
				count = p->m_count->text();
				accept ? p->accept() : p->reject();
			});
		auto run = [&]
			{
				seen.clear();
				d.m_fromUrl->setChecked(true);
				d.m_urls->setPlainText(start);
				d.m_subLinks->setChecked(true);
				d.m_start->click();
				Wait([&] { return !d.m_busy && d.m_linkQueue.isEmpty() && (!seen.isEmpty() || !d.m_subLinks->isChecked()); }, 20000);
				Wait([] { return false; }, 200);
			};
		d.open();
		t.start(50);
		run();
		Check("groups, only the folder is ticked", seen == QString(":%1+1 lists/:%1+1 kanji/:%2-2").arg(I18n::T("%1 ページ").arg(1), I18n::T("%1 ページ").arg(3)), seen);
		Check("cancel leaves the address as it was", d.m_urls->toPlainText() == start && d.m_subLinks->isChecked(), d.m_status->text());
		accept = tick = true;
		run();
		Check("one heading ticked", d.m_urls->toPlainText().split('\n').size() == 4 && !d.m_subLinks->isChecked() && count.contains("4"), d.m_urls->toPlainText() + " / " + count + " / " + d.m_status->text());
		t.stop();
		d.m_urls->setPlainText("http://127.0.0.1:9/a/b");
		d.m_subLinks->setChecked(true);
		d.m_start->click();
		Check("a page that cannot be opened is told", Wait([&] { return !d.m_busy; }, 20000) && d.m_status->text().contains("⚠"), d.m_status->text());

		// Text that is on every page is left out; a page read again alone (update) uses the pages of the import before.
		const QString base{ start.section('/', 0, 2) };
		d.m_subLinks->setChecked(false);
		d.m_clean->setChecked(false);
		auto load = [&](const QStringList& pages) { d.m_urls->setPlainText(pages.join("\n")); d.m_start->click(); return Wait([&] { return !d.m_busy; }, 30000); };
		answer = QMessageBox::Yes;
		const QStringList words{ base + "/word/1", base + "/word/2", base + "/word/3" };
		const bool loaded{ load(words) };
		QStringList got;
		for (const auto& it : d.m_items) got << QString(it.md).replace('\n', '|') + " <" + it.status + ">";
		Check("repeated text left out, labels stay", loaded && d.m_items.size() == 3 && d.m_items[1].md.contains("Strokes:") && d.m_items[1].md.contains("Word number 2")
			&& !d.m_items[1].md.contains("Quick search") && !d.m_items[1].md.contains("help text") && d.m_items[1].leftOut > 0 && d.m_items[1].status.contains(QString::number(d.m_items[1].leftOut)), got.join(" / "));
		if (const QString shot{ qEnvironmentVariable("SKIPPY_TEST_SHOT") }; !shot.isEmpty()) d.grab().save(shot);
		const QString sha{ d.m_items.value(1).rawSha };
		d.m_dropRepeats->setChecked(false);
		Check("switched off: the whole page, same fingerprint", load(words) && d.m_items[1].md.contains("help text") && d.m_items[1].rawSha == sha && d.m_items[1].leftOut == 0, d.m_items.value(1).status);
		d.m_dropRepeats->setChecked(true);
		Check("two pages only: nothing to compare, whole pages", load(words.mid(0, 2)) && d.m_items[1].md.contains("help text"), d.m_items.value(1).status);

		QList<LinkPicker::Link> many;
		for (int i{ 0 }; i < 5000; i++) many << LinkPicker::Link{ QString("https://example.com/k/%1").arg(i), QString::number(i), QString("H%1").arg(i / 100), "example.com/k/", false };
		QElapsedTimer clock;
		clock.start();
		LinkPicker big({ "https://example.com/l/a" }, many, {});
		big.show();
		big.m_tree->topLevelItem(1)->setCheckState(0, Qt::Checked);
		Wait([] { return false; }, 1);
		const qint64 ms{ clock.elapsed() };
		Check("5000 pages stay quick", ms < 1500 && big.Selected().size() == 5001 && big.m_count->text().contains("5001"), QString("%1 ms ").arg(ms) + big.m_count->text());
		big.m_tree->topLevelItem(1)->child(0)->setCheckState(0, Qt::Unchecked);
		Check("a heading can be taken out again", big.Selected().size() == 4901 && big.m_tree->topLevelItem(1)->checkState(0) == Qt::PartiallyChecked);
		big.m_tree->topLevelItem(1)->setCheckState(0, Qt::Unchecked);
		big.m_tree->topLevelItem(0)->setCheckState(0, Qt::Unchecked);
		Wait([] { return false; }, 50);
		Check("nothing ticked, nothing to use", !big.m_ok->isEnabled());
		d.reject();
	}

	static QString I18nText(const char* jp) { return QString::fromUtf8(jp); }

	void Settings()
	{
		QSettings st;
		for (const char* k : { "backendDir", "llamaModelDir", "llamaNumCtx", "llamaIdleSeconds" }) st.remove(k);
		auto save = [](SettingsDialog& d)
			{
				for (QPushButton* b : d.findChildren<QPushButton*>()) if (b->text() == I18n::T("保存")) { b->click(); return; }
			};
		{
			SettingsDialog d;
			d.open();
			d.m_userName->setText("  Sam <b> ");
			save(d);
			ChatWindow w;
			Check("a name is saved, greeted as plain text", st.value("userName").toString() == "Sam <b>" && w.m_hello->text().contains("Sam <b>") && w.m_hello->textFormat() == Qt::PlainText, w.m_hello->text());
			{
				SetupDialog setup;
				const bool shown{ setup.m_name->text() == "Sam <b>" };
				setup.m_name->setText("");
				setup.reject();   // "later" keeps what was typed
				w.UpdateGreeting();
				Check("the setup window shows it; empty = no name", shown && !st.contains("userName") && w.m_hello->text() == "Skippy", w.m_hello->text());
			}
			QStringList fixed;
			for (const char* k : { "backendDir", "llamaModelDir" }) if (st.contains(k)) fixed << k;
			Check("S1 found paths are not saved as fixed ones", !d.isVisible() && fixed.isEmpty(), fixed.join(" "));
		}
		{
			SettingsDialog d;
			d.open();
			d.m_backendDir->setText(work + "/gone");
			d.m_llamaDir->setText(work + "/models");
			save(d);
			Check("S1 a typed path is saved", st.value("llamaModelDir").toString() == work + "/models" && st.value("backendDir").toString() == work + "/gone");
			Check("S1 a path that is gone is not used", AppConfig::BackendDir() != work + "/gone", AppConfig::BackendDir());
			st.remove("backendDir");
			st.remove("llamaModelDir");
		}
		{
			SettingsDialog d;
			d.open();
			boxes.clear();
			d.m_llamaNumCtx->setText("100");
			save(d);
			Check("S4 wrong number is told, window stays", boxes.size() == 1 && d.isVisible() && st.value("llamaNumCtx").toInt() != 100, boxes.join(" / "));
			d.m_llamaNumCtx->setText("");
			d.m_llamaIdle->setText("60");
			save(d);
			Check("S4 empty = default, right number saved", !d.isVisible() && !st.contains("llamaNumCtx") && st.value("llamaIdleSeconds").toInt() == 60);
		}
		{
			SettingsDialog d;
			d.open();
			boxes.clear();
			answer = QMessageBox::No;
			emit AiSetup::Instance().SignInFinished("claude", false, "テストの失敗");
			Check("S20 failed sign-in is told although another program is in front", boxes.size() == 1 && boxes.first().contains("テストの失敗"),
				QString("active=%1 ").arg(d.isActiveWindow()) + boxes.join(" / "));
			d.WatchSignIn("claude");
			d.m_claudeSignedIn = true;
			Check("S10 checking ends when this account is signed in", Wait([&] { return !d.m_watch->isActive(); }, 5000));
			d.reject();
		}
	}

	// Several files at once: all kept and read in order, one that cannot be read does not stop the others.
	void Several(ChatWindow& w)
	{
		auto pdf = [this](const QString& name, const QStringList& pages)
			{
				const QString path{ work + "/" + name };
				QPdfWriter out(path);
				out.setPageSize(QPageSize(QPageSize::A4));
				QPainter p(&out);
				p.setFont(QFont("Yu Gothic UI", 20));
				for (int i{ 0 }; i < pages.size(); i++)
				{
					if (i) out.newPage();
					p.drawText(QRect(400, 400, 8000, 2000), pages[i]);
				}
				p.end();
				return path;
			};
		const QString plan{ pdf("意匠図.pdf", { "PLAN ONE", "PLAN TWO" }) }, frame{ pdf("構造図.pdf", { "FRAME ONE" }) };
		const QString list{ File("メモ.txt", "NOTE LINE") }, bad{ File("old.doc", "x") };
		if (const QString ocr{ qEnvironmentVariable("SKIPPY_TEST_OCR") }; !ocr.isEmpty()) QSettings().setValue("drawingOcr", ocr);
		w.NewChat();
		boxes.clear();
		w.AttachFiles({ plan, bad, frame });
		Check("three chips at once", w.m_attachments.size() == 3 && !w.m_send->isEnabled());
		w.AttachFiles({ list });
		w.AttachFiles({ plan });   // the same file again
		const bool ready{ Wait([&] { return w.m_attachments.size() == 3 && w.AttachmentsReady(); }, 60000) };
		QStringList names;
		for (const auto& a : w.m_attachments) names << a.name + "=" + a.status;
		Check("all are kept, the unreadable one is told", ready && boxes.size() == 1 && boxes.first().contains("old.doc"), names.join(" / ") + " | " + boxes.join(" / "));
		w.resize(1100, 760);
		Wait([] { return false; }, 200);
		w.grab().save(work + "/several.png");
		w.RemoveAttachment(w.m_attachments[1].key);
		Check("one can be taken off", w.m_attachments.size() == 2 && w.m_chips->isVisibleTo(&w), QString::number(w.m_attachments.size()));

		LlmClient::s_testSend = [](int, const LlmRequest&) {};
		if (const int i{ w.m_mode->findData("normal") }; i >= 0) w.m_mode->setCurrentIndex(i);
		if (const int i{ w.m_provider->findData("claude") }; i >= 0) w.m_provider->setCurrentIndex(i);   // nothing is sent: s_testSend
		w.m_input->setPlainText("比べて");
		w.Send();
		if (!w.m_turns.isEmpty())
		{
			const Turn& t{ w.m_turns.last() };
			Check("both are in the question", t.docText.contains("— 構造図.pdf p.1 ===") && t.docText.contains("— 意匠図.pdf p.2 ===") && w.m_attachments.isEmpty()
				&& !w.m_chips->isVisibleTo(&w), t.docName + " | " + t.docText.simplified().left(500));
			const QStringList caches{ t.docCache.split('|', Qt::SkipEmptyParts) };
			Check("their files are kept with the chat", caches.size() == 2 && QFile::exists(caches[0]) && QFile::exists(caches[1]), t.docCache);
			w.CancelCurrent();
			const QString id{ w.m_chatId };
			w.NewChat();
			ChatStore::DeleteChat(id);
			Check("and deleted with it", !QFile::exists(caches.value(0)) && !QFile::exists(caches.value(1)));
		}
		else Check("sent", false, w.AiMissingReason());

		w.AttachFiles({ list, list + "2", frame });
		w.ClearAttachments();
		Wait([] { return false; }, 800);
		Check("taken off while reading: nothing is left", w.m_attachments.isEmpty() && w.m_readingAttachment == 0);

		// SKIPPY_TEST_GOOGLE=<model>: a made-up text longer than one message of the Google CLI, really sent (uses the account)
		if (const QString model{ qEnvironmentVariable("SKIPPY_TEST_GOOGLE") }; !model.isEmpty())
		{
			LlmClient::s_testSend = nullptr;
			LlmRequest req;
			req.provider = "google";
			req.model = model;
			req.effort = "low";
			req.system = "あなたは文章を読む係です。";
			QString text{ "合言葉その1: りんご\n" };
			for (int i{ 0 }; i < 5000; i++) text += QString("部屋%1の床は木、壁は白い紙です。\n").arg(i);
			req.messages.append({ "user", text + "合言葉その2: ぶどう\n質問: 合言葉を2つ、順番に「、」で区切って書いてください。それ以外は書かないでください。" });
			LlmClient llm;
			QString answer, error, status;
			QObject::connect(&llm, &LlmClient::Finished, &w, [&](int, const QString& a) { answer = a; });
			QObject::connect(&llm, &LlmClient::Failed, &w, [&](int, const QString& e) { error = e; });
			QObject::connect(&llm, &LlmClient::Status, &w, [&](int, const QString& s) { if (s.contains("1/2")) status = s; });
			llm.Send(1, req);
			Wait([&] { return !answer.isEmpty() || !error.isEmpty(); }, 80000);
			Check("Google gets a long text whole", answer == "りんご、ぶどう" && !status.isEmpty(), answer + error + " | " + status);
		}
	}

	// Batch 8: attachments (every file in <work folder>/attach), chat search / rename / export, history of both servers.
	void Chats(ChatWindow& w)
	{
		for (const QFileInfo& fi : QDir(work + "/attach").entryInfoList(QDir::Files, QDir::Name))
		{
			boxes.clear();
			w.AttachFiles({ fi.absoluteFilePath() });
			Wait([&] { return (!w.m_attachments.isEmpty() && w.AttachmentsReady()) || !boxes.isEmpty(); }, 180000);
			log << "     " + fi.fileName() + " -> " + (boxes.isEmpty() ? w.m_attachments.value(0).status + " | " + w.m_attachments.value(0).text.simplified().left(400) : "BOX " + boxes.join(" / ").simplified());
			if (fi.fileName().startsWith("bad")) Check("refused with a reason: " + fi.fileName(), boxes.size() == 1 && w.m_attachments.isEmpty());
			else Check("read: " + fi.fileName(), boxes.isEmpty() && w.m_attachments.value(0).text.contains("SKIPPY", Qt::CaseInsensitive));
			w.ClearAttachments();
		}
		const QString any{ QDir(work + "/attach").entryInfoList({ "*.jpg" }, QDir::Files).value(0).absoluteFilePath() };
		w.AttachFiles({ any });
		w.ClearAttachments();
		w.AttachFiles({ any });
		Wait([] { return false; }, 700);
		w.ClearAttachments();
		Wait([] { return false; }, 1500);
		Check("cancelled pictures leave nothing behind", w.m_attachments.isEmpty() && QDir(QDir::tempPath()).entryList({ "skippy_img_*" }).isEmpty()
			&& QDir(AppConfig::AppDataDir() + "/docs").entryList(QDir::Files).isEmpty(), QDir(AppConfig::AppDataDir() + "/docs").entryList(QDir::Files).join(' '));

		auto save = [](const QString& id, const QString& q, const QString& a)
			{
				Turn t; t.id = 1; t.question = q; t.answer = a; t.state = TurnState::Done;
				ChatStore::SaveChat(id, QDateTime::currentDateTime(), { t });
			};
		save("t1", "見積書はどこ", "**見積** は次のとおりです。\n\n| 名前 | 金額 |\n|---|---|\n| 外壁 | 1,200 |\n| 屋根 | 800 |\n\n- <b>一つ</b>\n- 二つ");
		save("t2", "重複を探して", "3 件ありました");
		w.RefreshChatList();
		auto rows = [&] { QStringList t; for (int i{ 0 }; i < w.m_chats->count(); i++) t << w.m_chats->item(i)->toolTip().section('\n', 0, 0) + w.m_chats->item(i)->text(); t.sort(); return t; };
		Check("both chats listed", rows() == QStringList{ "見積書はどこ", "重複を探して" }, rows().join(','));
		w.m_chatSearch->setText("外壁");
		Wait([&] { return w.m_chats->count() == 1; }, 3000);
		Check("search in the answers", rows() == QStringList{ "見積書はどこ" }, rows().join(','));
		w.m_chatSearch->setText("ない言葉");
		Wait([&] { return !rows().contains("見積書はどこ"); }, 3000);
		Check("nothing found is said and cannot be clicked", rows() == QStringList{ "見つかりませんでした" } && !w.m_chats->item(0)->flags(), rows().join(','));
		w.m_chatSearch->clear();
		Wait([&] { return w.m_chats->count() == 2; }, 3000);

		// As many and as long as in daily use: the first search reads every file.
		for (int i{ 0 }; i < 100; i++) save(QString("many%1").arg(i), "x", QString("長い回答の文章 text %1 ").arg(i).repeated(5000));
		QElapsedTimer clock;
		clock.start();
		const auto hits{ ChatStore::Search("ない言葉") };
		const qint64 firstMs{ clock.restart() };
		ChatStore::Search("長い 回答");
		const qint64 nextMs{ clock.elapsed() };
		Check("search in 100 long chats is quick", firstMs < 3000 && nextMs < 300, QString("first %1 ms, then %2 ms").arg(firstMs).arg(nextMs));
		for (int i{ 0 }; i < 100; i++) ChatStore::DeleteChat(QString("many%1").arg(i));

		w.OpenChat("t1");
		// The rename window: types a name and presses OK.
		QTimer::singleShot(300, &w, []
			{
				if (auto* d{ qobject_cast<QInputDialog*>(QApplication::activeModalWidget()) }) { d->setTextValue("山田様の見積"); d->accept(); }
			});
		w.RenameChat("t1");
		Check("renamed in the list and the title", rows().contains("山田様の見積") && w.m_title->text() == "山田様の見積", w.m_title->text());
		w.SaveChat();
		w.OpenChat("t2");
		w.OpenChat("t1");
		Check("the name stays", rows().contains("山田様の見積") && w.m_title->text() == "山田様の見積");

		// The menu of a chat row, by the button and by the right mouse button.
		QStringList entries;
		auto menu = [&]
			{
				entries.clear();
				QTimer::singleShot(300, &w, [&]
					{
						if (auto* m{ qobject_cast<QMenu*>(QApplication::activePopupWidget()) })
						{
							for (QAction* a : m->actions()) if (!a->isSeparator()) entries << a->text();
							w.grab().save(work + "/chats.png");
							m->grab().save(work + "/menu.png");
							m->close();
						}
					});
			};
		menu();
		w.m_chats->findChildren<QToolButton*>("chatMenu").first()->click();
		Wait([&] { return !entries.isEmpty(); }, 3000);
		Check("menu by the button", entries.size() == 4, entries.join(','));
		menu();
		emit w.m_chats->customContextMenuRequested(w.m_chats->visualItemRect(w.m_chats->item(0)).center());
		Check("menu by the right mouse button", entries.size() == 4, entries.join(','));

		answer = QMessageBox::No;   // do not open the file
		for (const QString& name : { "chat.pdf", "chat.txt" })
		{
			boxes.clear();
			w.ExportChat(name.endsWith("pdf") ? "t1" : "t2", work + "/" + name);
			Check("exported " + name, boxes.size() == 1 && QFileInfo(work + "/" + name).size() > 50, boxes.join(' '));
		}
		{
			QFile held(work + "/chat.pdf");
			(void)held.open(QIODevice::ReadOnly);
			const qint64 size{ held.size() };
			boxes.clear();
			w.ExportChat("t2", work + "/chat.pdf");
			Check("a file that is open is not damaged, and said so", boxes.value(0).contains("保存できませんでした") && held.size() == size, boxes.join(' '));
		}

		w.OpenHistory();
		auto* tree{ w.m_history->findChild<QTreeWidget*>() };
		Wait([&] { return !w.m_localMcp.HasPendingRequest(RequestId::Make(Req::HistoryList)); }, 60000);
		QStringList times;
		for (int i{ 0 }; i < tree->topLevelItemCount(); i++) times << tree->topLevelItem(i)->text(0);
		QStringList sorted{ times };
		std::sort(sorted.begin(), sorted.end(), std::greater<>());
		QString status;
		for (QLabel* l : w.m_history->findChildren<QLabel*>()) status += l->text();
		Check("history of this PC, newest first", !times.isEmpty() && times == sorted, QString::number(times.size()) + " " + status);
		w.m_history->grab().save(work + "/history.png");
		w.m_history->close();
		w.m_turns.clear();
		w.m_chatId.clear();
		ChatStore::DeleteChat("t1");
		ChatStore::DeleteChat("t2");
	}

	// Backup and restore with the real buttons' code (the file windows are left out).
	void Backup(RagPanel& panel, Retriever& r, const QString& sid)
	{
		const QString zip{ work + "/kb.zip" };
		auto idle = [&] { return panel.m_tool.state() == QProcess::NotRunning && !boxes.isEmpty(); };
		boxes.clear();
		panel.Backup(zip);
		Check("D6 buttons are off while it runs", !panel.m_backup->isEnabled() && !panel.m_restore->isEnabled());
		Check("D6 backup", Wait(idle) && QFileInfo(zip).size() > 100 && boxes.value(0).contains("共有 1"), boxes.join(' '));

		const int before{ panel.m_tree->topLevelItem(1)->childCount() };
		bool gone{ false };
		QObject::connect(&r, &Retriever::Result, &panel, [&](int id, const QJsonObject&) { if (id == 77) gone = true; });
		r.Op(77, QJsonObject{ { "op", "delete_section" }, { "section", sid } });
		Wait([&] { return gone; });
		panel.Load();
		Check("D6 section deleted", panel.UserSections().isEmpty());

		QStringList rows;
		auto press = [&](bool tickAll)
			{
				rows.clear();
				auto* t{ new QTimer(&panel) };
				QObject::connect(t, &QTimer::timeout, &panel, [&, t, tickAll]
					{
						auto* d{ qobject_cast<QDialog*>(QApplication::activeModalWidget()) };
						auto* list{ d ? d->findChild<QListWidget*>() : nullptr };
						if (!list) return;
						t->deleteLater();
						t->stop();
						for (int i{ 0 }; i < list->count(); i++)
						{
							rows << list->item(i)->text() + (list->item(i)->checkState() == Qt::Checked ? " [x]" : " [ ]");
							if (tickAll) list->item(i)->setCheckState(Qt::Checked);
						}
						d->grab().save(work + "/restore.png");
						d->accept();
					});
				t->start(50);
			};
		boxes.clear();
		press(false);
		panel.Restore(zip);
		Check("D6 restore of a deleted section", Wait(idle) && boxes.value(0).contains("1 セクションを復元しました") && rows.value(0).contains("今はありません") && rows.value(0).endsWith("[x]"), boxes.join(' ') + rows.join(' '));
		Check("D6 its documents are back in the list", panel.UserSections().size() == 1 && panel.m_tree->topLevelItem(1)->childCount() == before);

		boxes.clear();
		press(true);
		panel.Restore(zip);
		Check("D6 the same again: a copy is kept", Wait(idle) && boxes.value(0).contains("before_restore_") && rows.value(0).contains("今の内容と同じ") && rows.value(0).endsWith("[ ]"), boxes.join(' ') + rows.join(' '));
		QJsonObject hits;
		QObject::connect(&r, &Retriever::Result, &panel, [&](int id, const QJsonObject& o) { if (id == 78) hits = o; });
		QString problem;
		QObject::connect(&r, &Retriever::Error, &panel, [&](int id, const QString& e) { if (id == 78) problem = e; });
		for (int i{ 0 }; i < panel.m_tree->topLevelItemCount(); i++)   // R6 has switched a document off
			for (int k{ 0 }; k < panel.m_tree->topLevelItem(i)->childCount(); k++) panel.m_tree->topLevelItem(i)->child(k)->setCheckState(0, Qt::Checked);
		r.RagSearch(78, { "担当は誰ですか" }, panel.Selection(), 6, {});
		Wait([&] { return !hits.isEmpty() || !problem.isEmpty(); });
		Check("D6 the restored section can be searched, hidden text stays hidden", !QJsonDocument(hits).toJson().contains("田中") && !hits.value("parts").toArray().isEmpty(), problem + QJsonDocument(panel.Selection()).toJson(QJsonDocument::Compact) + QString::fromUtf8(QJsonDocument(hits).toJson(QJsonDocument::Compact)).left(200));

		boxes.clear();
		panel.Restore(File("notzip.zip", "text"));
		Check("D6 another file is refused", Wait(idle) && boxes.value(0).contains("バックアップではない"), boxes.join(' '));
	}

	void Filter(ChatWindow& w)
	{
		qputenv("SKIPPY_ENVTEST", "D:\\Data");
		Check("T4 variables in destinations", SortingDialog::ExpandEnv("%SKIPPY_ENVTEST%\\A 100%") == "D:\\Data\\A 100%" && SortingDialog::ExpandEnv("C:\\50% %no_such%") == "C:\\50% %no_such%",
			SortingDialog::ExpandEnv("%SKIPPY_ENVTEST%\\A 100%"));
		{
			// A plan with more items than the list holds: all or nothing, never "the ticked ones" with unlisted items behind them.
			auto plan = [](int total, const QString& drive2) {
				QJsonArray items;
				for (int i{ 0 }; i < 3; i++) items.append(QJsonObject{ { "i", i }, { "s", QString("C:\\In\\f%1.txt").arg(i) }, { "d", (i == 1 ? drive2 : QString("C:\\")) + QString("Out\\f%1.txt").arg(i) }, { "st", "ok" }, { "sz", 1 } });
				return QJsonObject{ { "plan_id", QString("p%1%2").arg(total).arg(drive2.left(1)) }, { "operation_type", "move" }, { "can_execute", true }, { "all_items", items }, { "items", items }, { "total_planned_items", total } }; };
			Bubble b(false);
			auto rows = [&] { QStringList l; for (QTreeWidgetItemIterator i(b.m_nasPlanTree); *i; ++i) if ((*i)->text(0).startsWith(QString("…"))) l << (*i)->text(0); return l.join('|'); };
			b.SetNasPlan(plan(3, "C:\\"), "pending", {}, {});
			Check("T4 a whole plan can be ticked", !b.m_planTreeReadOnly && rows().isEmpty(), rows());
			for (const QString& d : { QString("C:\\"), QString("D:\\") })
			{
				b.SetNasPlan(plan(7003, d), "pending", {}, {});
				Check("T4 a longer plan is all or nothing " + d, b.m_planTreeReadOnly && rows().contains("7000") && b.PlanExcludedIndices().isEmpty() && b.m_nasExec->isEnabled(), rows());
			}
		}
		{
			// Whatever an answer says, showing it loads no picture and reads no file or server.
			Bubble b(false);
			b.SetText("a **bold** x < y &amp; <br> `![c](d)`\n\n![one](file://10.0.0.1/s/1.png)\n\n<img src=\"file://10.0.0.1/s/2.png\">\n\n<img\nsrc=\"file://10.0.0.1/s/3.png\">\n\n"
				"<table background=\"file://10.0.0.1/s/4.png\"><tr><td style=\"background-image:url(file://10.0.0.1/s/5.png)\">cell</td></tr></table>\n\n"
				"    ```\n\n<img src=\"file://10.0.0.1/s/6.png\"> ![seven](file://10.0.0.1/s/7.png)\n\n``` a`b\n\n<img src=\"file://10.0.0.1/s/8.png\">\n\n[link](https://example.com)");
			const QString html{ b.m_text->text() };
			static const QRegularExpression loads{ "<img|background=\"|url\\(" };
			QString seen{ html };
			seen.remove(QRegularExpression("&lt;.*?&gt;")).remove(QRegularExpression("<span[^>]*>|</span>"));
			Check("T4 nothing in an answer is loaded", !seen.contains(loads), seen.mid(std::max<qsizetype>(0, seen.indexOf(loads) - 100), 300));
			QStringList gone;
			for (const char* s : { "bold", "cell", "one", "href=\"https://example.com\"", "![c](d)" }) if (!html.contains(s)) gone << s;
			Check("T4 the text of the answer is still there", gone.isEmpty(), gone.join(" | ") + " " + html.mid(std::max<qsizetype>(0, html.indexOf("example.com") - 150), 300));
			b.SetText("one <b>two\n\nthree\n\n<details>\n\nfour");
			Check("T4 a tag that is still open hides nothing", b.m_text->text().contains("three") && b.m_text->text().contains("four"), b.m_text->text().right(300));
		}
		const QString folder{ work + "/many" };
		QDir().mkpath(folder);
		for (int i{ 0 }; i < 1500; i++) File(QString("many/f%1.txt").arg(i), QString("青葉 %1 ").arg(i % 5 ? i : 0) + QString(30000, 'x'));

		w.OpenSorting(false);
		auto start = [&]
			{
				w.m_sorting->m_pipePreset->setCurrentIndex(w.m_sorting->m_pipePreset->findData(QString()));
				w.m_sorting->m_pipeFolder->setText(QDir::toNativeSeparators(folder));
				w.m_sorting->m_pipeReqAny->setText("青葉");
				w.m_sorting->m_pipeRunBtn->click();
			};
		Wait([&] { return w.m_sorting->m_pipePresetsLoaded; });
		QJsonObject args;
		QObject::connect(w.m_sorting, &SortingDialog::pipelineRunRequested, w.m_sorting, [&](const QJsonObject& a) { args = a; });
		w.m_sorting->m_pipeAdvToggle->setChecked(true);
		w.m_sorting->m_pipeJsonEdit->setPlainText("[{\"name\":\"big\",\"label\":\"9 GB+\",\"min_size_bytes\":9999999999}]");
		w.m_sorting->m_pipeAdvToggle->setChecked(false);
		start();
		const QString sent{ QString::fromUtf8(QJsonDocument(args).toJson(QJsonDocument::Compact)) };
		Check("T3 text in the closed JSON editor is not used", sent.contains("require_words") && !sent.contains("9999999999"), sent);
		Check("T2 button becomes Stop", w.m_sorting->m_pipeRunBtn->text().contains(I18n::T("停止")) && w.m_sorting->m_pipeRunBtn->isEnabled());
		QElapsedTimer t;
		t.start();
		w.m_sorting->m_pipeRunBtn->click();
		const bool ended{ Wait([&] { return !w.m_sorting->m_pipeBusy; }, 30000) };
		Check("T2 Stop ends the run", ended && w.m_sorting->m_pipeTable->rowCount() == 0 && !w.m_localMcp.HasPendingRequest(RequestId::Make(Req::SortingPipeRun)),
			QString("%1 ms ").arg(t.elapsed()) + w.m_sorting->m_pipeStatus->text());

		start();
		w.m_sorting->close();
		QCoreApplication::sendPostedEvents(w.m_sorting, QEvent::DeferredDelete);   // a nested event loop does not delete it
		Check("T1 window gone", !w.m_sorting);
		w.OpenSorting(false);
		const QString before{ w.m_sorting->m_pipeStatus->text() };
		t.restart();
		const bool gone{ Wait([&] { return !w.m_localMcp.HasPendingRequest(RequestId::Make(Req::SortingPipeRun)); }, 30000) };
		Wait([] { return false; }, 300);
		Check("T1 closing the window ends the run; a new window stays clean", gone && !w.m_sortingPipeStopped && w.m_sorting->m_pipeStatus->text() == before,
			QString("%1 ms ").arg(t.elapsed()) + w.m_sorting->m_pipeStatus->text());
		start();
		const bool ran{ Wait([&] { return !w.m_sorting->m_pipeBusy; }, 120000) };
		Check("filter still works", ran && w.m_sorting->m_pipeTable->rowCount() > 0, w.m_sorting->m_pipeStatus->text());

		const QString out{ QDir::toNativeSeparators(work) + "\\Out" };
		const int turns{ (int)w.m_turns.size() };
		w.SubmitSortingOrganizePlan("copy", { { QDir::toNativeSeparators(folder) + "\\f1.txt", out }, { QDir::toNativeSeparators(folder) + "\\f2.txt", out.toUpper() + "\\" } });
		Check("T4 one folder in two spellings", w.m_turns.size() == turns + 1 && (w.m_turns.last().question.contains("1 か所") || w.m_turns.last().question.contains("1 folder")), w.m_turns.isEmpty() ? QString() : w.m_turns.last().question);
		Wait([&] { return !w.Busy(); }, 60000);
		ChatStore::DeleteChat(w.m_chatId);   // the test chat never stays
		w.m_turns.clear();
		w.m_chatId.clear();
	}

	// Quick open. On a real screen (QT_QPA_PLATFORM=windows) the keys are really pressed, and the tray and a second start
	// are tried too; the window is seen for a few seconds.
	void Quick(ChatWindow& w)
	{
		QToolButton* refresh{ std::exchange(w.m_localRefresh, nullptr) };   // no index of the whole PC
		Wait([] { return false; }, 1500);
		w.m_localRefresh = refresh;
		const bool real{ QGuiApplication::platformName() == "windows" };
		QSettings st;
		for (const char* k : { "quickOpen", "quickOpenKey", "keepRunning", "quickOpenTakenShown", "trayHintShown" }) st.remove(k);
		auto seq = [](const char* s) { return QKeySequence(QString(s), QKeySequence::PortableText); };
		const QKeySequence key{ seq("Ctrl+Alt+Shift+F11") };
		{
			QPixmap sizes(400, 270);   // the icon as Windows shows it, for looking at
			sizes.fill(QColor("#202020"));
			QPainter p(&sizes);
			int x{ 270 };
			p.drawPixmap(4, 4, ChatWindow::AppIcon().pixmap(256));
			for (const int s : { 48, 32, 16 }) { p.drawPixmap(x, 10, ChatWindow::AppIcon().pixmap(s)); x += s + 8; }
			p.end();
			sizes.save(work + "/icon.png");
		}
		Check("standard shortcut", QuickOpen::On() && QuickOpen::Key() == seq("Ctrl+Alt+K") && !QuickOpen::KeepRunning());
		QStringList bad;
		for (const char* s : { "K", "Shift+K", "Ctrl+C", "Alt+F4", "Meta+K", "Ctrl+K, Ctrl+L", "Ctrl+Left", "" }) if (QuickOpen::Usable(seq(s))) bad << s;
		for (const char* s : { "Ctrl+Alt+K", "Ctrl+Alt+Space", "Ctrl+Shift+!", "Alt+F1", "Ctrl+Alt+1" }) if (!QuickOpen::Usable(seq(s))) bad << s;
		Check("which keys can be used", bad.isEmpty(), bad.join(" | "));

		// Settings: a wrong or taken one is told and nothing is saved.
		RegisterHotKey(nullptr, 77, MOD_CONTROL | MOD_ALT | MOD_SHIFT, VK_F10);   // "another program"
		auto save = [](SettingsDialog& d) { for (QPushButton* b : d.findChildren<QPushButton*>()) if (b->text() == I18n::T("保存")) { b->click(); return; } };
		{
			SettingsDialog d;
			d.open();
			boxes.clear();
			d.m_quickKey->setKeySequence(seq("Shift+K"));
			save(d);
			d.m_quickKey->setKeySequence(seq("Ctrl+Alt+Shift+F10"));
			save(d);
			Check("settings refuse a wrong and a taken shortcut", boxes.size() == 2 && boxes[1].contains("F10") && d.isVisible() && !st.contains("quickOpenKey"), boxes.join(" / "));
			Wait([] { return false; }, 200);
			d.grab().save(work + "/settings.png");
			d.m_quickKey->setKeySequence(key);
			save(d);
			Check("and save a good one", !d.isVisible() && QuickOpen::Key() == key);
		}
		QuickOpen::Save(true, seq("Ctrl+Alt+Shift+F10"), false);
		w.StartQuickOpen();
		const QString note{ w.m_slashPill->isVisible() ? w.m_slashPill->text() : QString() };
		Check("a taken shortcut is told at the start", note.contains("F10"), note);
		UnregisterHotKey(nullptr, 77);
		QuickOpen::Save(true, key, false);
		w.StartQuickOpen();
		Check("it is ours now", w.m_quick->m_listening && !QuickOpen::Free(key));

		auto press = [&]
			{
				if (!real) { PostMessageW((HWND)w.m_quick->m_window, WM_HOTKEY, 1, 0); Wait([] { return false; }, 300); return; }
				const WORD keys[]{ VK_CONTROL, VK_MENU, VK_SHIFT, VK_F11 };
				INPUT in[8]{};
				for (int i{ 0 }; i < 8; i++)
				{
					in[i].type = INPUT_KEYBOARD;
					in[i].ki.wVk = keys[i < 4 ? i : 7 - i];
					if (i > 3) in[i].ki.dwFlags = KEYEVENTF_KEYUP;
				}
				SendInput(8, in, sizeof(INPUT));
				Wait([] { return false; }, 700);
			};
		auto state = [&] { return QString("visible=%1 minimized=%2 active=%3").arg(w.isVisible()).arg(w.isMinimized()).arg(w.isActiveWindow()); };
		auto front = [&] { return w.isVisible() && !w.isMinimized() && w.isActiveWindow() && (!real || GetForegroundWindow() == (HWND)w.winId()); };
		w.showMinimized();
		Wait([] { return false; }, 500);
		press();
		Check("the shortcut brings the window to the front", front(), state());
		Check("ready to type", w.m_input->hasFocus());
		press();
		Check("pressed again: away", w.isMinimized() && w.isVisible(), state());
		press();
		{
			MemoryDialog d(&w);
			d.open();
			Wait([] { return false; }, 300);
			press();
			Check("a waiting question stays in front", d.isVisible() && w.isVisible() && !w.isMinimized() && d.isActiveWindow(), state());
			d.close();
		}
		Check("a second start opens its own window while this one is visible", !w.m_quick->onStartedAgain());
		w.close();
		Check("without the option, closing closes", !w.isVisible() && w.m_hiddenDialogs.isEmpty() && !w.StaysInTray());
		w.show();
		{
			// What the setup program sends before it replaces the files.
			MSG m{};
			m.message = WM_QUERYENDSESSION;
			m.lParam = ENDSESSION_CLOSEAPP;
			qintptr yes{ 0 };
			const bool asked{ w.nativeEventFilter("windows_generic_MSG", &m, &yes) };
			w.m_historyUndoOpId = "x";
			qintptr no{ 1 };
			w.nativeEventFilter("windows_generic_MSG", &m, &no);
			w.m_historyUndoOpId.clear();
			m.lParam = 0;
			const bool shutdown{ w.nativeEventFilter("windows_generic_MSG", &m, &yes) };
			Check("an update may close it, but not in the middle of file work", asked && yes == 1 && no == 0 && !shutdown);
			m.lParam = ENDSESSION_CLOSEAPP;
			m.message = WM_ENDSESSION;
			m.wParam = TRUE;
			w.nativeEventFilter("windows_generic_MSG", &m, &yes);
			Check("closed for the update", Wait([&] { return !w.isVisible(); }));
			w.m_closeNow = false;
			w.show();
		}

		if (real && QSystemTrayIcon::isSystemTrayAvailable())
		{
			st.setValue("trayHintShown", true);   // no message on the user's screen
			QuickOpen::Save(true, key, true);
			w.StartQuickOpen();
			w.OpenHistory();
			Wait([] { return false; }, 400);
			w.close();
			Wait([] { return false; }, 400);
			Check("closed to the tray, with its windows", !w.isVisible() && w.StaysInTray() && w.m_history && !w.m_history->isVisible(), state());
			{ QMessageBox message; message.setText("x"); message.open(); message.close(); }   // must not end the program
			Wait([] { return false; }, 300);
			press();
			Check("back with the shortcut", front() || (w.isVisible() && !w.isMinimized() && w.m_history && w.m_history->isVisible()), state());
			if (w.m_history) w.m_history->close();
			w.close();
			// Starting Skippy again shows this one and ends by itself.
			QProcess second;
			second.start(QCoreApplication::applicationFilePath(), QStringList{});
			const bool ended{ Wait([&] { return second.state() == QProcess::NotRunning; }, 15000) };
			if (!ended) second.kill();
			Check("a second start shows the hidden window", ended && second.exitCode() == 0 && w.isVisible(), state());
			w.HideToTray();
			w.m_quitting = true;
			QCloseEvent e;
			w.closeEvent(&e);
			Check("Quit really closes", e.isAccepted());
		}
		for (const char* k : { "quickOpen", "quickOpenKey", "keepRunning", "quickOpenTakenShown", "trayHintShown" }) st.remove(k);
	}

	// A PDF with one line of text per page.
	void Pdf(const QString& name, const QStringList& pages) const
	{
		QPdfWriter pdf(work + "/" + name);
		pdf.setPageSize(QPageSize(QPageSize::A4));
		pdf.setResolution(100);
		QPainter p(&pdf);
		p.setFont(QFont("Arial", 24));
		for (int i{ 0 }; i < pages.size(); i++)
		{
			if (i) pdf.newPage();
			p.drawText(QRect(20, 20 + i * 200, 700, 300), Qt::TextWordWrap, pages[i]);
		}
	}

	// The preview beside the results: every kind of file, the tables that open it, the sorting window.
	void Preview(ChatWindow& w)
	{
		QToolButton* refresh{ std::exchange(w.m_localRefresh, nullptr) };   // no index of the whole PC
		Wait([] { return false; }, 1500);
		w.m_localRefresh = refresh;
		QSettings().setValue("privatePathsHintShown", true);
		w.resize(1300, 850);
		w.show();
		const QString in{ work + "/files" };
		QDir(in).removeRecursively();
		QDir().mkpath(in + "/folder/inner");
		QImage red(800, 400, QImage::Format_RGB32);
		red.fill(QColor(200, 30, 30));
		red.save(in + "/red.png");
		red.save(in + "/broken name ends.jpg");
		Pdf("files/three.pdf", { "First page", "Second page", "Third page" });
		File("files/utf8.txt", QString::fromUtf8("こんにちは utf8"));
		{ QFile f(in + "/sjis.txt"); if (f.open(QIODevice::WriteOnly)) f.write("\x82\xb1\x82\xf1\x82\xc9\x82\xbf\x82\xcd sjis"); }
		{ QFile f(in + "/data.bin"); if (f.open(QIODevice::WriteOnly)) f.write(QByteArray(5000, '\0')); }
		{ QFile f(in + "/bad.pdf"); if (f.open(QIODevice::WriteOnly)) f.write("%PDF-1.4 nothing"); }
		File("files/empty.log", "");
		File("files/long.csv", QString(100000, 'c'));
		File("files/cloud.txt", "in the cloud");
		SetFileAttributesW(reinterpret_cast<const wchar_t*>(QDir::toNativeSeparators(in + "/cloud.txt").utf16()), FILE_ATTRIBUTE_OFFLINE);
		QFile::copy("tests/fixtures/preview/letter.docx", in + "/letter.docx");
		PreviewPanel& p{ *w.m_preview };
		auto see = [&](const QString& name)
			{
				if (!p.isVisible() || p.m_path != in + "/" + name) p.Show(in + "/" + name);
				Wait([&] { return !p.m_thread && !p.m_note->text().startsWith(I18n::T("読み込み中…")); }, 20000);
			};
		auto picture = [&](const QString& name) { Wait([] { return false; }, 250); w.grab().save(work + "/" + name + ".png"); };
		auto text = [&] { return p.m_stack->isVisibleTo(&p) && p.m_stack->currentWidget() == p.m_text ? p.m_text->toPlainText() : QString("(none) ") + p.m_note->text(); };
		auto image = [&] { return p.m_stack->isVisibleTo(&p) && p.m_stack->currentWidget() == p.m_picture ? p.m_picture->image : QImage(); };

		Check("closed at first", !p.isVisible());
		see("red.png");
		Check("a picture", image().size() == QSize(800, 400) && qRed(image().pixel(5, 5)) == 200 && p.m_note->text().contains("800"), p.m_note->text());
		picture("picture");
		see("three.pdf");
		const QImage first{ image() };
		Check("a PDF: the first page", first.height() == 1800 && p.m_pages == 3 && p.m_pageBar->isVisible() && !p.m_prev->isEnabled(), QString("%1x%2 %3 pages %4").arg(first.width()).arg(first.height()).arg(p.m_pages).arg(p.m_note->text()));
		picture("pdf");
		p.m_next->click();
		see("three.pdf");
		Check("the next page", p.m_page == 1 && !image().isNull() && image() != first && p.m_prev->isEnabled(), p.m_pageText->text());
		p.m_next->click();
		see("three.pdf");
		Check("the last page", p.m_page == 2 && !p.m_next->isEnabled(), p.m_pageText->text());
		see("utf8.txt");
		Check("a text (UTF-8)", text() == QString::fromUtf8("こんにちは utf8") && !p.m_pageBar->isVisible(), text());
		see("sjis.txt");
		Check("a text (Shift_JIS)", text() == QString::fromUtf8("こんにちは sjis"), text());
		bool isText{ false };
		const QString last{ FilePreview::DecodeText("2026\x94\x4e", isText) };
		Check("the last character of a short Shift_JIS text", last == QString::fromUtf8("2026年"), last);
		const QString cut{ FilePreview::DecodeText(QByteArray(FilePreview::MaxText - 1, 'a') + "\xe5", isText) };
		Check("a character cut in half at the end of the part that is read", cut == QString(FilePreview::MaxText - 1, 'a'), cut.right(5));
		see("long.csv");
		Check("a long text: the beginning", text().size() == 64 * 1024 && p.m_note->isVisible(), p.m_note->text());
		see("letter.docx");
		Check("a Word file", text().contains("Electricity bill March 2026"), text());
		see("folder");
		Check("a folder: what is in it", text().contains("inner"), text());
		see("cloud.txt");
		Check("a file that is only in the cloud is not opened", text().startsWith("(none)") && p.m_note->text() == I18n::T("このファイルはクラウドにだけあります。表示するとダウンロードされるため、開いていません。"), text());
		for (const char* n : { "bad.pdf", "empty.log", "data.bin", "gone.txt" })
		{
			see(n);
			Check(QString("%1: says why there is nothing").arg(n), text().startsWith("(none)") && p.m_note->isVisible() && p.m_note->text().size() > 5, p.m_note->text());
		}
		Check("no file is held open", QFile::remove(in + "/three.pdf") && QFile::remove(in + "/red.png"));
		red.save(in + "/red.png");
		for (int i{ 0 }; i < 30; i++) { p.Show(in + "/red.png", false); p.Show(in + "/utf8.txt", false); }
		see("utf8.txt");
		Check("many rows quickly: the last one is shown", text() == QString::fromUtf8("こんにちは utf8"), text());
		p.hide();

		// The result table of a real search and its keys.
		File("files/copy a.txt", QString(4000, 's'));
		File("files/copy b.txt", QString(4000, 's'));
		w.m_input->setPlainText("/dupes " + QDir::toNativeSeparators(in));
		w.Send();
		Wait([&] { return !w.Busy() && !w.m_turns.isEmpty() && w.m_turns.last().bot; }, 30000);
		Bubble* b{ w.m_turns.isEmpty() ? nullptr : w.m_turns.last().bot };
		if (!b || b->m_dupTree->topLevelItemCount() == 0) { Check("the duplicates are listed", false, w.m_turns.isEmpty() ? "no turn" : w.m_turns.last().error); return; }
		QTreeWidgetItem* group{ b->m_dupTree->topLevelItem(0) };
		b->m_dupTree->setCurrentItem(group->child(0));
		Check("choosing a row alone opens nothing", !p.isVisible());
		for (QPushButton* x : b->m_dupBox->findChildren<QPushButton*>()) if (x->text() == I18n::T("プレビュー")) x->click();
		Check("the button shows the chosen copy", p.isVisible() && p.m_path == group->child(0)->data(0, Qt::UserRole).toString(), p.m_path);
		b->m_dupTree->setCurrentItem(group->child(1));
		Check("the preview follows the row", p.m_path == group->child(1)->data(0, Qt::UserRole).toString(), p.m_path);
		Wait([&] { return !p.m_thread; });
		picture("dupes");
		p.hide();
		QJsonArray rows;
		for (const char* n : { "red.png", "utf8.txt" }) rows << QJsonObject{ { "name", n }, { "path", QDir::toNativeSeparators(in + "/" + n) }, { "size_bytes", 100 } };
		b->SetNasResults({ { "items", rows }, { "total_count", 2 } });
		b->m_nasResTable->setCurrentCell(1, 1);
		QKeyEvent space(QEvent::KeyPress, Qt::Key_Space, Qt::NoModifier);
		QCoreApplication::sendEvent(b->m_nasResTable, &space);
		Check("Space opens it from the results", p.isVisible() && p.m_path.endsWith("utf8.txt"), p.m_path);
		QCoreApplication::sendEvent(b->m_nasResTable, &space);
		Check("Space again closes it", !p.isVisible());
		const QString chat{ w.m_chatId };
		w.NewChat();
		ChatStore::DeleteChat(chat);

		w.OpenSorting(true, in);
		Wait([&] { return w.m_sorting->m_table->rowCount() > 3; }, 30000);
		PreviewPanel& q{ *w.m_sorting->m_preview };
		w.m_sorting->m_table->setCurrentCell(0, 1);
		for (QPushButton* x : w.m_sorting->findChildren<QPushButton*>()) if (x->text() == I18n::T("プレビュー") && x->isVisible()) x->click();
		Check("in the sorting window too", q.isVisible() && QFileInfo::exists(q.m_path), q.m_path);
		Wait([&] { return !q.m_thread; });
		Wait([] { return false; }, 250);
		w.m_sorting->grab().save(work + "/sorting.png");
		w.m_sorting->close();
	}

	// "/photos" and "/similar". Nothing goes to the Recycle Bin: that plan is only made.
	void Photos(ChatWindow& w)
	{
		QToolButton* refresh{ std::exchange(w.m_localRefresh, nullptr) };   // no index of the whole PC
		Wait([] { return false; }, 1500);
		w.m_localRefresh = refresh;
		QSettings().setValue("privatePathsHintShown", true);
		w.resize(1100, 800);
		w.show();
		const QString in{ work + "/camera" }, out{ work + "/sorted" };
		QDir(in).removeRecursively();
		QDir(out).removeRecursively();
		QDir().mkpath(in + "/album");
		auto scene = [](quint32 seed)
			{
				QImage img(1600, 1200, QImage::Format_RGB32);
				QLinearGradient g(0, 0, 1600, 1200);
				g.setColorAt(0, QColor(40, 60, 120));
				g.setColorAt(1, QColor(230, 200, 150));
				QPainter p(&img);
				p.fillRect(img.rect(), g);
				QRandomGenerator r(seed);
				for (int i{ 0 }; i < 14; i++)
				{
					p.setBrush(QColor(r.bounded(256), r.bounded(256), r.bounded(256)));
					p.setPen(Qt::NoPen);
					p.drawEllipse(r.bounded(1300), r.bounded(900), 150 + r.bounded(350), 150 + r.bounded(350));
				}
				p.end();
				return img;
			};
		const QImage beach{ scene(1) };
		beach.save(in + "/IMG_20260314_101500.jpg", "JPG", 92);
		beach.scaled(800, 600, Qt::IgnoreAspectRatio, Qt::SmoothTransformation).save(in + "/from chat.jpg", "JPG", 60);
		scene(2).save(in + "/IMG_20250705_090000.jpg", "JPG", 90);
		scene(3).save(in + "/album/IMG_20230101_000001.jpg", "JPG", 90);
		{ QFile f(in + "/VID_20250705_120000.mp4"); if (f.open(QIODevice::WriteOnly)) f.write(QByteArray(3000, 'v')); }
		File("camera/notes.txt", "no photo");
		{ QFile f(in + "/from chat.jpg"); if (f.open(QIODevice::ReadWrite)) f.setFileTime(QDateTime(QDate(2024, 12, 24), QTime(12, 0)), QFileDevice::FileModificationTime); }
		auto type = [&](const QString& s) { w.m_input->setPlainText(s); w.Send(); };
		auto idle = [&] { Wait([&] { return !w.Busy(); }, 40000); };
		auto last = [&]() -> Turn& { return w.m_turns.last(); };
		auto dialog = [&](const std::function<void(PhotosDialog&)>& f)
			{
				auto* t{ new QTimer(&w) };
				QObject::connect(t, &QTimer::timeout, &w, [t, f] { if (auto* d{ qobject_cast<PhotosDialog*>(QApplication::activeModalWidget()) }) { t->stop(); t->deleteLater(); f(*d); } });
				t->start(50);
			};

		// --- photos that look alike
		type("/similar " + QDir::toNativeSeparators(in));
		idle();
		if (w.m_turns.isEmpty() || !last().bot || !last().bot->m_dupTree || last().bot->m_dupTree->topLevelItemCount() == 0)
		{
			Check("similar photos are listed", false, w.m_turns.isEmpty() ? "no turn" : last().error + last().answer);
			return;
		}
		Bubble& b{ *last().bot };
		QTreeWidgetItem* group{ b.m_dupTree->topLevelItem(0) };
		Check("one pair of the same picture, and not the others", b.m_dupTree->topLevelItemCount() == 1 && group->childCount() == 2, group->text(0));
		Check("the large one is kept; its size and the other's", group->child(0)->text(0).contains("IMG_20260314") && group->child(0)->text(0).contains("1600×1200")
			&& group->child(1)->text(0).contains("800×600") && group->child(0)->text(1) != group->child(1)->text(1), group->child(0)->text(0) + " | " + group->child(1)->text(0) + " | " + group->child(1)->text(1));
		Check("nothing is ticked, no button for all", group->child(1)->checkState(0) == Qt::Unchecked && !b.m_dupRecycleBtn->isEnabled() && !b.m_dupAllBtn->isVisibleTo(&b));
		Check("the answer counts the photos", last().answer.contains('4') && last().answer.contains("1"), last().answer);
		b.SetDuplicateKeep(group->child(1));
		Wait([] { return false; }, 100);
		group = b.m_dupTree->topLevelItem(0);
		Check("keeping the other one: its size goes with it, still no tick", group->child(0)->text(0).contains("from chat") && group->child(0)->text(0).contains("800×600")
			&& group->child(1)->text(0).contains("1600×1200") && group->child(1)->checkState(0) == Qt::Unchecked, group->child(0)->text(0) + " | " + group->child(1)->text(0));
		b.SetDuplicateKeep(group->child(1));
		group = b.m_dupTree->topLevelItem(0);
		b.m_dupTree->setCurrentItem(group->child(1));
		w.ShowPreview(in + "/from chat.jpg", true);
		Wait([] { return false; }, 700);
		Check("the card fits beside the preview", b.m_dupRecycleBtn->mapTo(&w, QPoint(b.m_dupRecycleBtn->width(), 0)).x() <= w.m_preview->mapTo(&w, QPoint(0, 0)).x(),
			QString("%1 of %2").arg(b.m_dupRecycleBtn->mapTo(&w, QPoint(b.m_dupRecycleBtn->width(), 0)).x()).arg(w.m_preview->mapTo(&w, QPoint(0, 0)).x()));
		w.grab().save(work + "/similar.png");
		w.ShowPreview(in + "/from chat.jpg", false);
		group->child(1)->setCheckState(0, Qt::Checked);
		answer = QMessageBox::Yes;
		b.m_dupRecycleBtn->click();
		idle();
		const QJsonObject bin{ last().nasPlan };
		Check("Recycle Bin: a plan for the ticked photo only", last().nasPlanState == "pending" && QString::fromUtf8(QJsonDocument(bin).toJson()).contains("from chat.jpg")
			&& !QString::fromUtf8(QJsonDocument(bin.value("items").toArray()).toJson()).contains("IMG_2025") && QFileInfo::exists(in + "/from chat.jpg"), last().nasPlanState + " " + last().error + last().answer);
		answer = QMessageBox::No;
		w.NewChat();

		// --- photos by date
		dialog([&](PhotosDialog& d)
			{
				Check("the folder typed after /photos", d.m_from->text() == QDir::toNativeSeparators(in) && !d.m_subfolders->isChecked(), d.m_from->text());
				d.m_from->setText("nowhere");
				const bool shut{ !d.m_plan->isEnabled() && !d.m_problem->text().isEmpty() };
				d.m_from->setText(QDir::toNativeSeparators(in));
				d.m_to->setText(QDir::toNativeSeparators(out));
				Check("no plan for a folder that is not there", shut && d.m_plan->isEnabled());
				Wait([] { return false; }, 150);
				d.grab().save(work + "/dialog.png");
				d.m_plan->click();
			});
		type("/photos " + QDir::toNativeSeparators(in));
		idle();
		if (w.m_turns.isEmpty()) { Check("a plan for the photos", false, "no turn"); return; }
		const int id{ last().id };
		Check("a plan, nothing moved yet", last().nasPlanState == "pending" && QFileInfo::exists(in + "/IMG_20260314_101500.jpg") && !QFileInfo::exists(out), last().nasPlanState + " " + last().error + last().answer);
		Check("it says where the dates come from", last().answer.contains(QString(I18n::T("名前の中の日付 %1 件")).arg(3)) && last().answer.contains(QString(I18n::T("ファイルの日付 %1 件（保存した日のことがあります）")).arg(1)), last().answer);
		Wait([] { return false; }, 250);
		w.grab().save(work + "/plan.png");
		answer = QMessageBox::Yes;
		w.ExecuteNasPlan(id);
		Wait([&] { return w.Find(id)->nasPlanState == "done"; }, 15000);
		Check("run: year and month folders", QFileInfo::exists(out + "/2026/2026-03/IMG_20260314_101500.jpg") && QFileInfo::exists(out + "/2025/2025-07/VID_20250705_120000.mp4")
			&& QFileInfo::exists(out + "/2024/2024-12/from chat.jpg") && QFileInfo::exists(in + "/notes.txt") && QFileInfo::exists(in + "/album/IMG_20230101_000001.jpg"), w.Find(id)->nasOpSummary);
		w.UndoNasOp(id);
		Wait([&] { return w.Find(id)->nasPlanState == "undone"; }, 15000);
		Check("undone: back in the folder", QFileInfo::exists(in + "/IMG_20260314_101500.jpg") && QFileInfo::exists(in + "/from chat.jpg"));
		answer = QMessageBox::No;

		// A folder without photos: said, and no plan card.
		QDir().mkpath(work + "/nothing");
		dialog([&](PhotosDialog& d) { d.m_to->setText(QDir::toNativeSeparators(out)); d.m_plan->click(); });
		type("/photos " + QDir::toNativeSeparators(work + "/nothing"));
		idle();
		Check("no photos: said, no plan", last().answer.contains(I18n::T("整理する写真はありませんでした。")) && last().nasPlanState != "pending", last().answer + last().error + last().nasPlanState);
		w.NewChat();
		for (const ChatStore::Entry& c : ChatStore::ListChats()) ChatStore::DeleteChat(c.id);
	}

	// "/names": reading, the question to the AI (nothing is really sent: s_testSend), the plan, running it and back.
	void Names(ChatWindow& w)
	{
		QToolButton* refresh{ std::exchange(w.m_localRefresh, nullptr) };   // no index of the whole PC
		Wait([] { return false; }, 1500);
		w.m_localRefresh = refresh;
		QSettings().setValue("privatePathsHintShown", true);
		QSettings().remove("namesWishes");
		w.resize(1100, 800);
		w.show();
		const QString in{ work + "/files" };
		QDir(in).removeRecursively();
		QDir().mkpath(in);
		File("files/doc1.txt", "Electricity bill\nMarch 2026\nExample Power Company");
		File("files/doc2.txt", "Rental contract for the flat, signed 2025-04-01");
		{ QFile f(in + "/doc2.txt"); if (f.open(QIODevice::ReadWrite)) f.setFileTime(QDateTime::currentDateTime().addSecs(-3600), QFileDevice::FileModificationTime); }   // the list is newest first
		File("files/good name.txt", "good name indeed, nothing else to say");
		File("files/keys.txt", "-----BEGIN RSA PRIVATE KEY-----\nMIIEpAIBAAKCAQEA\n-----END RSA PRIVATE KEY-----");
		QFile::copy("tests/fixtures/preview/letter.docx", in + "/letter.docx");
		{
			QImage note(1200, 500, QImage::Format_RGB32);
			note.fill(Qt::white);
			{ QPainter p(&note); p.setFont(QFont("Arial", 40)); p.drawText(QRect(60, 60, 1100, 400), Qt::TextWordWrap, "Router at home\npassword: Walrus2026"); }
			note.save(in + "/router.png");
		}
		{
			// A scan: a PDF with only a picture in it.
			QImage page(1654, 2339, QImage::Format_RGB32);
			page.fill(Qt::white);
			{ QPainter p(&page); p.setFont(QFont("Arial", 40)); p.drawText(QRect(150, 200, 1400, 900), Qt::TextWordWrap, "Water invoice January 2026\nCity Water Works"); }
			QPdfWriter pdf(in + "/scan_0043.pdf");
			pdf.setPageSize(QPageSize(QPageSize::A4));
			QPainter p(&pdf);
			p.drawImage(QRect(0, 0, pdf.width(), pdf.height()), page);
		}
		QString asked;
		LlmClient::s_testSend = [&](int id, const LlmRequest& r)
			{
				asked = r.system + "\n\n" + r.messages.last().text;
				QStringList l;
				const QStringList names{ "scan_0043.pdf", "Water: invoice", "doc1.txt", "2026-03 Electricity bill.txt", "doc2.txt", "2026-03 Electricity bill", "letter.docx", "Letter from the power company" };
				static const QRegularExpression file{ "File (\\d+), current name: (.*)" };
				for (auto it{ file.globalMatch(r.messages.last().text) }; it.hasNext(); )
				{
					const auto m{ it.next() };
					const qsizetype at{ names.indexOf(m.captured(2)) };
					l << QString("{\"n\": %1, \"name\": %2}").arg(m.captured(1), at < 0 ? "null" : "\"" + names[at + 1] + "\"");
				}
				QTimer::singleShot(50, &w.m_llm, [&w, id, l] { emit w.m_llm.Finished(id, "[" + l.join(", ") + "]", {}, {}); });
			};
		auto type = [&](const QString& s) { w.m_input->setPlainText(s); w.Send(); };
		auto whenOpen = [&](const std::function<void(NamesDialog&)>& f)
			{
				auto* t{ new QTimer(&w) };
				QObject::connect(t, &QTimer::timeout, &w, [&w, t, f] { if (w.m_names && w.m_names->isVisible()) { t->stop(); t->deleteLater(); f(*w.m_names); } });
				t->start(50);
			};
		auto row = [](NamesDialog& d, const QString& name) { for (int r{ 0 }; r < d.m_table->rowCount(); r++) if (d.m_table->item(r, 1)->text() == name) return r; return -1; };
		auto now = [&](NamesDialog& d, const QString& name) { const int r{ row(d, name) }; return r < 0 ? QString("no row") : d.m_table->item(r, 2)->text() + "|" + d.m_table->item(r, 3)->text(); };

		// File contents may not be sent: nothing to press, except for the AI on this PC.
		QSettings().setValue("allowContentSend", false);
		bool shut{ false };
		whenOpen([&](NamesDialog& d) { shut = !d.m_suggest->isEnabled(); d.reject(); });
		type("/names " + QDir::toNativeSeparators(in));
		QSettings().setValue("allowContentSend", true);
		Check("sending contents is off: cannot start", shut && asked.isEmpty());

		whenOpen([&](NamesDialog& d)
			{
				Check("the files are listed, nothing is read or sent yet", d.m_table->rowCount() == 7 && asked.isEmpty() && !d.m_plan->isEnabled(), QString::number(d.m_table->rowCount()));
				d.m_wishes->setText("company first");
				// Stopped while the files are read, and again while a scan is recognized: the late answers are not taken for those of the next run.
				d.m_suggest->click();
				d.m_suggest->click();
				Check("stopped", !d.m_busy && !w.m_localMcp.HasPendingRequest(RequestId::Make(Req::NamesRead, d.Run() - 1)));
				d.m_suggest->click();
				Wait([&] { return d.m_thread != nullptr; }, 20000);
				d.m_suggest->click();
				const bool still{ d.m_thread != nullptr };
				d.m_suggest->click();
				Wait([&] { return !d.m_busy; }, 40000);
				Check("stopped twice, then to the end", still && d.m_toRecognize.isEmpty() && d.m_asked.isEmpty(), QString("%1 %2 %3").arg(still).arg(d.m_toRecognize.size()).arg(d.m_status->text()));
				Check("a password in a picture is not sent", !asked.contains("Walrus") && !asked.contains("router.png") && now(d, "router.png") == "|" + I18n::T("パスワードや鍵のようなものが入っているので読みません"), now(d, "router.png"));
				Check("the AI gets the beginning of each file and the wishes", asked.contains("Example Power Company") && asked.contains("Electricity bill March 2026") && asked.contains("company first"), asked.right(600));
				Check("a scan is read on this PC", asked.contains("Water invoice", Qt::CaseInsensitive), now(d, "scan_0043.pdf"));
				Check("a file with a key in it is not sent", !asked.contains("PRIVATE KEY") && !asked.contains("keys.txt") && now(d, "keys.txt") == "|" + I18n::T("パスワードや鍵のようなものが入っているので読みません"), now(d, "keys.txt"));
				Check("the new names", now(d, "doc1.txt") == "2026-03 Electricity bill.txt|" && now(d, "scan_0043.pdf") == "Water invoice.pdf|" && now(d, "letter.docx") == "Letter from the power company.docx|",
					now(d, "doc1.txt") + " / " + now(d, "scan_0043.pdf") + " / " + now(d, "letter.docx"));
				Check("two files never get the same name", now(d, "doc2.txt") == "2026-03 Electricity bill (2).txt|", now(d, "doc2.txt"));
				Check("a good name stays", now(d, "good name.txt").startsWith("|") && d.Renames().size() == 4, now(d, "good name.txt"));
				d.m_table->item(row(d, "doc2.txt"), 2)->setText("Flat: contract");
				Check("the user's own name is made valid", now(d, "doc2.txt") == "Flat contract.txt|", now(d, "doc2.txt"));
				d.m_table->item(row(d, "letter.docx"), 0)->setCheckState(Qt::Unchecked);
				Check("without a tick it is left out", d.Renames().size() == 3 && d.m_plan->text().contains('3'), d.m_plan->text());
				d.m_table->setCurrentCell(row(d, "scan_0043.pdf"), 1);
				d.m_preview->Show(d.m_rows[row(d, "scan_0043.pdf")].path);
				Wait([&] { return !d.m_preview->m_thread; });
				Wait([] { return false; }, 250);
				d.grab().save(work + "/names.png");
				d.m_plan->click();
			});
		type("/names " + QDir::toNativeSeparators(in));
		Wait([&] { return !w.Busy() && !w.m_turns.isEmpty() && w.m_turns.last().nasPlanState == "pending"; }, 30000);
		const int id{ w.m_turns.isEmpty() ? 0 : w.m_turns.last().id };
		Check("a plan, nothing renamed yet", id && w.Find(id)->nasPlanState == "pending" && QFileInfo::exists(in + "/doc1.txt"), id ? w.Find(id)->answer : QString());
		if (!id) return;
		QStringList shown;
		for (QTreeWidgetItemIterator i(w.Find(id)->bot->m_nasPlanTree); *i; ++i) shown << (*i)->text(0);
		Check("the plan shows the old and the new name", shown.contains("doc1.txt → 2026-03 Electricity bill.txt"), shown.join(" | "));
		Wait([] { return false; }, 250);
		w.grab().save(work + "/plan.png");
		answer = QMessageBox::Yes;
		w.ExecuteNasPlan(id);
		Wait([&] { return w.Find(id)->nasPlanState == "done"; }, 15000);
		Check("run: renamed", QFileInfo::exists(in + "/2026-03 Electricity bill.txt") && QFileInfo::exists(in + "/Water invoice.pdf") && QFileInfo::exists(in + "/Flat contract.txt")
			&& QFileInfo::exists(in + "/letter.docx") && !QFileInfo::exists(in + "/doc1.txt"), QDir(in).entryList(QDir::Files).join(", ") + " " + w.Find(id)->nasOpSummary);
		w.UndoNasOp(id);
		Wait([&] { return w.Find(id)->nasPlanState == "undone"; }, 15000);
		Check("undone: the old names", QFileInfo::exists(in + "/doc1.txt") && QFileInfo::exists(in + "/scan_0043.pdf"), QDir(in).entryList(QDir::Files).join(", "));
		answer = QMessageBox::No;

		// The AI fails: said in the window, the files stay in the list.
		LlmClient::s_testSend = [&](int askId, const LlmRequest&) { QTimer::singleShot(50, &w.m_llm, [&w, askId] { emit w.m_llm.Failed(askId, "not signed in"); }); };
		QString said;
		whenOpen([&](NamesDialog& d) { d.m_suggest->click(); Wait([&] { return !d.m_busy; }, 40000); said = d.m_status->text(); d.reject(); });
		type("/names " + QDir::toNativeSeparators(in));
		Check("an AI that does not answer", said.contains("not signed in"), said);
		LlmClient::s_testSend = {};
		const QString chat{ w.m_chatId };
		w.NewChat();
		ChatStore::DeleteChat(chat);
	}

	// New files in an inbox folder. LOCALAPPDATA must be a folder of the test (the profile is written there).
	void Alerts(ChatWindow& w)
	{
		QToolButton* refresh{ std::exchange(w.m_localRefresh, nullptr) };   // no index of the whole PC
		Wait([] { return false; }, 1500);
		w.m_localRefresh = refresh;
		if (!SettingsDialog::OrganizationProfilePath().startsWith(QDir::fromNativeSeparators(work).section('/', 0, 2), Qt::CaseInsensitive)) { Check("LOCALAPPDATA is not a test folder", false, SettingsDialog::OrganizationProfilePath()); return; }
		QSettings().setValue("privatePathsHintShown", true);
		w.resize(1100, 800);
		w.show();
		const QString in{ work + "/Inbox" }, to{ work + "/Sorted" };
		QDir(in).removeRecursively();
		QDir(to).removeRecursively();
		QDir().mkpath(in);
		QFile::remove(AppConfig::AppDataDir() + "/newfiles.json");
		w.m_newFiles = NewFiles();
		auto profile = [&](const QJsonArray& rules)
			{
				QDir().mkpath(QFileInfo(SettingsDialog::OrganizationProfilePath()).path());
				QFile f(SettingsDialog::OrganizationProfilePath());
				if (f.open(QIODevice::WriteOnly)) f.write(QJsonDocument(QJsonObject{ { "version", 1 }, { "inboxFolders", QJsonArray{ QDir::toNativeSeparators(in) } },
					{ "destinations", QJsonArray{ QJsonObject{ { "name", "docs" }, { "pattern", QDir::toNativeSeparators(to) } } } }, { "rules", rules } }).toJson());
			};
		auto put = [&](const QString& name)   // two hours old
			{
				File("Inbox/" + name, "content of " + name);
				const HANDLE h{ CreateFileW(reinterpret_cast<const wchar_t*>(QDir::toNativeSeparators(in + "/" + name).utf16()), FILE_WRITE_ATTRIBUTES, 0, nullptr, OPEN_EXISTING, 0, nullptr) };
				FILETIME t;
				GetSystemTimeAsFileTime(&t);
				ULARGE_INTEGER u{ { t.dwLowDateTime, t.dwHighDateTime } };
				u.QuadPart -= 2ull * 60 * 60 * 10000000;
				t = { u.LowPart, u.HighPart };
				SetFileTime(h, &t, nullptr, &t);
				CloseHandle(h);
			};
		profile({});
		put("old.txt");
		w.LookForNewFiles();
		Check("nothing about the files that were there", !w.m_newBar->isVisible());
		put("one.txt"); put("two.txt");
		w.LookForNewFiles();
		Check("two new files are told", w.m_newBar->isVisible() && w.m_newLabel->text().contains("Inbox") && w.m_newLabel->text().contains('2'), w.m_newLabel->text());
		Wait([] { return false; }, 200);
		w.grab().save(work + "/alert.png");
		w.m_newSort->click();
		Check("the sorting window opens with this folder", w.m_sorting && w.m_sorting->isVisible() && w.m_sorting->Folders() == QStringList{ QDir::toNativeSeparators(in) } && !w.m_newBar->isVisible(),
			w.m_sorting ? w.m_sorting->Folders().join(',') : "none");
		Wait([&] { return !w.m_localMcp.HasPendingRequest(RequestId::Make(Req::SortingList)); }, 30000);
		if (w.m_sorting) { w.m_sorting->grab().save(work + "/sort.png"); w.m_sorting->close(); }
		w.LookForNewFiles();
		Check("answered: not told again", !w.m_newBar->isVisible());

		profile({ QJsonObject{ { "name", "Texts" }, { "source", QDir::toNativeSeparators(in) }, { "operation", "move" }, { "minAgeMinutes", 60 },
			{ "buckets", QJsonArray{ QJsonObject{ { "name", "txt" }, { "extensions", QJsonArray{ "txt" } }, { "destination", QDir::toNativeSeparators(to) } } } } } });
		put("three.txt");
		w.LookForNewFiles();
		Check("the rule is named", w.m_newLabel->text().contains("Texts") && w.m_newLabel->text().contains("three.txt"), w.m_newLabel->text());
		w.m_newSort->click();
		Wait([&] { return !w.Busy() && !w.m_turns.isEmpty() && w.m_turns.last().nasPlanState == "pending"; }, 30000);
		Check("its plan is shown, nothing is moved", !w.m_turns.isEmpty() && w.m_turns.last().nasPlanState == "pending" && QFileInfo::exists(in + "/three.txt"),
			w.m_turns.isEmpty() ? QString() : w.m_turns.last().nasPlanState + " " + w.m_turns.last().error);
		if (!w.m_turns.isEmpty())
		{
			const int id{ w.m_turns.last().id };
			answer = QMessageBox::Yes;
			w.ExecuteNasPlan(id);
			Wait([&] { return w.Find(id) && w.Find(id)->nasPlanState == "done"; }, 12000);
			Check("the rule moved them", QFileInfo::exists(to + "/three.txt"), w.Find(id)->nasPlanState + " " + w.Find(id)->nasOpSummary + boxes.join(" / "));
			w.UndoNasOp(id);
			Wait([&] { return w.Find(id) && w.Find(id)->nasPlanState == "undone"; }, 12000);
			answer = QMessageBox::No;
			w.LookForNewFiles();
			Check("run and undone: the files that came back are no news", w.Find(id)->nasPlanState == "undone" && QFileInfo::exists(in + "/three.txt") && !w.m_newBar->isVisible(),
				w.Find(id)->nasPlanState + " " + w.Find(id)->nasOpSummary + boxes.join(" / "));
		}
		put("four.txt");
		w.LookForNewFiles();
		const bool shown{ w.m_newBar->isVisible() };
		NewFiles::SetOn(false);
		w.LookForNewFiles();
		Check("switched off: no line", shown && !w.m_newBar->isVisible());
		NewFiles::SetOn(true);
		const QString chat{ w.m_chatId };
		w.NewChat();
		ChatStore::DeleteChat(chat);
	}

	// Projects: the window, the chat list, and what the AI is told (nothing is really sent: s_testSend).
	void ProjectsTest(ChatWindow& w)
	{
		QToolButton* refresh{ std::exchange(w.m_localRefresh, nullptr) };   // no index of the whole PC
		Wait([] { return false; }, 1500);
		w.m_localRefresh = refresh;
		QSettings st;
		st.setValue("privatePathsHintShown", true);
		for (const char* k : { "projectsClosed", "allowContentSend", "contentBlind" }) st.remove(k);
		for (const Projects::Project& p : Projects::List()) Projects::Remove(p.id);
		for (const ChatStore::Entry& e : ChatStore::ListChats()) ChatStore::DeleteChat(e.id);
		w.resize(1100, 800);
		w.show();
		static QStringList system, user;
		LlmClient::s_testSend = [](int, const LlmRequest& req) { system << req.system; user << req.messages.last().text; };
		auto enter = [&](const QString& s)
			{
				w.m_input->setPlainText(s);
				QKeyEvent e(QEvent::KeyPress, Qt::Key_Return, Qt::NoModifier);
				QCoreApplication::sendEvent(w.m_input, &e);
			};
		auto ask = [&](const char* mode, const QString& q)
			{
				w.m_provider->setCurrentIndex(w.m_provider->findData("claude"));
				w.m_mode->setCurrentIndex(w.m_mode->findData(mode));
				system.clear();
				user.clear();
				enter(q);
				Wait([&] { return !system.isEmpty(); }, 20000);
				const QString note{ w.m_slashPill->isVisible() ? w.m_slashPill->text() : QString() };
				w.CancelCurrent();
				Wait([&] { return !w.Busy(); }, 5000);
				return note;
			};
		// "[name]" = a project, "-name" = a chat in it, "name" = another chat
		auto rows = [&]
			{
				QStringList l;
				bool inside{ false };
				for (int i{ 0 }; i < w.m_chats->count(); i++)
				{
					const QListWidgetItem* it{ w.m_chats->item(i) };
					if (const QString p{ it->data(ChatWindow::ProjectRole).toString() }; !p.isEmpty()) { l << "[" + it->toolTip() + "]"; inside = true; }
					else if (it->data(Qt::UserRole).toString().isEmpty()) inside = false;
					else l << (inside ? "-" : "") + it->toolTip().section('\n', 0, 0);
				}
				return l.join(' ');
			};

		// The window.
		const QString notes{ File("plan.txt", QString::fromUtf8("Hotel EXAMPLE booked. 予約番号 777")) }, big{ File("big.txt", QString(Projects::MaxFileText + 1, 'x')) };
		QString id;
		{
			ProjectDialog d(Projects::Project{}, &w);
			d.show();
			boxes.clear();
			d.Save();
			Check("a project needs a name", boxes.size() == 1 && Projects::List().isEmpty(), boxes.join(" / "));
			d.m_name->setText("Kyoto trip");
			d.m_instructions->setPlainText("Keep the budget under 1000.");
			d.AddFiles({ notes });
			Check("no saving while a file is read", !d.m_save->isEnabled());
			const bool read{ Wait([&] { return !d.m_reading; }, 30000) };
			Check("a file is read", read && d.m_project.files.size() == 1 && d.m_project.files[0].text.contains("EXAMPLE"), d.m_status->text() + boxes.join(" / "));
			boxes.clear();
			d.AddFiles({ big });
			Wait([&] { return !boxes.isEmpty(); }, 30000);
			Wait([&] { return !d.m_reading; }, 3000);
			Check("too much text is refused with the reason", boxes.size() == 1 && d.m_project.files.size() == 1, boxes.join(" / "));
			d.AddFiles({ notes });
			Wait([&] { return !d.m_reading; }, 30000);
			Check("the same file is there once", d.m_project.files.size() == 1);
			Wait([] { return false; }, 200);
			d.grab().save(work + "/project.png");
			d.Save();
			id = d.Result().id;
			Check("saved", !d.isVisible() && Projects::Get(id).files.size() == 1 && Projects::Get(id).instructions.startsWith("Keep"));
			ProjectDialog again(Projects::Project{}, &w);
			again.m_name->setText("KYOTO trip");
			boxes.clear();
			again.Save();
			Check("no second project of the same name", boxes.size() == 1 && Projects::List().size() == 1, boxes.join(" / "));
		}

		// Chats in it.
		w.RefreshChatList();
		w.NewChat();
		ask("normal", "outside question");
		const QString outside{ w.m_chatId };
		Check("outside: the AI hears nothing of it", !system.join("").contains("1000") && !user.join("").contains("EXAMPLE") && !system.isEmpty(), user.join(" ").right(200));
		enter("/project kyoto");
		Check("/project starts a chat in it", w.m_projectId == id && w.m_turns.isEmpty() && w.m_title->text().startsWith("Kyoto trip"), w.m_title->text());
		for (const char* mode : { "normal", "local" })
		{
			const QString q{ QString("inside ") + mode };
			ask(mode, q);
			Check(QString("inside: instructions and files go along: ") + mode, system.value(0).contains("Keep the budget under 1000.") && user.value(0).count("EXAMPLE") == 1
				&& user.value(0).indexOf("EXAMPLE") < user.value(0).lastIndexOf(q) && w.m_turns.last().projectFiles == "plan.txt", (system.isEmpty() ? w.AiMissingReason() : user.value(0)).right(300));
		}
		const QString inside{ w.m_chatId };
		Check("in the list under its project", rows() == "[Kyoto trip] -inside normal outside question", rows());
		Check("the mark says that text is sent", w.m_privacyBadge->text().contains(QString::fromUtf8("⚠")));
		Wait([] { return false; }, 200);
		w.grab().save(work + "/list.png");
		w.OpenChat(outside);
		Check("another chat is not in it", w.m_projectId.isEmpty() && !w.m_title->text().contains("Kyoto"));
		w.OpenChat(inside);
		Check("opened again: still in it", w.m_projectId == id && w.m_title->text().startsWith("Kyoto trip") && w.m_turns.value(0).projectFiles == "plan.txt", w.m_title->text());

		// Switched off: the text stays here, and both the user and the AI are told.
		st.setValue("allowContentSend", false);
		const QString note{ ask("normal", "again") };
		Check("sending contents is off: only the names go", !system.isEmpty() && !user.join("").contains("EXAMPLE") && system.value(0).contains("plan.txt") && !note.isEmpty()
			&& w.m_turns.last().projectFiles.isEmpty(), note);
		st.remove("allowContentSend");

		// Closing, searching, moving.
		emit w.m_chats->itemClicked(w.m_chats->item(0));
		Wait([] { return false; }, 200);
		Check("a click closes the project", rows() == "[Kyoto trip] outside question", rows());
		emit w.m_chats->itemClicked(w.m_chats->item(0));
		Wait([] { return false; }, 200);
		w.m_chatSearch->setText("inside");
		Wait([&] { return w.m_chats->count() == 1; }, 3000);
		Check("the search finds chats of projects", rows() == "inside normal", rows());
		w.m_chatSearch->clear();
		Wait([&] { return w.m_chats->count() > 1; }, 3000);
		w.MoveChat(outside, id);
		Check("another chat moved in", rows() == "[Kyoto trip] -inside normal -outside question" || rows() == "[Kyoto trip] -outside question -inside normal", rows());
		ChatStore::RenameChat(outside, "renamed");
		w.MoveChat(inside, {});
		Check("the open one moved out; a new name keeps the project", rows() == "[Kyoto trip] -renamed inside normal" && w.m_projectId.isEmpty() && !w.m_title->text().contains("Kyoto"), rows());
		w.SaveChat();
		QFile::remove(ChatStore::ChatsDir() + "/index.json");
		w.RefreshChatList();
		Check("the same after the list is built again", rows() == "[Kyoto trip] -renamed inside normal", rows());
		{
			QMenu menu;
			w.FillMoveMenu(&menu, outside);
			QStringList l;
			for (QAction* a : menu.actions()) if (!a->isSeparator()) l << a->text() + (a->isChecked() ? "*" : "");
			Check("the menu of a chat", l.size() == 3 && l[0] == "Kyoto trip*", l.join(" / "));
		}

		// A changed original.
		Wait([] { return false; }, 50);
		File("plan.txt", "Hotel moved to NARA");
		{
			ProjectDialog d(Projects::Get(id), &w);
			d.show();
			Check("a changed original is shown", d.m_again->isVisible() && d.m_project.files.value(0).Changed(), d.m_files->item(0)->text());
			d.m_again->click();
			Wait([&] { return !d.m_reading; }, 30000);
			Check("and read again", d.m_project.files.value(0).text.contains("NARA") && !d.m_again->isVisible());
			d.reject();
			Check("cancelled: nothing is changed", Projects::Get(id).files.value(0).text.contains("EXAMPLE"));
		}

		// A damaged one is not saved over, and is said.
		const QString path{ Projects::Dir() + "/" + id + ".json" };
		QByteArray good;
		{ QFile f(path); if (f.open(QIODevice::ReadOnly)) good = f.readAll(); }
		{ QFile f(path); if (f.open(QIODevice::WriteOnly)) f.write("{\"name\":"); }
		boxes.clear();
		w.EditProject(id);
		QFile f(path);
		(void)f.open(QIODevice::ReadOnly);
		Check("a damaged project is said and left alone", boxes.size() == 1 && f.readAll() == "{\"name\":" && Projects::List().value(0).unreadable, boxes.join(" / "));
		f.close();
		{ QFile g(path); if (g.open(QIODevice::WriteOnly)) g.write(good); }

		// Deleting it.
		w.OpenChat(outside);
		boxes.clear();
		answer = QMessageBox::No;
		w.DeleteProject(id);
		const bool kept{ boxes.size() == 1 && !Projects::Get(id).id.isEmpty() };
		answer = QMessageBox::Yes;
		w.DeleteProject(id);
		answer = QMessageBox::No;
		Check("deleted only after Yes; the chats and the original stay", kept && Projects::List().isEmpty() && ChatStore::ListChats().size() == 2 && QFileInfo::exists(notes)
			&& !w.m_title->text().contains("Kyoto") && rows().contains("renamed") && !rows().contains('['), rows() + " " + w.m_title->text());
		ask("normal", "after");
		Check("and the AI hears nothing of it any more", !system.isEmpty() && !system.join("").contains("1000") && !user.join("").contains("EXAMPLE"));
		w.NewChat();   // an open chat is saved again when the window closes
		for (const ChatStore::Entry& e : ChatStore::ListChats()) ChatStore::DeleteChat(e.id);
	}

	// "/remember" and "/memory", and what the AI is told (nothing is really sent: s_testSend).
	void Remember(ChatWindow& w)
	{
		QToolButton* refresh{ std::exchange(w.m_localRefresh, nullptr) };   // no index of the whole PC
		Wait([] { return false; }, 1500);
		w.m_localRefresh = refresh;
		QSettings st;
		st.setValue("privatePathsHintShown", true);
		st.remove("memory");
		st.remove("memoryOn");
		w.resize(1100, 800);
		w.show();
		static QStringList told;
		LlmClient::s_testSend = [](int, const LlmRequest& req) { told << req.system; };
		auto enter = [&](const QString& s)
			{
				w.m_input->setPlainText(s);
				QKeyEvent e(QEvent::KeyPress, Qt::Key_Return, Qt::NoModifier);
				QCoreApplication::sendEvent(w.m_input, &e);
			};
		// A question in a new chat of this mode; returns the instructions the AI would get.
		auto ask = [&](const char* mode)
			{
				w.m_provider->setCurrentIndex(w.m_provider->findData("claude"));
				w.m_mode->setCurrentIndex(w.m_mode->findData(mode));
				told.clear();
				enter("hello");
				Wait([&] { return !told.isEmpty(); }, 20000);
				w.CancelCurrent();
				Wait([&] { return !w.Busy(); }, 5000);
				const QString id{ w.m_chatId };
				w.NewChat();
				ChatStore::DeleteChat(id);
				return told.join('\n');
			};

		const QString none{ ask("normal") };
		Check("nothing remembered: the AI only hears that it cannot save", none.contains("/remember") != none.contains("/覚えて") && !none.contains("[Memory]") && !none.contains("【覚えていること】"),
			none.isEmpty() ? "nothing sent: " + w.AiMissingReason() : none.right(250));
		enter("/remember I prefer short answers");
		Check("/remember saves and says so, without a message in the chat", Memory::List() == QStringList{ "I prefer short answers" } && w.m_turns.isEmpty()
			&& w.m_input->toPlainText().isEmpty() && w.m_slashPill->isVisible() && w.m_slashPill->text().contains("short answers"), w.m_slashPill->text());
		Wait([] { return false; }, 200);
		w.grab().save(work + "/remembered.png");
		enter(QString::fromUtf8("／覚えて 猫の名前はモチ"));
		enter("/remember i prefer SHORT answers");
		Check("the same thing is kept once", Memory::List().size() == 2 && w.m_input->toPlainText().isEmpty(), Memory::List().join(" / "));
		boxes.clear();
		enter("/remember " + QString(301, 'x'));
		Check("too long is told, the text stays", boxes.size() == 1 && Memory::List().size() == 2 && w.m_input->toPlainText().size() > 300, boxes.join(" / "));
		for (const char* mode : { "normal", "local" })
		{
			const QString s{ ask(mode) };
			Check(QString("the AI is told in a new chat: ") + mode, s.contains("- I prefer short answers\n- " + QString::fromUtf8("猫の名前はモチ")), s.isEmpty() ? "nothing sent: " + w.AiMissingReason() : s.right(300));
		}

		{
			MemoryDialog d(&w);
			d.show();
			d.m_new->setText("I live in Tokyo");
			emit d.m_new->returnPressed();
			d.m_list->item(0)->setText("I prefer long answers");
			const bool changed{ Memory::List().value(0) == "I prefer long answers" && Memory::List().size() == 3 };
			d.m_list->item(2)->setText("  ");
			const bool back{ d.m_list->item(2)->text() == "I live in Tokyo" && !d.m_status->text().isEmpty() };
			Check("the list adds and changes; an empty line is put back", changed && back, Memory::List().join(" / "));
			d.m_list->setCurrentRow(1);
			answer = QMessageBox::No;
			d.m_delete->click();
			const bool kept{ Memory::List().size() == 3 };
			answer = QMessageBox::Yes;
			d.m_delete->click();
			answer = QMessageBox::No;
			Check("deleted only after Yes", kept && Memory::List() == QStringList{ "I prefer long answers", "I live in Tokyo" }, Memory::List().join(" / "));
			Wait([] { return false; }, 200);
			d.grab().save(work + "/memory.png");
			d.m_on->setChecked(false);
		}
		const QString off{ ask("normal") };
		Check("switched off: kept, but not sent", !off.isEmpty() && !off.contains("long answers") && Memory::List().size() == 2, off.right(200));
		enter("/remember one more");
		Check("off is mentioned when adding", Memory::List().size() == 3 && !w.m_slashPill->text().contains("one more"), w.m_slashPill->text());
		LlmClient::s_testSend = [](int, const LlmRequest&) {};
		st.remove("memory");
		st.remove("memoryOn");
	}

	// "/" commands: the real keys, and the real file server on a folder of test files.
	void SlashCommands(ChatWindow& w)
	{
		if (qEnvironmentVariable("SKIPPY_TEST_LOCAL_ARGS").isEmpty()) { Check("own index for the test", false, "SKIPPY_TEST_LOCAL_ARGS"); return; }
		// The refresh at app start would read the whole PC: this test indexes only its own folder.
		QToolButton* refresh{ std::exchange(w.m_localRefresh, nullptr) };
		Wait([] { return false; }, 1500);
		w.m_localRefresh = refresh;
		QSettings st;
		st.setValue("privatePathsHintShown", true);
		st.remove("commands");
		const QString files{ work + "/files" };
		QDir(files).removeRecursively();
		QDir().mkpath(files + "/empty");
		QDir().mkpath(files + "/copies");
		File("files/zebrainvoice 2026.txt", "one two three");
		File("files/notes.txt", "The walrusword is only written in here.");
		File("files/same.txt", QString(4000, 's'));
		File("files/copies/same again.txt", QString(4000, 's'));
		QDir().mkpath(files + "/app/src");
		File("files/app/app.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
		File("files/app/src/quokkafile.txt", "x");
		{
			// An installer from the internet: the first bytes of an MSI and the mark Windows gives a download.
			const std::filesystem::path msi{ (files + "/setup_tool.msi").toStdWString() };
			std::ofstream(msi, std::ios::binary) << "\xD0\xCF\x11\xE0\xA1\xB1\x1A\xE1" << std::string(3000, 'm');
			std::ofstream(std::filesystem::path(msi.wstring() + L":Zone.Identifier")) << "[ZoneTransfer]\r\nZoneId=3\r\n";
		}
		w.resize(1100, 800);
		w.show();
		auto key = [&](int k) { QKeyEvent e(QEvent::KeyPress, k, Qt::NoModifier); QCoreApplication::sendEvent(w.m_input, &e); };
		auto type = [&](const QString& s) { w.m_input->setPlainText(s); w.m_input->moveCursor(QTextCursor::End); };
		auto rows = [&] { QStringList l; for (int i{ 0 }; w.m_commandMenu && w.m_commandMenu->isVisible() && i < w.m_commandMenu->topLevelItemCount(); i++) l << w.m_commandMenu->topLevelItem(i)->data(0, Qt::UserRole).toString(); return l.join(' '); };
		auto marked = [&] { return w.m_commandMenu->currentItem()->data(0, Qt::UserRole).toString(); };
		auto picture = [&](const QString& name) { Wait([] { return false; }, 250); w.grab().save(work + "/" + name + ".png"); };

		// The menu.
		Check("no menu before /", rows().isEmpty());
		type("/");
		Check("/ opens the menu", rows() == "find dupes clean space sort tidy names photos similar undo ask remember memory project new model help", rows());
		const QRect menu{ w.m_commandMenu->geometry() };
		Check("above the message box, inside the window", menu.bottom() < w.m_composerBox->mapTo(&w, QPoint()).y() && menu.top() >= 0 && menu.width() == w.m_composerBox->width());
		Check("every line fits", !w.m_commandMenu->visualItemRect(w.m_commandMenu->topLevelItem(12)).isEmpty()
			&& w.m_commandMenu->viewport()->rect().contains(w.m_commandMenu->visualItemRect(w.m_commandMenu->topLevelItem(12)).center()));
		picture("menu");
		key(Qt::Key_Up);
		const QString last{ marked() };
		key(Qt::Key_Down);
		key(Qt::Key_Down);
		Check("Up and Down move and wrap", last == "help" && marked() == "dupes", last + " " + marked());
		key(Qt::Key_Escape);
		type("/d");
		Check("Esc closes it for this command", rows().isEmpty());
		type("");
		type("/d");
		Check("it comes back and narrows", rows() == "dupes", rows());
		key(Qt::Key_Tab);
		Check("Tab writes the name", Commands::Parse(w.m_input->toPlainText(), Commands::All()).command.id == Commands::Id::Dupes && w.m_input->toPlainText().endsWith(' ') && rows().isEmpty(), w.m_input->toPlainText());
		type("/find");
		key(Qt::Key_Return);
		key(Qt::Key_Return);
		Check("/find without words asks for them", w.m_input->toPlainText() == "/find " && w.m_turns.isEmpty() && w.m_slashPill->isVisible(), w.m_slashPill->text());

		// Commands that need no AI, while the chosen AI is not ready.
		w.m_provider->setCurrentIndex(w.m_provider->findData("llama"));
		type("hello");
		const bool offForAi{ !w.m_send->isEnabled() };
		type("/find zebrainvoice");
		Check("without an AI only commands can be sent", offForAi && w.m_send->isEnabled() && !w.AiMissingReason().isEmpty());

		QString err;
		Check("file server starts", w.m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err), err);
		w.m_localMcp.CallTool(RequestId::Make(Req::LocalRefresh), "refresh_local_index", QJsonObject{ { "path", QDir::toNativeSeparators(files) } });
		auto pending = [&] { return w.m_localMcp.HasPendingRequest(RequestId::Make(Req::LocalRefresh)) || w.m_localMcp.HasPendingRequest(RequestId::Make(Req::LocalContentRefresh)); };
		Check("test files indexed", Wait([&] { return !pending(); }, 40000));
		auto run = [&](const QString& s)
			{
				type(s);
				key(Qt::Key_Return);
				Wait([&] { return !w.Busy(); }, 40000);
				return w.m_turns.isEmpty() ? Turn{} : w.m_turns.last();
			};
		auto names = [](const Turn& t) { QStringList l; for (const QJsonValue& v : t.nasResults.value("items").toArray()) l << v.toObject().value("name").toString(); return l.join(", "); };
		auto told = [&](const Turn& t) { return t.answer + " | " + names(t) + " | " + t.error; };

		Turn t{ run("/find zebrainvoice 2026") };
		Check("/find by name", t.state == TurnState::Done && names(t) == "zebrainvoice 2026.txt" && t.answer.contains("zebrainvoice"), told(t));
		Check("the rows can be used in the next message", w.m_nasRowCache.value(t.id).value(1).path.endsWith("zebrainvoice 2026.txt") && w.m_mode->currentData().toString() == "local" && w.m_input->toPlainText().isEmpty());
		picture("find");
		t = run("/find walrusword");
		for (int i{ 0 }; i < 20 && names(t).isEmpty(); i++) { Wait([] { return false; }, 500); t = run("/find walrusword"); }   // the text index may still be busy
		Check("/find looks inside the files when no name matches", names(t).contains("notes.txt"), told(t));
		t = run("/find quokkafile");
		Check("/find also inside projects when there is nothing else", names(t) == "quokkafile.txt", told(t) + (t.retryArgs.contains("include_project_files") ? " second search" : " first search"));
		t = run("/find qqqxyzzy");
		Check("/find: nothing found is said", t.state == TurnState::Done && names(t).isEmpty() && t.answer.contains("qqqxyzzy"), told(t));

		t = run("/dupes " + files);
		Check("/dupes in a folder", names(t).contains("same.txt") && names(t).contains("same again.txt") && !t.nasResults.value("dup_groups").toArray().isEmpty(), told(t));
		picture("dupes");
		t = run("/clean \"" + files + "\"");
		Check("/clean", names(t).contains("setup_tool.msi") && names(t).contains("empty") && t.nasPlan.isEmpty(), told(t));
		t = run("/space " + files);
		Check("/space", names(t).contains("copies") && t.answer.contains("files"), told(t));
		picture("space");
		boxes.clear();
		int before{ (int)w.m_turns.size() };
		run("/space no such folder");
		Check("a folder that is not there is told, the text stays", boxes.size() == 1 && w.m_turns.size() == before && w.m_input->toPlainText() == "/space no such folder", boxes.join(" / "));

		// Stop, then Retry repeats the command itself.
		type("/dupes " + files);
		key(Qt::Key_Return);
		w.CancelCurrent();
		const Turn stopped{ w.m_turns.last() };
		w.Retry(stopped.id);
		Wait([&] { return !w.Busy(); }, 40000);
		Check("stopped, then retried", stopped.state == TurnState::Cancelled && w.m_turns.last().state == TurnState::Done && names(w.m_turns.last()).contains("same again.txt"), told(w.m_turns.last()));

		// The user's own commands.
		{
			CommandsDialog d(&w);
			d.show();
			d.m_name->setText("/find");
			d.m_text->setPlainText("x");
			d.m_save->click();
			const bool refused{ Commands::Custom().isEmpty() && !d.m_status->text().isEmpty() };
			d.m_name->setText("/jp");
			d.m_text->setPlainText("To Japanese: {text}");
			d.m_save->click();
			d.m_text->setPlainText("To polite Japanese: {text}");   // it stays selected: a second save changes it
			d.m_save->click();
			d.m_list->setCurrentItem(nullptr);
			d.m_name->setText("where");
			d.m_text->setPlainText("/find zebrainvoice");
			d.m_save->click();
			const auto own{ Commands::Custom() };
			Check("own commands are added and changed; built-in names refused", refused && own.size() == 2 && own[0].text == "To polite Japanese: {text}", st.value("commands").toString() + d.m_status->text());
			Wait([] { return false; }, 200);
			d.grab().save(work + "/window.png");
		}
		type("/j");
		const QString jp{ rows() };
		key(Qt::Key_Return);
		Check("own command in the menu; Enter only writes it", jp == "jp" && w.m_input->toPlainText() == "/jp " && !w.Busy(), jp + " " + w.m_input->toPlainText());
		QString q{ "/jp good morning" };
		bool plain{ false };
		Check("own command becomes its message", !w.RunCommand(q, plain) && q == "To polite Japanese: good morning", q);
		t = run("/where");
		Check("an own command can stand for a command", names(t) == "zebrainvoice 2026.txt", told(t));
		{
			const QString saved{ st.value("commands").toString() };
			Commands::SaveCustom(Commands::Custom() << Commands::MakeCustom("raw", "{text}"));
			q = "/raw /remember nothing";
			Check("words given to an own command are never run as a command", !w.RunCommand(q, plain) && plain && q == "/remember nothing", q);
			st.setValue("commands", saved);
		}
		{
			CommandsDialog d(&w);
			d.show();
			d.m_list->setCurrentItem(d.m_list->topLevelItem(0));
			answer = QMessageBox::Yes;
			d.m_delete->click();
			answer = QMessageBox::No;
			Check("own command deleted", Commands::Custom().size() == 1 && Commands::Custom()[0].names[0] == "where");
		}

		// The other ones.
		q = "/ask what is new?";
		Check("/ask goes to the knowledge base", !w.RunCommand(q, plain) && q == "what is new?" && w.m_mode->currentData().toString() == "rag", q);
		type("/model google");
		w.m_send->click();
		Check("/model chooses the AI", w.m_provider->currentData().toString() == "google" && w.m_input->toPlainText().isEmpty());
		boxes.clear();
		type("/model nosuchai");
		w.m_send->click();
		Check("/model tells what there is", boxes.size() == 1 && boxes[0].contains("Claude"), boxes.join(" / "));
		type("/undo");
		key(Qt::Key_Return);
		Check("/undo opens the history", w.m_history && w.m_history->isVisible() && w.m_input->toPlainText().isEmpty());
		if (w.m_history)
		{
			auto op = [](const char* id, bool can) { return QJsonObject{ { "op_id", id }, { "type", "move" }, { "can_undo", can }, { "item_count", 1 } }; };
			Wait([&] { return !w.m_localMcp.HasPendingRequest(RequestId::Make(Req::HistoryList)); }, 20000);
			w.m_history->SelectNewest();
			w.m_history->SetOperations({ op("bin", false), op("newest", true), op("older", true) });
			auto* tree{ w.m_history->findChild<QTreeWidget*>() };
			Check("the newest one that can be undone is marked", tree->currentItem() && tree->currentItem() == tree->topLevelItem(1));
			w.m_history->close();
		}
		QTimer::singleShot(300, &w, [&]
			{
				auto* d{ qobject_cast<CommandsDialog*>(QApplication::activeModalWidget()) };
				if (d) emit d->m_list->itemDoubleClicked(d->m_list->topLevelItem(1), 0);
			});
		type("/help");
		key(Qt::Key_Return);
		Check("/help: a double-click writes the command", Commands::Parse(w.m_input->toPlainText(), Commands::All()).command.id == Commands::Id::Find, w.m_input->toPlainText());
		const QString old{ w.m_chatId };
		type("/new");
		key(Qt::Key_Return);
		Check("/new starts a chat", w.m_chatId != old && w.m_turns.isEmpty() && w.m_input->toPlainText().isEmpty());
		ChatStore::DeleteChat(old);
		st.remove("commands");
	}
};

int RunWindowTests(ChatWindow& w, const QString& outPath, const QString& work, const QString& what)
{
	DevWindowTest t;
	t.work = QDir::fromNativeSeparators(work);
	t.outPath = outPath;
	QFile::remove(outPath + ".progress");
	QDir().mkpath(t.work);
	t.AnswerBoxes(&w);
	if (what == "rag") t.Rag();
	else if (what == "settings") t.Settings();
	else if (what == "filter") t.Filter(w);
	else if (what == "chats") t.Chats(w);
	else if (what == "several") t.Several(w);
	else if (what == "broken") t.Broken(w);
	else if (what == "links") t.Links();
	else if (what == "commands") t.SlashCommands(w);
	else if (what == "memory") t.Remember(w);
	else if (what == "quick") t.Quick(w);
	else if (what == "projects") t.ProjectsTest(w);
	else if (what == "alerts") t.Alerts(w);
	else if (what == "preview") t.Preview(w);
	else if (what == "names") t.Names(w);
	else if (what == "photos") t.Photos(w);
	else t.Check("unknown test " + what, false);
	t.log << QString("%1 checks, %2 failed").arg(t.log.size()).arg(t.failed);
	QFile f(outPath);
	if (f.open(QIODevice::WriteOnly)) f.write((t.log.join('\n') + '\n').toUtf8());
	return t.failed;
}
#endif
