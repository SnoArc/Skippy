// ChatWindow: "/" commands: the menu above the message box and what each command does (the list is in Commands.h).
#include "ChatWindow.h"
#include "Bubble.h"
#include "CommandsDialog.h"
#include "HistoryDialog.h"
#include "I18n.h"
#include "Memory.h"
#include "MemoryDialog.h"
#include "ToolArgs.h"

#include <QComboBox>
#include <QDir>
#include <QFileInfo>
#include <QFrame>
#include <QHeaderView>
#include <QKeyEvent>
#include <QLabel>
#include <QLocale>
#include <QMessageBox>
#include <QStandardPaths>
#include <QStyle>
#include <QToolButton>
#include <QTreeWidget>
#include <algorithm>

using Commands::Command;
using Commands::Id;
using Commands::Words;

namespace
{
	QString Place(QStandardPaths::StandardLocation where) { return QStandardPaths::writableLocation(where); }

	// "Downloads", "ダウンロード/2026", "D:", a full path, or a folder in one of the user's usual places. Empty = no such folder.
	QString FolderOf(QString typed)
	{
		typed = typed.trimmed();
		if (typed.size() > 1 && typed.startsWith('"') && typed.endsWith('"')) typed = typed.mid(1, typed.size() - 2).trimmed();
		if (typed.size() == 2 && typed[1] == ':') typed += '/';
		QJsonObject o{ { "destination", typed } };
		ToolArgs::FillStandardFolders(o, { Place(QStandardPaths::DocumentsLocation), Place(QStandardPaths::DesktopLocation), Place(QStandardPaths::DownloadLocation), Place(QStandardPaths::PicturesLocation) });
		const QString named{ QDir::fromNativeSeparators(o.value("destination").toString()) };
		QStringList tries;
		if (QDir::isAbsolutePath(named)) tries << named;
		else for (const QString& base : { QDir::homePath(), Place(QStandardPaths::DocumentsLocation), Place(QStandardPaths::DesktopLocation), Place(QStandardPaths::DownloadLocation), Place(QStandardPaths::PicturesLocation) })
			tries << base + "/" + named;
		for (const QString& t : tries) if (QFileInfo(t).isDir()) return QDir::toNativeSeparators(QDir::cleanPath(t));
		return {};
	}

	QString Count(qint64 n) { return QLocale().toString(n); }
}

// ---- the menu ---------------------------------------------------------------------------------------

void ChatWindow::UpdateCommandMenu()
{
	const QString typed{ m_input->toPlainText() };
	Commands::Typed t;
	if (!Commands::Split(typed, t)) m_commandMenuClosed = false;   // Esc counts until the next "/"
	const QList<Command> found{ m_commandMenuClosed ? QList<Command>{} : Commands::Matches(typed, Commands::All()) };
	if (found.isEmpty())
	{
		if (m_commandMenu) m_commandMenu->hide();
		return;
	}
	if (!m_commandMenu)
	{
		// Part of this window and never focused: typing (also with the Japanese IME) goes on in the message box.
		m_commandMenu = new QTreeWidget(this);
		m_commandMenu->setObjectName("commandMenu");
		m_commandMenu->setFocusPolicy(Qt::NoFocus);
		m_commandMenu->setColumnCount(2);
		m_commandMenu->setHeaderHidden(true);
		m_commandMenu->setRootIsDecorated(false);
		m_commandMenu->setIndentation(0);
		m_commandMenu->setUniformRowHeights(true);
		m_commandMenu->setHorizontalScrollBarPolicy(Qt::ScrollBarAlwaysOff);
		m_commandMenu->header()->setStretchLastSection(true);
		m_commandMenu->setCursor(Qt::PointingHandCursor);
		connect(m_commandMenu, &QTreeWidget::itemClicked, this, [this] { AcceptCommand(false); });
	}
	const QString before{ m_commandMenu->isVisible() && m_commandMenu->currentItem() ? m_commandMenu->currentItem()->data(0, Qt::UserRole).toString() : QString() };
	m_commandMenu->clear();
	QTreeWidgetItem* current{};
	for (const Command& c : found)
	{
		auto* it{ new QTreeWidgetItem(m_commandMenu) };
		it->setText(0, "/" + c.Shown(t.token.mid(1)));
		it->setText(1, c.about);
		it->setToolTip(1, c.id == Id::Custom ? c.text.left(1000) : c.about);
		it->setData(0, Qt::UserRole, c.names.value(0));
		QFont f{ it->font(0) };
		f.setBold(true);
		it->setFont(0, f);
		it->setForeground(0, QColor("#8cb2f0"));
		// The whole name was typed: that command, whatever else starts the same way.
		if (c.Is(t.token.mid(1)) || (!current && c.names.value(0) == before)) current = it;
	}
	m_commandMenu->setCurrentItem(current ? current : m_commandMenu->topLevelItem(0));
	m_commandMenu->resizeColumnToContents(0);
	m_commandMenu->setColumnWidth(0, m_commandMenu->columnWidth(0) + 18);
	PlaceCommandMenu();
	m_commandMenu->show();
	m_commandMenu->raise();
}

