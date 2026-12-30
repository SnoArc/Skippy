// ChatWindow: projects (Projects.h) in the chat list, and what the AI gets of them.
#include "ChatWindow.h"
#include "Bubble.h"
#include "I18n.h"
#include "ProjectDialog.h"
#include "Projects.h"

#include <QHBoxLayout>
#include <QLabel>
#include <QLineEdit>
#include <QListWidget>
#include <QMenu>
#include <QMessageBox>
#include <QSettings>
#include <QTimer>
#include <QToolButton>

// ---- the list ---------------------------------------------------------------------------------------

void ChatWindow::AddProjectRow(const Projects::Project& p, int chats, bool open)
{
	auto* it{ new QListWidgetItem };
	it->setData(ProjectRole, p.id);
	it->setFlags(Qt::ItemIsEnabled);   // a click opens or closes it, it is never the selected chat
	it->setToolTip(p.name);
	m_chats->addItem(it);

	auto* row{ new QWidget };
	row->setObjectName("chatRow");
	auto* h{ new QHBoxLayout(row) };
	h->setContentsMargins(8, 0, 2, 0);
	h->setSpacing(2);
	auto* title{ new ElidedLabel(QString(open ? "▾  " : "▸  ") + p.name + (chats > 0 ? QString("  (%1)").arg(chats) : QString())) };
	title->setObjectName("projectTitleLabel");
	title->setAttribute(Qt::WA_TransparentForMouseEvents);
	h->addWidget(title, 1);
	auto button = [&](const QString& name, const QString& text, const QString& tip, auto action)
		{
			auto* b{ new QToolButton };
			b->setObjectName(name);
			b->setText(text);
			b->setAutoRaise(true);
			b->setToolTip(tip);
			b->setCursor(Qt::PointingHandCursor);
			// After the click: the row (and this button) may be rebuilt meanwhile.
			connect(b, &QToolButton::clicked, this, [this, b, action] { QTimer::singleShot(0, this, [action, at = b->mapToGlobal(QPoint(0, b->height()))] { action(at); }); });
			h->addWidget(b);
		};
	if (!p.unreadable) button("projectNew", "＋", I18n::T("このプロジェクトで新しいチャット"), [this, id = p.id](const QPoint&) { StartInProject(id); });
	button("projectMenu", "⋯", I18n::T("プロジェクトの設定・削除"), [this, id = p.id](const QPoint& at) { ShowProjectMenu(id, at); });
	it->setSizeHint(QSize(0, 36));
	m_chats->setItemWidget(it, row);
}

bool ChatWindow::ProjectOpen(const QString& id) { return !QSettings().value("projectsClosed").toStringList().contains(id); }

void ChatWindow::SetProjectOpen(const QString& id, bool open)
{
	QStringList closed{ QSettings().value("projectsClosed").toStringList() };
	closed.removeAll(id);
	if (!open) closed << id;
	QSettings().setValue("projectsClosed", closed);
}

void ChatWindow::ShowProjectMenu(const QString& id, const QPoint& at)
{
	const Projects::Project p{ Projects::Get(id) };
	if (p.id.isEmpty()) { RefreshChatList(); return; }
	QMenu menu(this);
	QAction* start{ p.unreadable ? nullptr : menu.addAction(I18n::T("新しいチャット")) };
	QAction* edit{ p.unreadable ? nullptr : menu.addAction(I18n::T("設定…")) };
	if (!p.unreadable) menu.addSeparator();
	QAction* del{ menu.addAction(I18n::T("削除…")) };
	const QAction* chosen{ menu.exec(at) };
	if (!chosen) return;
	if (chosen == start) StartInProject(id);
	else if (chosen == edit) EditProject(id);
	else if (chosen == del) DeleteProject(id);
}

// Returns the id, or empty when it was cancelled. Empty id = a new project.
QString ChatWindow::EditProject(const QString& id)
{
	const Projects::Project p{ Projects::Get(id) };
	if (p.unreadable || (p.id.isEmpty() && !id.isEmpty()))
	{
		QMessageBox::warning(this, I18n::T("プロジェクト"), I18n::T("このプロジェクトを読み込めませんでした。ほかのソフトが使用中か、ファイルが壊れています。"));
		return {};
	}
	ProjectDialog d(p, this);
	if (d.exec() != QDialog::Accepted) return {};
	RefreshChatList();
	UpdateTitle();
	UpdatePrivacyBadge();
	return d.Result().id;
}

void ChatWindow::NewProject()
{
	if (const QString id{ EditProject({}) }; !id.isEmpty() && !Busy()) StartInProject(id);
}

void ChatWindow::DeleteProject(const QString& id)
{
	const Projects::Project p{ Projects::Get(id) };
	if (QMessageBox::question(this, I18n::T("プロジェクトの削除"),
		QString(I18n::T("プロジェクト「%1」を削除しますか？\n\n指示と、%2 件のファイルの控えが削除されます。元に戻せません。\nチャットは残り、元のファイルも変わりません。"))
			.arg(p.name).arg(p.files.size())) != QMessageBox::Yes) return;
	if (!Projects::Remove(id))
	{
		QMessageBox::warning(this, I18n::T("プロジェクトの削除"), I18n::T("ほかのソフトが使用中のため、削除できませんでした。少し待ってからもう一度お試しください。"));
		return;
	}
	SetProjectOpen(id, true);   // forget it
	if (m_projectId == id) { m_projectId.clear(); SaveChat(); }
	RefreshChatList();
	UpdateTitle();
	UpdatePrivacyBadge();
}