// Directly above the message box, as wide as it, never over the top edge of the window.
void ChatWindow::PlaceCommandMenu()
{
	if (!m_commandMenu) return;
	const QPoint top{ m_composerBox->mapTo(this, QPoint(0, 0)) };
	const int row{ std::max(18, m_commandMenu->sizeHintForRow(0)) };
	const int want{ row * std::min(14, m_commandMenu->topLevelItemCount()) + 2 * m_commandMenu->frameWidth() + 8 };
	const int height{ std::max(row + 8, std::min(want, top.y() - 14)) };
	m_commandMenu->setGeometry(top.x(), top.y() - height - 6, m_composerBox->width(), height);
}

// Keys while the menu is open. True = used here.
bool ChatWindow::CommandMenuKey(QKeyEvent* k)
{
	if (!m_commandMenu || !m_commandMenu->isVisible()) return false;
	const int count{ m_commandMenu->topLevelItemCount() };
	const int at{ m_commandMenu->indexOfTopLevelItem(m_commandMenu->currentItem()) };
	switch (k->key())
	{
	case Qt::Key_Down: m_commandMenu->setCurrentItem(m_commandMenu->topLevelItem((at + 1) % count)); return true;
	case Qt::Key_Up: m_commandMenu->setCurrentItem(m_commandMenu->topLevelItem((at + count - 1) % count)); return true;
	case Qt::Key_Tab: AcceptCommand(true); return true;
	case Qt::Key_Return:
	case Qt::Key_Enter:
		if (k->modifiers() & Qt::ShiftModifier) return false;
		AcceptCommand(false);
		return true;
	case Qt::Key_Escape:
		m_commandMenuClosed = true;
		m_commandMenu->hide();
		return true;
	default: return false;
	}
}

// Takes the marked command: runs it when it needs nothing else, otherwise writes "/name " to go on typing.
void ChatWindow::AcceptCommand(bool writeOnly)
{
	const QTreeWidgetItem* it{ m_commandMenu ? m_commandMenu->currentItem() : nullptr };
	if (!it) return;
	const QString name{ it->text(0) };
	const Command c{ Commands::Parse(name, Commands::All()).command };
	const bool typedInFull{ c.Is(Commands::Parse(m_input->toPlainText(), { c }).token.mid(1)) };
	m_commandMenu->hide();
	// The user's own command goes to an AI: picking it in the menu never sends it at once.
	if (writeOnly || c.words == Words::Required || (c.id == Id::Custom && !typedInFull))
	{
		WriteCommand(name + (c.words == Words::None ? "" : " "));
		return;
	}
	m_input->setPlainText(name);
	m_commandMenu->hide();
	if (m_send->isEnabled()) Send();
	else m_input->moveCursor(QTextCursor::End);
}

void ChatWindow::WriteCommand(const QString& text)
{
	m_input->setPlainText(text);
	m_input->moveCursor(QTextCursor::End);
	m_input->setFocus();
	if (m_commandMenu) m_commandMenu->hide();
}

// What is typed runs without an AI, so Send works even when none is set up.
bool ChatWindow::CommandWithoutAi() const
{
	Commands::Typed t{ Commands::Parse(m_input->toPlainText(), Commands::All()) };
	if (t.command.id == Id::Custom)
	{
		if (t.command.words == Words::Required && t.rest.isEmpty()) return true;   // only asks for the words
		if (!Commands::StandsForCommand(t.command)) return false;
		t = Commands::Parse(Commands::Expand(t.command, t.rest), Commands::BuiltIn());
	}
	switch (t.command.id)
	{
	case Id::None:
	case Id::Custom: return false;
	case Id::Sort:
	case Id::Tidy:
	case Id::Ask: return t.rest.isEmpty();
	default: return true;
	}
}

// ---- running them -----------------------------------------------------------------------------------

// True = done here. False = a message for the AI: question is what to send (changed by /ask and the user's own commands).
// message: question goes to the AI as it is, also when it starts with "/sort".
bool ChatWindow::RunCommand(QString& question, bool& message)
{
	const QList<Command> all{ Commands::All() };
	Commands::Typed t{ Commands::Parse(question, all) };
	if (t.command.id == Id::Custom)
	{
		if (t.command.words == Words::Required && t.rest.isEmpty()) { WriteCommand(t.token + " "); return true; }
		question = Commands::Expand(t.command, t.rest);
		// It may stand for "/sort Downloads", never for another own command; and the words put in are never a command.
		if (!Commands::StandsForCommand(t.command)) { message = true; return false; }
		t = Commands::Parse(question, Commands::BuiltIn());
	}
	if (t.command.id == Id::None) return false;
	if (t.command.words == Words::Required && t.rest.isEmpty()) { WriteCommand(t.token + " "); return true; }   // the line above the box says what is missing

	auto typedFolder = [&](const QString& standard, QString& folder)   // false: there is no such folder, and the user was told
		{
			folder = t.rest.isEmpty() ? standard : FolderOf(t.rest);
			if (!t.rest.isEmpty() && folder.isEmpty())
			{
				QMessageBox::information(this, t.token, QString(I18n::T("「%1」というフォルダが見つかりません。\n\n「ダウンロード」「デスクトップ」「ドキュメント」、D: のようなドライブ、またはフォルダのパスを入力してください。")).arg(t.rest));
				return false;
			}
			return true;
		};
	auto folderTool = [&](const QString& tool, const QString& key, bool list, QJsonObject args, const QString& standard = {})
		{
			QString folder;
			if (!typedFolder(standard, folder)) return;
			if (!folder.isEmpty()) args.insert(key, list ? QJsonValue(QJsonArray{ folder }) : QJsonValue(folder));
			StartToolTurn(tool, args, question);
		};
	switch (t.command.id)
	{
	case Id::Find:
		StartToolTurn("search_local", { { "name_contains", t.rest }, { "kind", "all" }, { "limit", 50 } }, question);
		return true;
	case Id::Dupes: folderTool("find_duplicates", "roots", true, { { "limit", 50 }, { "time_budget_sec", 60 } }); return true;
	case Id::Clean: folderTool("find_cleanup_candidates", "roots", true, {}); return true;
	case Id::Space: folderTool("analyze_disk_usage", "root", false, { { "depth", 2 }, { "top_files", 20 } }, QDir::toNativeSeparators(QDir::homePath())); return true;
	case Id::Sort:
	case Id::Tidy:
		if (!t.rest.isEmpty()) return false;   // Send() goes on with the request
		m_input->clear();
		OpenSorting(t.command.id == Id::Tidy);
		return true;
	case Id::Names:
		if (QString folder; typedFolder(Place(QStandardPaths::DownloadLocation), folder)) { m_input->clear(); OpenNames(FilesToName(folder)); }
		return true;
	case Id::Photos:
		if (QString folder; typedFolder({}, folder)) { m_input->clear(); OpenPhotos(folder); }
		return true;
	case Id::Similar: folderTool("find_similar_photos", "roots", true, { { "limit", 100 }, { "time_budget_sec", 120 } }, Place(QStandardPaths::PicturesLocation)); return true;
	case Id::Undo:
		m_input->clear();
		OpenHistory();
		if (m_history) m_history->SelectNewest();
		return true;
	case Id::Ask:
		m_mode->setCurrentIndex(m_mode->findData("rag"));
		question = t.rest;
		message = true;
		return false;
	case Id::Remember:
	{
		QStringList list{ Memory::List() };
		const Memory::Added a{ Memory::Put(list, t.rest) };
		if (a != Memory::Added::Yes && a != Memory::Added::Known)
		{
			QMessageBox::information(this, t.token, Memory::Problem(a));   // the text stays
			return true;
		}
		if (a == Memory::Added::Yes) Memory::Save(list);
		m_input->clear();
		ShowNote(a == Memory::Added::Known ? Memory::Problem(a)
			: Memory::On() ? QString(I18n::T("✓ 覚えました: %1")).arg(list.last().left(80))
			: I18n::T("✓ 覚えましたが、記憶は「/記憶」でオフになっています。"));
		return true;
	}
	case Id::Memory:
		m_input->clear();
		OpenMemory();
		return true;
	case Id::Project: ProjectCommand(t.rest); return true;
	case Id::New:
		m_input->clear();
		NewChat();
		return true;
	case Id::Model: ChooseModel(t.rest); return true;
	case Id::Help:
		m_input->clear();
		OpenCommands();
		return true;
	default: return false;
	}
}