void ChatWindow::StartInProject(const QString& id)
{
	NewChat();
	if (!m_turns.isEmpty() || Busy()) return;   // an answer is still being written; NewChat said so
	m_projectId = id;
	SetProjectOpen(id, true);
	RefreshChatList();
	m_chats->clearSelection();
	UpdateTitle();
	UpdatePrivacyBadge();
}

void ChatWindow::FillMoveMenu(QMenu* menu, const QString& chatId)
{
	QString now{ chatId == m_chatId ? m_projectId : QString() };
	if (chatId != m_chatId) for (const ChatStore::Entry& e : ChatStore::ListChats()) if (e.id == chatId) now = e.project;
	bool inOne{ false };
	for (const Projects::Project& p : Projects::List())
	{
		if (p.unreadable) continue;
		QAction* a{ menu->addAction(QString(p.name).replace("&", "&&")) };
		a->setCheckable(true);
		a->setChecked(p.id == now);
		inOne = inOne || p.id == now;
		connect(a, &QAction::triggered, this, [this, chatId, id = p.id] { MoveChat(chatId, id); });
	}
	if (!menu->isEmpty()) menu->addSeparator();
	if (inOne) connect(menu->addAction(I18n::T("プロジェクトから出す")), &QAction::triggered, this, [this, chatId] { MoveChat(chatId, {}); });
	connect(menu->addAction(I18n::T("新しいプロジェクト…")), &QAction::triggered, this, [this, chatId]
		{
			if (const QString id{ EditProject({}) }; !id.isEmpty()) MoveChat(chatId, id);
		});
}

void ChatWindow::MoveChat(const QString& chatId, const QString& project)
{
	if (chatId == m_chatId) SaveChat();   // the file has to be there
	if (!ChatStore::SetProject(chatId, project))
	{
		QMessageBox::warning(this, I18n::T("プロジェクト"), I18n::T("ほかのソフトが使用中のため、このチャットを移動できませんでした。少し待ってからもう一度お試しください。"));
		return;
	}
	if (chatId == m_chatId) m_projectId = project;
	if (!project.isEmpty()) SetProjectOpen(project, true);
	RefreshChatList();
	UpdateTitle();
	UpdatePrivacyBadge();
}

// "/project": the settings of this one, or a new one. "/project kyoto": a new chat in it.
void ChatWindow::ProjectCommand(const QString& words)
{
	if (words.isEmpty())
	{
		m_input->clear();
		if (Projects::Get(m_projectId).id.isEmpty()) NewProject();
		else EditProject(m_projectId);
		return;
	}
	QStringList names;
	QString found;
	for (const Projects::Project& p : Projects::List())
	{
		if (p.unreadable) continue;
		names << p.name;
		if (p.name.compare(words, Qt::CaseInsensitive) == 0) { found = p.id; break; }
		if (found.isEmpty() && p.name.contains(words, Qt::CaseInsensitive)) found = p.id;
	}
	if (found.isEmpty())
	{
		QMessageBox::information(this, I18n::T("プロジェクト"), names.isEmpty() ? I18n::T("プロジェクトはまだありません。「/プロジェクト」で作れます。")
			: QString(I18n::T("「%1」というプロジェクトはありません。\n\nあるもの: %2")).arg(words, names.join(" / ")));
		return;
	}
	m_input->clear();
	StartInProject(found);
}

// ---- what the AI gets -------------------------------------------------------------------------------

bool ChatWindow::ProjectFilesAllowed(const QString& provider) { return provider == "llama" || ContentSendAllowed(); }

QString ChatWindow::ProjectPrompt(const Turn& t) const
{
	return Projects::Prompt(Projects::Get(m_projectId), !ProjectFilesAllowed(t.provider));
}

// The files in front of the question; notes in the turn which ones went out.
QString ChatWindow::ProjectFilesFor(Turn& t)
{
	t.projectFiles.clear();
	const Projects::Project p{ Projects::Get(m_projectId) };
	if (p.unreadable) { ShowNote(I18n::T("⚠ プロジェクトを読み込めなかったため、指示とファイルなしで送りました。")); return {}; }
	if (p.files.isEmpty()) return {};
	if (!ProjectFilesAllowed(t.provider))
	{
		ShowNote(I18n::T("プロジェクトのファイルは送っていません（入力欄の横のマークの設定で、本文の送信がオフです）。"));
		return {};
	}
	bool cut{ false };
	// The AI on this PC reads little at a time, and the file tools need much of it.
	const int room{ t.provider != "llama" ? 0 : LlmClient::LlamaNumCtx() / (t.mode == ChatMode::Local ? 5 : 2) };
	const QString block{ Projects::FilesBlock(p, room, &cut) };
	QStringList names;
	for (const Projects::File& f : p.files) names << f.name + (f.Changed() ? I18n::T("（元のファイルが変わっています）") : QString());
	t.projectFiles = names.join(I18n::Pick("、", ", ")) + (cut ? I18n::T("（長いため一部だけ）") : QString());
	return block;
}