// "/model": opens the list of AIs. "/model google", "/model opus": chooses it.
void ChatWindow::ChooseModel(const QString& words)
{
	auto pick = [&words](QComboBox* box)
		{
			for (int i{ 0 }; i < box->count(); i++)
				if (box->itemText(i).contains(words, Qt::CaseInsensitive) || box->itemData(i).toString().contains(words, Qt::CaseInsensitive))
				{
					box->setCurrentIndex(i);
					return true;
				}
			return false;
		};
	if (words.isEmpty())
	{
		m_input->clear();
		m_provider->showPopup();
		return;
	}
	if (pick(m_provider) || pick(m_model)) { m_input->clear(); return; }
	QStringList names;
	for (const QComboBox* box : { m_provider, m_model }) for (int i{ 0 }; i < box->count(); i++) names << box->itemText(i);
	QMessageBox::information(this, I18n::T("AI やモデルの切り替え"), QString(I18n::T("「%1」という AI やモデルはありません。\n\n選べるもの: %2")).arg(words, names.join(" / ")));
}

void ChatWindow::OpenMemory()
{
	MemoryDialog(this).exec();
}

// One line above the message box, until something is typed.
void ChatWindow::ShowNote(const QString& text)
{
	m_slashPill->setProperty("slashCmd", "deep");
	m_slashPill->style()->unpolish(m_slashPill);
	m_slashPill->style()->polish(m_slashPill);
	m_slashPill->setText(text);
	m_slashPill->setVisible(true);
}

void ChatWindow::OpenCommands()
{
	CommandsDialog dlg(this);
	dlg.exec();
	UpdateSlashFeedback();
	if (!dlg.Chosen().isEmpty()) WriteCommand("/" + dlg.Chosen() + " ");
}

// A question the app answers itself: one read-only tool of the file server, its rows as a table, ■ and "Retry" as for a filter.
void ChatWindow::StartToolTurn(const QString& tool, QJsonObject args, const QString& question)
{
	if (Busy()) return;
	// The next message is usually about the rows ("copy #1 to the desktop").
	if (const int local{ m_mode->findData("local") }; m_mode->currentIndex() != local) m_mode->setCurrentIndex(local);
	SaveChoices();
	m_input->clear();
	Turn nt;
	nt.id = m_nextId++;
	nt.mode = ChatMode::Local;
	nt.provider = m_provider->currentData().toString();
	nt.model = m_model->currentData().toString();
	nt.question = question;
	args.insert("_tool", tool);
	nt.retryArgs = args;
	m_turns.append(nt);
	AddBubbles(m_turns.last());
	UpdateTitle();
	RunPipelineTurn(m_turns.last());
	RefreshChatList();
	ScrollToBottom();
}

QString ChatWindow::ToolTurnBusyText(const QString& tool)
{
	if (tool == "search_local") return I18n::T("ファイルを探しています…");
	if (tool == "find_duplicates") return I18n::T("同じ内容のファイルを探しています…");
	if (tool == "find_similar_photos") return I18n::T("写真を見比べています…（多いと 2 分ほどかかります）");
	if (tool == "find_cleanup_candidates") return I18n::T("片付けられるものを探しています…");
	if (tool == "analyze_disk_usage") return I18n::T("容量を調べています…");
	return I18n::T("パイプラインを実行しています…（重複の確認とファイルの読み取り）");
}

void ChatWindow::OnToolTurnDone(Turn& t, const QString& tool, const QJsonObject& payload)
{
	QJsonObject args{ t.retryArgs };
	args.remove("_tool");
	const QString words{ args.value("name_contains").toString() };
	const bool found{ !payload.value("items").toArray().isEmpty() || !payload.value("name_matches_instead").toObject().value("items").toArray().isEmpty() };
	auto again = [&](const char* next, const QJsonObject& with)
		{
			m_activePipelineRunTurnId = t.id;
			SetBusyUi();
			m_localMcp.CallTool(RequestId::Make(Req::PipelineRun, t.id), next, with);
		};
	// Nothing with that name: also among the files inside program projects, which the server leaves out at first.
	if (tool == "search_local" && !found && payload.value("project_files_excluded").toBool() && !args.contains("include_project_files"))
	{
		args.insert("include_project_files", true);
		t.retryArgs.insert("include_project_files", true);
		again("search_local", args);
		return;
	}
	// Still nothing: look inside the files.
	if (tool == "search_local" && !found && words.size() > 1)
	{
		t.answer = I18n::T("その名前のファイルはありません。ファイルの中を探しています…");
		Render(t);
		again("search_local_content", { { "query", words }, { "limit", 50 } });
		return;
	}
	if (tool == "search_local_content") args = { { "query", words }, { "limit", 50 } };

	t.nasResults = {};
	ResultTables::Numbering n;
	ResultTables::RowMap rows;
	ResultTables::Show({ tool, args, payload, m_localMcp.Generation() }, t.nasResults, n, rows);
	m_nasRowCache[t.id] = rows;
	const qint64 total{ t.nasResults.value("total_count").toInteger() };
	const bool any{ !t.nasResults.value("items").toArray().isEmpty() };
	if (tool == "search_local")
	{
		t.answer = any ? QString(I18n::T("名前に「%1」を含むものが **%2 件** あります。")).arg(words, Count(total))
			: QString(I18n::T("「%1」は見つかりませんでした。")).arg(words);
		if (any && payload.value("project_files_excluded").toBool()) t.answer += " " + I18n::T("プログラムのプロジェクトの中のファイルは含みません。");
	}
	else if (tool == "search_local_content") t.answer = any
		? QString(I18n::T("その名前のファイルはありませんが、中に「%1」と書かれたものが **%2 件** あります。")).arg(words, Count(total))
		: QString(I18n::T("「%1」は、ファイルの名前にも中にも見つかりませんでした。")).arg(words);
	if (tool.startsWith("search_local") && (payload.value("indexing").toBool() || payload.value("name_matches_instead").toObject().value("indexing").toBool()))
		t.answer += "\n\n" + I18n::T("ファイルの一覧を更新しているところです。足りないときは、しばらくしてからもう一度お試しください。");
	else if (tool == "find_duplicates")
	{
		const qint64 groups{ payload.value("group_count").toInteger() };
		t.answer = groups > 0
			? QString(I18n::T("同じ内容のファイルが **%1 組** あります。余分なコピーをなくすと **%2** 空きます。表で選ぶと、ごみ箱へ移す計画を作れます。"))
				.arg(Count(groups), ResultTables::Bytes(payload.value("total_reclaimable_bytes").toInteger()))
			: I18n::T("同じ内容のファイルはありません。");
		if (!payload.value("complete").toBool(true))
			t.answer += "\n\n" + QString(I18n::T("時間内に確認できなかったファイルが %1 件あります。「/重複 ダウンロード」のようにフォルダを指定すると、すべて確認できます。")).arg(Count(payload.value("unchecked_files").toInteger()));
	}
	else if (tool == "find_similar_photos")
	{
		const qint64 groups{ payload.value("group_count").toInteger() }, checked{ payload.value("photos_checked").toInteger() };
		t.answer = groups > 0
			? QString(I18n::T("%1 枚の写真を見比べて、よく似た写真を **%2 組** 見つけました。いちばん大きい 1 枚を残す側にしてあります。まだ何も選んでいません。「プレビュー」で見比べて、いらないものにチェックを入れてください。")).arg(Count(checked), Count(groups))
			: QString(I18n::T("%1 枚の写真を見比べましたが、よく似た写真はありません。")).arg(Count(checked));
		if (const qint64 left{ payload.value("unchecked_files").toInteger() }; left > 0)
			t.answer += "\n\n" + QString(I18n::T("時間内に見られなかった写真が %1 枚あります。「/似た写真 ピクチャ\\2026」のように、フォルダを分けて調べてください。")).arg(Count(left));
		if (const qint64 cloud{ payload.value("skipped_cloud_only").toInteger() }; cloud > 0)
			t.answer += "\n\n" + QString(I18n::T("クラウドにだけある %1 枚は見ていません。")).arg(Count(cloud));
	}
	else if (tool == "find_cleanup_candidates")
	{
		QStringList parts;
		auto part = [&](const char* key, const QString& text) { if (const qint64 c{ payload.value(key).toInteger() }; c > 0) parts << "- " + text.arg(Count(c)); };
		part("downloaded_installers_total", I18n::T("インストーラー: %1 件"));
		part("archive_folder_pairs_total", I18n::T("展開済みの ZIP: %1 件"));
		part("empty_folders_total", I18n::T("空のフォルダ: %1 件"));
		part("old_temp_files_total", I18n::T("30 日以上前の一時ファイル: %1 件"));
		t.answer = parts.isEmpty() ? I18n::T("片付けるものは見つかりませんでした。")
			: I18n::T("片付けの候補です。まだ何も消していません。") + "\n\n" + parts.join('\n') + "\n\n" + I18n::T("表で選ぶと、ごみ箱へ移す計画を作れます。");
	}
	else if (tool == "analyze_disk_usage")
	{
		t.answer = QString(I18n::T("**%1** は **%2** 使っています（%3 ファイル）。大きいフォルダとファイルは表のとおりです。"))
			.arg(args.value("root").toString(), ResultTables::Bytes(payload.value("total_alloc_bytes").toInteger()), Count(payload.value("total_files").toInteger()));
		if (const qint64 size{ payload.value("volume_total").toInteger() }; size > 0)
			t.answer += "\n\n" + QString(I18n::T("ドライブ全体では %1 のうち %2 を使っています。別の場所は「/容量 D:」のように調べられます。"))
				.arg(ResultTables::Bytes(size), ResultTables::Bytes(payload.value("volume_used").toInteger()));
	}
	t.info = I18n::T("AI を使わずに Skippy が調べました");
	t.sources = I18n::T("使用したローカルPCツール: ") + tool;
	Render(t);
	SaveChat();
	ScrollToBottom();
}
