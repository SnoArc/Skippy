// Skippy: the main window. Start and close, chat list, sending a question, showing the turns.
#include "ChatWindow.h"
#include "Commands.h"
#include "QuickOpen.h"
#include "DocMerge.h"
#include "AiSetup.h"
#include "AppConfig.h"
#include "Bubble.h"
#include "ChatExport.h"
#include "ChatHistory.h"
#include "ChatStore.h"
#include "HistoryDialog.h"
#include "I18n.h"
#include "ModelCatalog.h"
#include "OpLock.h"
#include "RagPanel.h"
#include "SettingsDialog.h"
#include "SetupDialog.h"
#include "SlashCommand.h"
#include "Theme.h"
#include "UserName.h"

#include <QCloseEvent>
#include <QComboBox>
#include <QDateTime>
#include <QDesktopServices>
#include <QDialog>
#include <QDragEnterEvent>
#include <QDropEvent>
#include <QElapsedTimer>
#include <QFile>
#include <QFileDialog>
#include <QFileInfo>
#include <QHBoxLayout>
#include <QInputDialog>
#include <QJsonDocument>
#include <QJsonObject>
#include <QLineEdit>
#include <QListWidget>
#include <QListWidgetItem>
#include <QLocale>
#include <QMenu>
#include <QMessageBox>
#include <QMimeData>
#include <QPushButton>
#include <QRegularExpression>
#include <QSaveFile>
#include <QScrollArea>
#include <QScrollBar>
#include <QSet>
#include <QSettings>
#include <QStandardPaths>
#include <QTimer>
#include <QToolButton>
#include <QUrl>
#include <QUuid>
#include <algorithm>
#include <memory>
#include <utility>

ChatWindow::ChatWindow(QWidget* parent) : QMainWindow(parent)
{
	// Fix list 2.3 (root cause): BuildUi() restores the last chat mode, and このPC mode starts LocalFiles.Mcp at once
	// (index badge). The label, undo-token mode and start arguments (--lang en, --protect-path …) must be set before
	// that, or the server ran in Japanese and without Skippy's own folders protected.
	m_newUser = !QSettings().contains("provider") && !QSettings().contains("setupShown");
	m_localMcp.SetLabel(I18n::T("ローカル PC MCP"));
	// LocalFiles.Mcp checks a per-operation HMAC undo token computed here, never visible to the LLM.
	ConfigureLocalMcpArgs();

	BuildUi();

	connect(&m_retriever, &Retriever::Starting, this, [this](const QString&) { m_ragStateLine = I18n::T("RAG検索: 起動中…"); RefreshKeyState(); });
	connect(&m_retriever, &Retriever::Ready, this, [this] { m_ragStateLine = I18n::T("RAG検索: 準備完了"); RefreshKeyState(); });
	connect(&m_retriever, &Retriever::Stopped, this, [this] { m_ragStateLine = I18n::T("RAG検索: 待機中（検索時に自動起動）"); RefreshKeyState(); });
	connect(&m_retriever, &Retriever::Result, this, &ChatWindow::OnContext);
	connect(&m_retriever, &Retriever::Error, this, [this](int id, const QString& msg)
		{
			if (id < 0)
			{
				m_ragStateLine = I18n::T("RAG検索: 停止");
				RefreshKeyState();
				for (Turn& t : m_turns)
					if (t.state == TurnState::Searching && t.mode == ChatMode::Rag)
					{
						t.state = TurnState::Error;
						t.error = msg;
						Render(t);
					}
				SetBusyUi();
				return;
			}
			if (Turn* t{ Find(id) }; t && t->state == TurnState::Searching)   // not one that was stopped
			{
				t->state = TurnState::Error;
				t->error = I18n::T("RAG検索に失敗しました: ") + msg;
				Render(*t);
				SaveChat();
				SetBusyUi();
			}
		});

	// One index + content refresh per app start (the only automatic one); afterwards only ↻ refreshes.
	QTimer::singleShot(2500, this, [this]
		{
			if (m_localRefresh && m_localBadge && !AppConfig::LocalMcpExe().isEmpty()) TriggerLocalIndexRefresh();
		});
	connect(&m_localMcp, &NasMcpClient::ToolProgress, this, &ChatWindow::OnNasToolProgress);
	connect(&m_localMcp, &NasMcpClient::ToolResult, this, &ChatWindow::OnNasToolResult);
	connect(&m_localMcp, &NasMcpClient::ToolError, this, &ChatWindow::OnNasToolError);
	connect(&m_localMcp, &NasMcpClient::ServerNotice, this, [this](const QString& text)
		{
			static bool shown{ false };   // once per session
			if (shown) return;
			shown = true;
			auto* mb{ new QMessageBox(QMessageBox::Warning, I18n::T("このPC サーバー"), text, QMessageBox::Ok, this) };
			mb->setAttribute(Qt::WA_DeleteOnClose);
			mb->open();
		});

	m_streamTimer = new QTimer(this);
	m_streamTimer->setSingleShot(true);
	m_streamTimer->setInterval(50);
	connect(m_streamTimer, &QTimer::timeout, this, [this]
		{
			if (Turn* t{ Find(m_streamTurnId) })
				if (t->state == TurnState::Searching || t->state == TurnState::Waiting) RenderWaitingOnly(*t);
		});
	connect(&m_llm, &LlmClient::Status, this, [this](int id, const QString& s)
		{
			if (Turn* t{ Find(id) }) { t->info = s; RenderWaitingOnly(*t); }
		});
	connect(&m_llm, &LlmClient::Partial, this, [this](int id, const QString& thinking, const QString& text)
		{
			if (Turn* t{ Find(id) })
			{
				if (t->liveThinking == thinking && t->liveText == text) return;
				t->liveThinking = thinking;
				t->liveText = text;
				m_streamTurnId = id;
				if (!m_streamTimer->isActive()) m_streamTimer->start();
			}
		});
	connect(&m_llm, &LlmClient::Finished, this, [this](int id, const QString& answer, const QString& thinking, const QString& info)
		{
			if (Turn* t{ Find(id) })
			{
				if (t->state == TurnState::Cancelled) { SetBusyUi(); return; }
				if (t->mode == ChatMode::Local && m_nasLoop.active && m_nasLoop.turnId == id)
				{
					HandleNasLlmReply(*t, answer, thinking, info);
					return;
				}
				t->thinking = thinking;
				t->answer = answer;
				t->info = info;
				t->state = TurnState::Done;
				Render(*t);
				SaveChat();
				ScrollToBottom();
			}
			SetBusyUi();
		});
	connect(&m_llm, &LlmClient::Failed, this, [this](int id, const QString& err)
		{
			if (m_nasLoop.active && m_nasLoop.turnId == id) m_nasLoop.active = false;
			if (Turn* t{ Find(id) })
			{
				if (t->state != TurnState::Cancelled)
				{
					t->state = TurnState::Error;
					t->error = err;
				}
				Render(*t);
				SaveChat();
			}
			SetBusyUi();
		});

	m_dots = new QTimer(this);
	m_dots->setInterval(450);
	connect(m_dots, &QTimer::timeout, this, [this]
		{
			m_dotPhase = (m_dotPhase + 1) % 4;
			for (Turn& t : m_turns)
				if (t.state == TurnState::Searching || t.state == TurnState::Waiting) RenderWaitingOnly(t);
		});

	m_localStatusTimer = new QTimer(this);
	m_localStatusTimer->setInterval(2000);
	connect(m_localStatusTimer, &QTimer::timeout, this, &ChatWindow::PollLocalIndexBadge);

	setAcceptDrops(true);
	const auto status = [this](const QString& text)
		{
			Attachment* a{ AttachmentOf(m_readingAttachment) };
			if (!a) return;
			a->status = text;
			if (a->chip) a->chip->setText("📄 " + a->name + "  ·  " + text);
		};
	connect(&m_reader, &DocReader::Progress, this, status);
	connect(&m_reader, &DocReader::Done, this, [this, status](const DocReader::Result& r)
		{
			status(r.pages > 0 ? QString(I18n::T("%1ページ（OCR %2）・%3行")).arg(r.pages).arg(r.ocrPages).arg(r.lines)
				: QString(I18n::T("%1文字")).arg(QLocale().toString(r.text.size())));
			if (Attachment* a{ AttachmentOf(m_readingAttachment) })
			{
				a->text = r.text;
				a->cache = r.cachePath;
				a->ready = true;
			}
			m_readingAttachment = 0;
			SetBusyUi();
			// from the event loop: the reader's process has to finish first
			QTimer::singleShot(0, this, &ChatWindow::ReadNextAttachment);
		});
	connect(&m_reader, &DocReader::Failed, this, [this](const QString& err)
		{
			const Attachment* a{ AttachmentOf(m_readingAttachment) };
			const QString name{ a ? a->name : QString() };
			// from the event loop: the other files go on while the message is open
			QTimer::singleShot(0, this, [this, key = m_readingAttachment, name, err]
				{
					RemoveAttachment(key);
					m_attachErrors << name + "\n" + err;
					if (m_attachErrors.size() > 1) return;   // one message at a time; the others come together after it
					while (!m_attachErrors.isEmpty())
					{
						const qsizetype n{ m_attachErrors.size() };
						QString all{ m_attachErrors.mid(0, 8).join("\n\n") };
						if (n > 8) all += "\n\n" + QString(I18n::T("… ほか %1 件")).arg(n - 8);
						QMessageBox::warning(this, I18n::T("資料を添付できません"), all);
						m_attachErrors.remove(0, n);
					}
				});
		});

	// Both checks also ask the CLI for its current models; again every 6 hours for windows that stay open.
	auto* modelTimer{ new QTimer(this) };
	modelTimer->setInterval(6 * 60 * 60 * 1000);
	connect(modelTimer, &QTimer::timeout, this, [this] { CheckClaudeSignIn(); CheckGoogleSignIn(); });
	modelTimer->start();
	CheckClaudeSignIn();
	CheckGoogleSignIn();
	CheckLlamaStatus();
	ChatStore::CleanDocCache({});
	RefreshChatList();
	if (const QList<ChatStore::Entry> all{ ChatStore::ListChats() }; !all.isEmpty()) OpenChat(all.first().id);
	else NewChat();
	m_ragStateLine = I18n::T("RAG検索: 待機中（検索時に自動起動）");
	RefreshKeyState();
}

ChatWindow::~ChatWindow()
{
	// A sign-in / status check (QProcess child) still running at exit is killed by ~QWidget, and its
	// finished / errorOccurred handlers would then call RefreshKeyState() on this half-destroyed window (crash at exit,
	// seen when Skippy is closed within a few seconds of starting). Cut those connections first.
	for (QProcess* proc : findChildren<QProcess*>(Qt::FindDirectChildrenOnly)) proc->disconnect(this);
	delete std::exchange(m_quick, nullptr);   // no shortcut and no second start into a window that is going away
	// Checklist E: log how long each shutdown step takes (a quick close showed "Not responding").
	QElapsedTimer shutdownTimer;
	shutdownTimer.start();
	QStringList steps;
	auto step = [&](const char* name) { steps << QString("%1=%2ms").arg(name).arg(shutdownTimer.restart()); };
	if (m_localStatusTimer) m_localStatusTimer->stop();
	for (const Turn& t : m_turns)
		if (t.state == TurnState::Searching || t.state == TurnState::Waiting)
			m_llm.Cancel(t.id);
	m_llm.StopLlamaServer();
	step("llama");
	SaveChat();
	step("save");
	for (const QString& lockId : m_opLocks) OpLock::Release(lockId);
	if (!m_historyUndoLock.isEmpty()) OpLock::Release(m_historyUndoLock);   // L4: the History Undo lock too
	m_opLocks.clear();
	// No ToolError callbacks into a window that is being destroyed.
	// Checklist E: a quick close waited ~3 s here for servers that do not exit on their own (a scan or the RAG
	// engine still loading) and were killed anyway; the window showed "Not responding". Give a server time to
	// finish only while it is changing files (execute / undo / reference update); otherwise stop it at once.
	m_localMcp.Stop(/*notifyPending=*/false, m_localMcp.HasPendingWrite() ? 5000 : 300);
	step("localMcp");
	m_retriever.Stop(300);   // read-only RAG search engine
	step("rag");
	// Child processes (sign-in checks …) are killed by ~QWidget after this; kill them now so that is counted too.
	for (QProcess* proc : findChildren<QProcess*>(Qt::FindDirectChildrenOnly))
		if (proc->state() != QProcess::NotRunning) { proc->kill(); proc->waitForFinished(1000); }
	step("children");
	AppConfig::AppendNasDebugLog("SHUTDOWN", steps.join(' '));
}

bool ChatWindow::FileWorkRunning() const
{
	if (m_localMcp.HasPendingWrite() || !m_historyUndoOpId.isEmpty() || (m_rag && m_rag->ToolRunning())) return true;
	return std::any_of(m_turns.begin(), m_turns.end(), [](const Turn& t) { return t.nasPlanState == "running" || t.nasRefsState == "running"; });
}

// The setup program asks running programs to end before it replaces their files. The tray would swallow that.
bool ChatWindow::nativeEventFilter(const QByteArray&, void* message, qintptr* result)
{
	const MSG* m{ static_cast<const MSG*>(message) };
	if (!m || (m->message != WM_QUERYENDSESSION && m->message != WM_ENDSESSION) || !(m->lParam & ENDSESSION_CLOSEAPP)) return false;
	if (m->message == WM_QUERYENDSESSION) *result = !FileWorkRunning();   // not in the middle of moving files
	else
	{
		*result = 0;
		if (m->wParam && !m_closeNow)   // it is told to every window of the program
		{
			m_closeNow = true;
			QTimer::singleShot(0, this, &QWidget::close);
		}
	}
	return true;
}

void ChatWindow::closeEvent(QCloseEvent* e)
{
	if (!m_closeNow && !m_quitting && !qApp->isSavingSession() && StaysInTray())
	{
		e->ignore();
		HideToTray();   // running work goes on
		return;
	}
	const bool files{ FileWorkRunning() };
	if (m_closeNow || qApp->isSavingSession() || (!files && !AiSetup::Instance().IsRunning()))
	{
		e->accept();
		if (StaysInTray()) QTimer::singleShot(0, qApp, [] { QCoreApplication::exit(0); });   // the last window does not end it then
		return;
	}
	e->ignore();
	if (m_closeBox)
	{
		m_closeBox->raise();
		m_closeBox->activateWindow();
		return;
	}
	AskBeforeClose(files);
}

void ChatWindow::AskBeforeClose(bool fileWork)
{
	auto* box{ new QMessageBox(QMessageBox::Warning, I18n::T("アプリを閉じますか？"),
		fileWork ? I18n::T("ファイルのコピーや移動が、まだ終わっていません。\n終わるまで待ってから閉じることをおすすめします。")
			: I18n::T("AI の準備（ダウンロードやインストール）が、まだ終わっていません。\n今閉じると、途中で中止されます。"),
		QMessageBox::NoButton, this) };
	box->setAttribute(Qt::WA_DeleteOnClose);
	m_closeBox = box;
	QPushButton* wait{ fileWork ? box->addButton(I18n::T("終わってから閉じる"), QMessageBox::AcceptRole) : nullptr };
	QPushButton* stop{ box->addButton(fileWork ? I18n::T("途中で中止して閉じる") : I18n::T("中止して閉じる"), QMessageBox::DestructiveRole) };
	QPushButton* stay{ box->addButton(I18n::T("閉じない"), QMessageBox::RejectRole) };
	box->setDefaultButton(wait ? wait : stay);
	box->setEscapeButton(stay);
	// The theme's fixed minimum width lets the layout squeeze longer texts: give each button the room its text needs.
	for (QPushButton* b : { wait, stop, stay })
		if (b)
		{
			b->ensurePolished();
			b->setStyleSheet(QString("min-width: %1px;").arg(b->fontMetrics().horizontalAdvance(b->text()) + 12));
		}
	// Remembered now: the work may end while the question is still open.
	QList<int> watched;
	for (const Turn& t : m_turns)
		if (t.nasPlanState == "running" || t.nasRefsState == "running") watched << t.id;
	const bool historyUndo{ !m_historyUndoOpId.isEmpty() };
	connect(box, &QMessageBox::buttonClicked, this, [this, wait, stop, fileWork, watched, historyUndo](QAbstractButton* b)
		{
			if (b != wait && b != stop) { m_quitting = false; return; }
			m_closeBox = nullptr;
			if (fileWork) CloseWhenFilesDone(b == stop, watched, historyUndo);
			else { m_closeNow = true; QTimer::singleShot(0, this, &QWidget::close); }
		});
	box->open();   // not exec(): the operation goes on behind the question
}

void ChatWindow::CloseWhenFilesDone(bool stopping, const QList<int>& watched, bool historyUndo)
{
	if (stopping) CancelCurrent();   // the servers stop after the current part and clean up the unfinished file

	auto* box{ new QMessageBox(QMessageBox::Information, I18n::T("アプリを閉じます"),
		stopping ? I18n::T("ファイル操作を中止しています。終わりしだい自動で閉じます。")
			: I18n::T("ファイル操作が終わるのを待っています。終わりしだい自動で閉じます。"), QMessageBox::NoButton, this) };
	box->setAttribute(Qt::WA_DeleteOnClose);
	box->setEscapeButton(box->addButton(I18n::T("閉じない"), QMessageBox::RejectRole));
	connect(box, &QMessageBox::buttonClicked, this, [this] { m_quitting = false; });
	m_closeBox = box;
	auto* timer{ new QTimer(box) };   // goes away with the box: "閉じない" ends the waiting
	auto waited{ std::make_shared<QElapsedTimer>() };
	waited->start();
	connect(timer, &QTimer::timeout, this, [this, box, timer, waited, watched, historyUndo, stopping]
		{
			// A server that does not react to Stop (a drive that is gone) must not keep the window open forever.
			const bool stuck{ stopping && waited->elapsed() > 30000 };
			if (FileWorkRunning() && !stuck) return;
			timer->stop();
			m_closeBox = nullptr;
			box->close();
			bool failed{ historyUndo && m_historyUndoFailed };
			for (int id : watched)
				if (const Turn* t{ Find(id) }) failed = failed || t->nasPlanState == "error" || t->nasRefsState == "error";
			if (failed && !stopping)
			{
				m_quitting = false;
				auto* note{ new QMessageBox(QMessageBox::Warning, I18n::T("アプリは開いたままです"),
					I18n::T("ファイル操作の一部がうまくいかなかったため、閉じずに待っています。\n画面の結果をご確認ください。"), QMessageBox::Ok, this) };
				note->setAttribute(Qt::WA_DeleteOnClose);
				note->open();
				return;
			}
			m_closeNow = stuck;
			close();
		});
	timer->start(300);
	box->open();
}

bool ChatWindow::StopServerWhenIdle(NasMcpClient& mcp, bool& later)
{
	later = mcp.HasPendingWrite();
	if (!later) { mcp.Stop(); return false; }
	if (!m_lateStopTimer)
	{
		m_lateStopTimer = new QTimer(this);
		m_lateStopTimer->setInterval(500);   // covers an Undo that ends in a question
		connect(m_lateStopTimer, &QTimer::timeout, this, &ChatWindow::ApplyLateServerStops);
		// Right after the operation's own reply is shown, before anything else can use the old settings.
		connect(&mcp, &NasMcpClient::ToolResult, m_lateStopTimer, [this] { QTimer::singleShot(0, this, &ChatWindow::ApplyLateServerStops); });
		connect(&mcp, &NasMcpClient::ToolError, m_lateStopTimer, [this] { QTimer::singleShot(0, this, &ChatWindow::ApplyLateServerStops); });
	}
	m_lateStopTimer->start();
	return true;
}

void ChatWindow::ApplyLateServerStops()
{
	if (!m_stopLocalLater || FileWorkRunning()) return;
	m_lateStopTimer->stop();
	m_stopLocalLater = false;
	m_localMcp.Stop();
	if (m_mode && m_mode->currentData().toString() == "local") RefreshLocalIndexBadge();
}

void ChatWindow::showEvent(QShowEvent* e)
{
	QMainWindow::showEvent(e);
	Theme::ApplyDarkTitleBar(this);
}

void ChatWindow::FillModelList()
{
	QSettings s;
	QString p{ m_provider->currentData().toString() };
	m_filling = true;
	m_model->clear();
	const QStringList models{ LlmClient::Models(p) };
	if (models.isEmpty())
	{
		m_model->addItem(I18n::T("（導入済みモデルなし）"), QString());
		m_model->setCurrentIndex(0);
	}
	else
	{
		for (const QString& m : models)
		{
			m_model->addItem(LlmClient::ModelDisplayName(p, m), m);
			if (p != "llama") m_model->setItemData(m_model->count() - 1, ModelCatalog::Resolve(p, m).note, Qt::ToolTipRole);
		}
		QString saved{ s.value("model_" + p).toString() };
		if (p != "llama") saved = ModelCatalog::Resolve(p, saved).id;   // a model that is gone: the newest of its family
		int idx{ m_model->findData(saved) };
		m_model->setCurrentIndex(idx >= 0 ? idx : 0);
	}
	m_filling = false;
	FillEffortList();
}

void ChatWindow::FillEffortList()
{
	QSettings s;
	const QString p{ m_provider->currentData().toString() };
	m_filling = true;
	m_effort->clear();
	const QStringList efforts{ LlmClient::Efforts(p, m_model->currentData().toString()) };
	for (const QString& e : efforts)
		m_effort->addItem(LlmClient::EffortDisplayName(e), e);
	m_effort->setVisible(!efforts.isEmpty());
	if (!efforts.isEmpty())
	{
		QString defEff{ p == "llama" ? QString("fast") : QString("medium") };
		QString savedEff{ s.value("effort_" + p, defEff).toString() };
		if (p != "llama") savedEff = ModelCatalog::EffortFor(ModelCatalog::Resolve(p, m_model->currentData().toString()), savedEff);
		int eIdx{ m_effort->findData(savedEff) };
		m_effort->setCurrentIndex(eIdx >= 0 ? eIdx : 0);
	}
	m_filling = false;
}

void ChatWindow::RefreshModels(const QString& provider)
{
	LlmClient::FetchModels(provider, this, [this, provider](bool changed) { if (changed) OnModelsChanged(provider); });
}

void ChatWindow::OnModelsChanged(const QString& provider)
{
	if (m_provider->currentData().toString() != provider) return;
	if (m_model->view()->isVisible() || m_effort->view()->isVisible())   // the user is choosing right now
	{
		QTimer::singleShot(2000, this, [this, provider] { OnModelsChanged(provider); });
		return;
	}
	FillModelList();   // the choice is saved on every change, so it is kept
}

void ChatWindow::SaveChoices()
{
	QSettings s;
	QString p{ m_provider->currentData().toString() };
	s.setValue("mode", m_mode->currentData());
	s.setValue("provider", p);
	s.setValue("model_" + p, m_model->currentData());
	if (m_effort->isVisible()) s.setValue("effort_" + p, m_effort->currentData());
}

void ChatWindow::RefreshKeyState()
{
	if (!m_keyStateBtn) return;
	bool localReady{ !AppConfig::LocalMcpExe().isEmpty() };
	const int readyCount{ (m_googleSignedIn ? 1 : 0) + (m_claudeSignedIn ? 1 : 0) + (m_llamaReady ? 1 : 0) + (localReady ? 1 : 0) };
	auto st = [](bool on) { return on ? QString("●") : QString("○"); };
	m_keyStateBtn->setText(QString(I18n::T("●  接続 %1/4")).arg(readyCount));
	QString tip{ QString("%1 Claude\n%2 Google\n%3 llama.cpp\n%4 Local PC MCP")
		.arg(st(m_claudeSignedIn), st(m_googleSignedIn), st(m_llamaReady), st(localReady)) };
	if (!m_ragStateLine.isEmpty()) tip += "\n" + m_ragStateLine;
	tip += "\n\n" + I18n::T("● 準備完了 / サインイン済み   ○ 未設定または未サインイン（「設定」から確認）");
	m_keyStateBtn->setToolTip(tip);
	UpdateAiAvailability();
}

void ChatWindow::CheckGoogleSignIn()
{
	QString exe{ LlmClient::GoogleCli() };
	EndCheck(m_googleCheck);
	if (exe.isEmpty()) { m_googleSignedIn = false; RefreshKeyState(); return; }
	auto* p{ new QProcess(this) };
	m_googleCheck = p;
	QTimer::singleShot(60 * 1000, p, [p] { p->kill(); });
	connect(p, &QProcess::finished, this, [this, p](int code, QProcess::ExitStatus)
		{
			QString out{ QString::fromUtf8(p->readAllStandardOutput()) };
			p->deleteLater();
			m_googleSignedIn = (code == 0 && out.contains("Gemini", Qt::CaseInsensitive));
			m_googleChecked = true;
			if (m_googleSignedIn) RefreshModels("google");
			RefreshKeyState();
		});
	connect(p, &QProcess::errorOccurred, this, [this, p](QProcess::ProcessError)
		{
			p->deleteLater();
			m_googleSignedIn = false;
			RefreshKeyState();
		});
	p->start(exe, { "usage" });
}

// The newest check counts: one that started earlier must not answer after it.
void ChatWindow::EndCheck(QPointer<QProcess>& check)
{
	if (!check) return;
	check->disconnect(this);
	if (check->state() == QProcess::NotRunning) check->deleteLater();
	else
	{
		connect(check, &QProcess::finished, check, &QObject::deleteLater);
		check->kill();
	}
	check = nullptr;
}

// An old Claude CLI does not list the newest models. Asked once per start and every 6 hours; "Later" keeps quiet for two weeks.
void ChatWindow::CheckClaudeUpdate()
{
	static qint64 last{ 0 };
	const qint64 now{ QDateTime::currentSecsSinceEpoch() };
	if (now - last < 5 * 60 * 60 || now < QSettings().value("claudeUpdateLater").toLongLong()) return;
	last = now;
	AiSetup::Instance().CheckClaudeUpdate([w = QPointer<ChatWindow>(this)](const QString& version)
		{
			if (!w) return;
			w->m_newClaude = version;
			w->UpdateAiAvailability();
		});
}

QString ChatWindow::ClaudeUpdateNotice() const
{
	if (!m_provider || m_provider->currentData().toString() != "claude" || LlmClient::ClaudeCli().isEmpty()) return {};
	const AiSetup& setup{ AiSetup::Instance() };
	if (setup.IsBusy(AiSetup::Tool::Claude)) return setup.LastStatus(AiSetup::Tool::Claude);
	if (!m_claudeUpdateError.isEmpty()) return m_claudeUpdateError;
	if (m_newClaude.isEmpty()) return {};
	return I18n::T("Claude の新しい版があります。更新すると、新しいモデルを選べるようになります（300〜400 MB のダウンロード）。");
}

void ChatWindow::CheckClaudeSignIn()
{
	QString exe{ LlmClient::ClaudeCli() };
	EndCheck(m_claudeCheck);
	if (exe.isEmpty()) { m_claudeSignedIn = false; RefreshKeyState(); return; }
	auto* p{ new QProcess(this) };
	m_claudeCheck = p;
	QTimer::singleShot(60 * 1000, p, [p] { p->kill(); });
	connect(p, &QProcess::finished, this, [this, p]
		{
			QByteArray out{ p->readAllStandardOutput() };
			p->deleteLater();
			int a{ (int)out.indexOf('{') }, b{ (int)out.lastIndexOf('}') };
			const QJsonObject o{ a >= 0 && b > a ? QJsonDocument::fromJson(out.mid(a, b - a + 1)).object() : QJsonObject{} };
			m_claudeSignedIn = o.value("loggedIn").toBool();
			m_claudeChecked = o.contains("loggedIn");   // no answer (network, old version) is not "signed out"
			if (m_claudeSignedIn) { RefreshModels("claude"); CheckClaudeUpdate(); }
			RefreshKeyState();
		});
	connect(p, &QProcess::errorOccurred, this, [this, p](QProcess::ProcessError)
		{
			p->deleteLater();
			m_claudeSignedIn = false;
			RefreshKeyState();
		});
	p->setProcessEnvironment(LlmClient::CliEnvironment());
	p->start(exe, { "auth", "status", "--json" });
}

void ChatWindow::CheckLlamaStatus()
{
	m_llamaReady = !LlmClient::LlamaServerExe().isEmpty() && !LlmClient::LlamaModels().isEmpty();
	if (m_provider && m_provider->currentData().toString() == "llama")
		FillModelList();
	RefreshKeyState();
	UpdateAiAvailability();
}

void ChatWindow::StartRetriever()
{
	m_retriever.Stop(300, /*notifyPending=*/true);
	m_ragStateLine = I18n::T("RAG検索: 待機中（検索時に自動起動）");
	if (m_rag) m_rag->Load();
}

void ChatWindow::UpdateGreeting()
{
	const QString name{ UserName::Get() };
	m_hello->setText(name.isEmpty() ? QString("Skippy") : QString(I18n::T("こんにちは、%1")).arg(name));
}

void ChatWindow::OpenSettings()
{
	SettingsDialog d(this);
	connect(&d, &SettingsDialog::RebuildLocalContentRequested, this, [this]
		{
			QString err;
			if (!m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))
			{
				StopLocalBadgePolling(I18n::T("⚠ ローカル PC MCP 起動エラー"), err);
				return;
			}
			if (m_localBadge) m_localBadge->setText(I18n::T("<span style='color:#8cb2f0'>⟳ 本文再構築中…</span>"));
			if (m_localRefresh) m_localRefresh->setEnabled(false);
			if (m_localStatusTimer && !m_localStatusTimer->isActive()) m_localStatusTimer->start();
			m_localMcp.CallTool(RequestId::Make(Req::LocalContentRefresh), "refresh_content_index", QJsonObject{ { "rebuild", true } });
		});
	QString oldDir{ AppConfig::BackendDir() }, oldShared{ AppConfig::SharedRagDir() };
	QString oldLocalMcp{ AppConfig::LocalMcpExe() };
	if (m_quick) m_quick->Pause();   // the shortcut can be typed into its field
	const bool settingsAccepted{ d.exec() == QDialog::Accepted };
	if (m_quick) StartQuickOpen();
	if (m_newFilesTimer) LookForNewFiles();
	// H6: private folders are written to disk as soon as they are added/removed, so restart the
	// Local server even when the dialog is cancelled; otherwise it keeps running without them.
	bool late{ false };   // B1: a running copy or move is never cut off by a settings change
	if (!settingsAccepted && d.PrivatePathsChanged())
		late = StopServerWhenIdle(m_localMcp, m_stopLocalLater);
	if (settingsAccepted)
	{
		UpdateGreeting();
		if (AppConfig::BackendDir() != oldDir || AppConfig::SharedRagDir() != oldShared)   // as used, not as typed: an empty field means the default
			StartRetriever();
		// privatePaths are read by LocalFiles.Mcp at start: restart it so they apply now.
		// Stop() fails every pending call that only reads.
		if (AppConfig::LocalMcpExe() != oldLocalMcp || d.PrivatePathsChanged())
			late = StopServerWhenIdle(m_localMcp, m_stopLocalLater);
		ConfigureLocalMcpArgs();   // --protect-path …: applied on the server's next start
		if (d.FontChanged())
		{
			Theme::ApplyAppTheme(qApp);
			for (Turn& t : m_turns)
				if (t.bot) t.bot->RefreshTypography();
		}
	}
	if (late)
		QMessageBox::information(this, I18n::T("設定"), I18n::T("ファイル操作の途中のため、フォルダとサーバーの新しい設定は、操作が終わりしだい使われます。"));
	CheckClaudeSignIn();
	CheckGoogleSignIn();
	CheckLlamaStatus();
	RefreshKeyState();
	if (m_mode && m_mode->currentData().toString() == "local")
		RefreshLocalIndexBadge();
}

bool ChatWindow::Busy() const
{
	if (m_activeBulkPlanTurnId != 0 || m_activePipelineRunTurnId != 0 || !m_historyUndoOpId.isEmpty()) return true;
	for (const Turn& t : m_turns)
		if (t.state == TurnState::Searching || t.state == TurnState::Waiting || t.nasPlanState == "running" || t.nasRefsState == "running") return true;
	return false;
}

void ChatWindow::SetBusyUi()
{
	bool busy{ Busy() };
	m_send->setVisible(!busy);
	m_stop->setVisible(busy);
	m_send->setEnabled(!busy && AttachmentsReady() && (m_noAiCommand || AiMissingReason().isEmpty()));
	if (busy && !m_dots->isActive()) m_dots->start();
	else if (!busy && m_dots->isActive()) m_dots->stop();
}

// ------------------------------------------------------------------ chats

void ChatWindow::RefreshChatList()
{
	const QString words{ m_chatSearch->text().trimmed() };
	const QList<ChatStore::Entry> entries{ words.isEmpty() ? ChatStore::ListChats() : ChatStore::Search(words) };
	m_chats->clear();
	if (entries.isEmpty() && !words.isEmpty())
	{
		auto* none{ new QListWidgetItem(I18n::T("見つかりませんでした")) };
		none->setFlags(Qt::NoItemFlags);
		m_chats->addItem(none);
	}
	const QList<Projects::Project> projects{ Projects::List() };
	auto addChat = [&](const ChatStore::Entry& e, bool inside)
	{
		auto* it{ new QListWidgetItem };
		it->setData(Qt::UserRole, e.id);
		QString project;
		for (const Projects::Project& p : projects) if (p.id == e.project) project = "\n" + I18n::T("プロジェクト") + ": " + p.name;
		it->setToolTip(e.title + "\n" + QLocale().toString(e.created, QLocale::ShortFormat) + project);
		m_chats->addItem(it);

		auto* row{ new QWidget };
		row->setObjectName("chatRow");
		auto* h{ new QHBoxLayout(row) };
		h->setContentsMargins(inside ? 24 : 8, 0, 2, 0);
		h->setSpacing(4);

		auto* title{ new ElidedLabel(e.title.simplified()) };
		title->setObjectName("chatTitleLabel");
		title->setAttribute(Qt::WA_TransparentForMouseEvents);

		auto* more{ new QToolButton };
		more->setObjectName("chatMenu");
		more->setText("⋯");
		more->setAutoRaise(true);
		more->setToolTip(I18n::T("名前の変更・プロジェクト・ファイルに保存・削除"));
		more->setCursor(Qt::PointingHandCursor);
		connect(more, &QToolButton::clicked, this, [this, id = e.id, more]
			{
				// After the click: the row (and this button) may be rebuilt while the menu is open.
				QTimer::singleShot(0, this, [this, id, at = more->mapToGlobal(QPoint(0, more->height()))] { ShowChatMenu(id, at); });
			});

		h->addWidget(title, 1);
		h->addWidget(more);
		it->setSizeHint(QSize(0, 36));
		m_chats->setItemWidget(it, row);
		if (e.id == m_chatId) it->setSelected(true);
	};
	if (!words.isEmpty() || projects.isEmpty())   // what was searched for: one list, the project is in the tooltip
	{
		for (const ChatStore::Entry& e : entries) addChat(e, false);
		return;
	}
	QSet<QString> known;
	for (const Projects::Project& p : projects)
	{
		known << p.id;
		QList<ChatStore::Entry> inside;
		for (const ChatStore::Entry& e : entries) if (e.project == p.id) inside << e;
		const bool open{ ProjectOpen(p.id) };
		AddProjectRow(p, (int)inside.size(), open);
		if (open) for (const ChatStore::Entry& e : inside) addChat(e, true);
	}
	bool first{ true };
	for (const ChatStore::Entry& e : entries)
	{
		if (known.contains(e.project)) continue;
		if (std::exchange(first, false))
		{
			auto* other{ new QListWidgetItem(I18n::T("そのほかのチャット")) };
			other->setFlags(Qt::NoItemFlags);
			other->setSizeHint(QSize(0, 30));
			m_chats->addItem(other);
		}
		addChat(e, false);
	}
}

void ChatWindow::SelectCurrentChatInList()
{
	if (!m_chats) return;
	bool found{ false };
	for (int i{ 0 }; i < m_chats->count(); i++)
	{
		QListWidgetItem* it{ m_chats->item(i) };
		const bool match{ it && it->data(Qt::UserRole).toString() == m_chatId };
		if (it) it->setSelected(match);
		if (match) found = true;
	}
	if (!found && !m_turns.isEmpty()) RefreshChatList();
}

void ChatWindow::UpdateTitle()
{
	const QString own{ m_turns.isEmpty() ? QString() : ChatStore::OwnTitle(m_chatId) };
	const Projects::Project project{ Projects::Get(m_projectId) };
	m_title->setText((project.id.isEmpty() ? QString() : project.name + "  ›  ")
		+ (m_turns.isEmpty() ? I18n::T("新しいチャット") : own.isEmpty() ? m_turns.first().question.simplified().left(80) : own));
	m_empty->setVisible(m_turns.isEmpty());
}

void ChatWindow::NewChat()
{
	if (Busy())
	{
		QMessageBox::information(this, I18n::T("新しいチャット"), I18n::T("現在応答を生成中です。停止 (■) するか完了をお待ちください。"));
		return;
	}
	SaveChat();
	ClearView();
	m_chatId = QUuid::createUuid().toString(QUuid::Id128);
	m_chatCreated = QDateTime::currentDateTime();
	m_projectId.clear();     // StartInProject sets it
	UpdateTitle();
	UpdatePrivacyBadge();
	m_chatSearch->clear();   // the new chat must appear in the list
	m_chats->clearSelection();
	m_input->setFocus();
}

void ChatWindow::OpenChat(const QString& chatId)
{
	if (chatId == m_chatId) return;
	if (Busy())
	{
		QMessageBox::information(this, I18n::T("チャット切替"), I18n::T("現在処理中です。停止 (■) するか完了をお待ちください。"));
		RefreshChatList();
		return;
	}
	SaveChat();
	const ChatStore::LoadedChat loaded{ ChatStore::LoadChat(chatId, m_nextId) };
	if (!loaded.error.isEmpty())   // stay in the current chat
	{
		QMessageBox::warning(this, I18n::T("チャットを開けません"), loaded.error);
		RefreshChatList();
		return;
	}
	ClearView();
	ShowChat(loaded);
}

void ChatWindow::ShowChatMenu(const QString& chatId, const QPoint& at)
{
	QMenu menu(this);
	QAction* rename{ menu.addAction(I18n::T("名前を変更…")) };
	FillMoveMenu(menu.addMenu(I18n::T("プロジェクトに入れる")), chatId);
	QAction* save{ menu.addAction(I18n::T("ファイルに保存…")) };
	menu.addSeparator();
	QAction* del{ menu.addAction(I18n::T("削除…")) };
	const QAction* chosen{ menu.exec(at) };
	if (!chosen) return;
	if (chosen == rename) RenameChat(chatId);
	else if (chosen == save) ExportChat(chatId);
	else if (chosen == del) DeleteChat(chatId);
}

void ChatWindow::RenameChat(const QString& chatId)
{
	bool ok{ false };
	const QString name{ QInputDialog::getText(this, I18n::T("チャットの名前を変更"), I18n::T("新しい名前（空にすると、最初の質問に戻ります）:"),
		QLineEdit::Normal, ChatStore::ReadTitle(chatId), &ok) };
	if (!ok) return;
	if (!ChatStore::RenameChat(chatId, name))
		QMessageBox::warning(this, I18n::T("チャットの名前を変更"), I18n::T("ほかのソフトが使用中のため、名前を変更できませんでした。少し待ってからもう一度お試しください。"));
	RefreshChatList();
	if (chatId == m_chatId) UpdateTitle();
}

// Not the text of attached documents, only their names: the file is made to be read, printed or passed on.
void ChatWindow::ExportChat(const QString& chatId, const QString& given)
{
	QList<Turn> turns{ m_turns };
	QDateTime created{ m_chatCreated };
	if (chatId != m_chatId)
	{
		int id{ 1 };
		const ChatStore::LoadedChat loaded{ ChatStore::LoadChat(chatId, id) };
		if (!loaded.error.isEmpty()) { QMessageBox::warning(this, I18n::T("ファイルに保存"), loaded.error); return; }
		turns = loaded.turns;
		created = loaded.created;
	}
	const QString title{ ChatStore::ReadTitle(chatId) };
	QString path{ given };
	if (path.isEmpty())
	{
		const QString dir{ QSettings().value("lastExportDir", QStandardPaths::writableLocation(QStandardPaths::DocumentsLocation)).toString() };
		path = QFileDialog::getSaveFileName(this, I18n::T("チャットをファイルに保存"), dir + "/" + ChatExport::FileName(title) + ".pdf",
			"PDF (*.pdf);;" + I18n::T("テキスト") + " (*.txt)");
		if (path.isEmpty()) return;
		QSettings().setValue("lastExportDir", QFileInfo(path).absolutePath());
	}
	const QList<ChatExport::Part> parts{ ChatExport::Parts(title, created, turns) };
	bool ok{ false };
	if (path.endsWith(".txt", Qt::CaseInsensitive))
	{
		QSaveFile f(path);
		ok = f.open(QIODevice::WriteOnly) && f.write("\xEF\xBB\xBF" + ChatExport::PlainText(parts).replace("\n", "\r\n").toUtf8()) > 0 && f.commit();
	}
	else ok = ChatExport::WritePdf(parts, path);
	if (!ok)
	{
		QMessageBox::warning(this, I18n::T("ファイルに保存"),
			I18n::T("保存できませんでした。同じ名前のファイルを開いている場合は、閉じてからもう一度お試しください。\n") + QDir::toNativeSeparators(path));
		return;
	}
	if (QMessageBox::question(this, I18n::T("ファイルに保存"), QString(I18n::T("保存しました。\n%1\n\n今すぐ開きますか？")).arg(QDir::toNativeSeparators(path))) == QMessageBox::Yes)
		QDesktopServices::openUrl(QUrl::fromLocalFile(path));
}

void ChatWindow::DeleteChat(const QString& chatId)
{
	if (chatId == m_chatId && Busy())
	{
		QMessageBox::information(this, I18n::T("チャット削除"), I18n::T("このチャットは実行中です。先に停止 (■) してください。"));
		return;
	}
	QString title{ ChatStore::ReadTitle(chatId) };
	if (QMessageBox::question(this, I18n::T("チャット削除の確認"),
		QString(I18n::T("「%1」を削除しますか？\n会話履歴と一時 OCR データが削除されます。")).arg(title.simplified().left(40))) != QMessageBox::Yes)
		return;
	if (!ChatStore::DeleteChat(chatId))
	{
		QMessageBox::warning(this, I18n::T("チャット削除"), I18n::T("ほかのソフトが使用中のため、このチャットを削除できませんでした。少し待ってからもう一度お試しください。"));
		return;
	}
	if (chatId == m_chatId)
	{
		ClearView();
		m_chatId = QUuid::createUuid().toString(QUuid::Id128);
		m_chatCreated = QDateTime::currentDateTime();
		m_projectId.clear();
		UpdateTitle();
		UpdatePrivacyBadge();
	}
	RefreshChatList();
}

void ChatWindow::ClearView()
{
	m_nasLoop = NasLoop{};
	m_nasRowCache.clear();
	m_activeBulkPlanTurnId = 0;
	if (m_nameHintActive) UpdateModeUi();   // the question about a folder name was in the chat that goes away
	m_turns.clear();
	for (int i{ m_list->count() - 1 }; i >= 0; i--)
	{
		QLayoutItem* item{ m_list->itemAt(i) };
		if (item->widget() == m_empty || item->spacerItem()) continue;
		item = m_list->takeAt(i);
		if (QLayout* row{ item->layout() })
		{
			while (QLayoutItem* inner{ row->takeAt(0) })
			{
				delete inner->widget();
				delete inner;
			}
		}
		delete item->widget();
		delete item;
	}
}

void ChatWindow::SaveChat()
{
	bool ok{ true };
	if (const Turn* running{ m_activePipelineRunTurnId ? Find(m_activePipelineRunTurnId) : nullptr }; running && !running->retryArgs.isEmpty())
	{
		QList<Turn> turns{ m_turns };
		for (Turn& t : turns) if (t.id == running->id) t.state = TurnState::Searching;   // closed before it is done: it says so and can be tried again
		ok = ChatStore::SaveChat(m_chatId, m_chatCreated, turns, m_projectId);
	}
	else ok = ChatStore::SaveChat(m_chatId, m_chatCreated, m_turns, m_projectId);
	if (ok) { m_saveFailed = false; return; }
	if (std::exchange(m_saveFailed, true)) return;   // told once
	auto* box{ new QMessageBox(QMessageBox::Warning, I18n::T("チャットを保存できません"),
		I18n::T("このチャットをディスクに保存できませんでした。空き容量と、保存フォルダを確認してください:\n") + QDir::toNativeSeparators(ChatStore::ChatsDir()), QMessageBox::Ok, this) };
	box->setAttribute(Qt::WA_DeleteOnClose);
	box->open();
}

void ChatWindow::ShowChat(const ChatStore::LoadedChat& loaded)
{
	m_chatId = loaded.id;
	m_chatCreated = loaded.created;
	m_projectId = loaded.project;
	m_turns = loaded.turns;
	QWidget* convHost{ m_scroll ? m_scroll->widget() : nullptr };
	if (convHost) convHost->setUpdatesEnabled(false);
	for (Turn& t : m_turns)
	{
		// Switching back to a chat within the same session: plans still held by the running MCP server
		// stay executable; everything else was marked "expired" by ChatStore.
		const QString planId{ t.nasPlan.value("plan_id").toString() };
		if (t.nasPlanState == "expired" && t.mode == ChatMode::Local && !planId.isEmpty() && m_localMcp.IsRunning()
			&& m_livePlans.value(planId, -1) == m_localMcp.Generation())
		{
			t.nasPlanState = "pending";
			t.nasOpSummary.clear();
		}
		AddBubbles(t);
		Render(t);
	}
	if (convHost) convHost->setUpdatesEnabled(true);
	UpdatePrivacyBadge();
	UpdateTitle();
	SelectCurrentChatInList();
	SetBusyUi();
	ScrollToBottom();
}

// ------------------------------------------------------------------ conversation

void ChatWindow::SendPrompt(const QString& text)
{
	if (Busy()) return;
	const QString draft{ m_input->toPlainText() };
	m_input->setPlainText(text);
	m_sendPrompt = true;
	Send();
	m_sendPrompt = false;
	m_input->setPlainText(draft);
}

void ChatWindow::Send()
{
	QString q{ m_input->toPlainText().trimmed() };
	const bool withDoc{ !m_sendPrompt && !m_attachments.isEmpty() };
	if (!m_sendPrompt && !AttachmentsReady()) return;
	if (withDoc && q.isEmpty()) q = I18n::T("この添付資料の内容を要約してください。");
	if (q.isEmpty() || Busy()) return;
	const bool command{ Commands::Parse(q, Commands::All()).command.id != Commands::Id::None };
	bool message{ false };
	if (RunCommand(q, message)) return;   // most commands need no AI; /ask and the user's own ones change q
	if (!AiMissingReason().isEmpty()) { UpdateAiAvailability(); return; }   // the selected AI is not ready

	// Requests for the AI: /sort, /整理 (deep filter default) and /tidy, /片付け (shallow top-level sort)
	const SlashCommand sc{ message ? SlashCommand{} : ParseSlashCommand(q) };
	if (sc.kind != SlashKind::None)
	{
		if (sc.rest.isEmpty())
		{
			m_input->clear();
			OpenSorting(sc.kind == SlashKind::ShallowSort);
			return;
		}
		// Automatically switch to このPC (Local) mode when the user invokes /sort or /整理
		const int localIdx{ m_mode->findData("local") };
		if (localIdx >= 0 && m_mode->currentIndex() != localIdx) m_mode->setCurrentIndex(localIdx);
		// the same loose-file request must give the same plan every time.
		if (IsLooseFilesRequest(sc.rest))
		{
			SaveChoices();
			m_input->clear();
			StartLooseSort(q);
			return;
		}
	}

	ChatMode mode{ ChatModeFromString(m_mode->currentData().toString()) };
	if ((withDoc || mode == ChatMode::Rag) && !ContentSendAllowed() && m_provider->currentData().toString() != "llama")
	{
		QMessageBox::information(this, I18n::T("本文非送信"), I18n::T("添付資料・RAG（文書の本文を AI に送る機能）はオフになっています。入力欄の横の 🔒 から変更できます。"));
		return;
	}
	if (!ConfirmCloudAfterContent(m_provider->currentData().toString(), withDoc || mode == ChatMode::Rag)) return;
	if (mode == ChatMode::Rag && m_rag->Selection().isEmpty())
	{
		QMessageBox::information(this, I18n::T("RAG検索"),
			I18n::T("ナレッジベースで資料が選択されていません。\n右側のパネルでセクションを作成・追加するか、対象にチェックを入れてください。"));
		if (!m_rag->isVisible()) m_ragToggle->setChecked(true);
		return;
	}

	if (m_nameHintActive && !m_sendPrompt && !command && !q.startsWith('/') && !q.contains(':') && !q.contains(QChar(0xFF1A)))
		q = (I18n::English() ? QString("Folder name: ") : QString(I18n::T("フォルダ名: "))) + q;   // "Type my own name"
	SaveChoices();
	m_input->clear();
	if (m_nameHintActive) UpdateModeUi();   // back to the mode's normal hint

	Turn t;
	t.id = m_nextId++;
	t.question = q;
	t.state = TurnState::Searching;
	t.mode = mode;
	t.provider = m_provider->currentData().toString();
	t.model = m_model->currentData().toString();
	t.effort = m_effort->isVisible() ? m_effort->currentData().toString() : QString();
	if (withDoc)
	{
		DocMerge::Files files;
		QStringList caches;
		for (Attachment& a : m_attachments)
		{
			files.append({ a.name, a.text });
			if (!a.cache.isEmpty()) caches << a.cache;
			a.cache.clear();   // belongs to the chat now
		}
		t.docName = DocMerge::Names(files);
		t.docText = DocMerge::Merge(files);
		t.docCache = caches.join('|');
		ClearAttachments();
	}

	m_turns.append(t);
	AddBubbles(m_turns.last());
	Render(m_turns.last());
	UpdateTitle();
	SaveChat();
	RefreshChatList();
	ScrollToBottom();
	SetBusyUi();
	Dispatch(m_turns.last());
}

void ChatWindow::Dispatch(Turn& t)
{
	if (t.mode == ChatMode::Local)
	{
		StartNasTurn(t);
	}
	else if (t.mode == ChatMode::Normal)
	{
		QTimer::singleShot(10, this, [this, id = t.id]
			{
				if (Find(id)) OnContext(id, QJsonObject{});
			});
	}
	else
	{
		m_ragAsked = m_rag->SelectionSummary();
		m_retriever.RagSearch(t.id, { t.question }, m_rag->Selection(), 6, ChatHistory::SearchContext(m_turns, t.id));
	}
}

void ChatWindow::Retry(int id)
{
	Turn* t{ Find(id) };
	if (!t || (t->state != TurnState::Error && t->state != TurnState::Cancelled) || Busy()) return;
	// Turns the app ran without an AI repeat the action itself; their text is never sent to a model.
	const SlashCommand sc{ ParseSlashCommand(t->question) };
	const bool looseSort{ t->mode == ChatMode::Local && sc.kind != SlashKind::None && !sc.rest.isEmpty() && IsLooseFilesRequest(sc.rest) };
	const bool pipeline{ !t->retryArgs.isEmpty() };
	if (t->mode == ChatMode::Rag && m_rag->Selection().isEmpty())
	{
		QMessageBox::information(this, I18n::T("RAG検索"), I18n::T("右側のナレッジベースで1つ以上チェックを入れてください。"));
		if (!m_rag->isVisible()) m_ragToggle->setChecked(true);
		return;
	}
	if (!looseSort && !pipeline)
	{
		if (!AiMissingReason().isEmpty()) { UpdateAiAvailability(); return; }
		// U13 (P1.3): the same privacy checks as Send(), for the provider chosen now.
		const QString newProv{ m_provider->currentData().toString() };
		const bool withDoc{ !t->docText.isEmpty() };
		if ((withDoc || t->mode == ChatMode::Rag) && !ContentSendAllowed() && newProv != "llama")
		{
			QMessageBox::information(this, I18n::T("本文非送信"), I18n::T("添付資料・RAG（文書の本文を AI に送る機能）はオフになっています。入力欄の横の 🔒 から変更できます。"));
			return;
		}
		if (!ConfirmCloudAfterContent(newProv, withDoc || t->mode == ChatMode::Rag)) return;
		t = Find(id);
		if (!t || Busy()) return;
	}
	SaveChoices();
	t->provider = m_provider->currentData().toString();
	t->model = m_model->currentData().toString();
	t->effort = m_effort->isVisible() ? m_effort->currentData().toString() : QString();
	t->answer.clear();
	t->shown.clear();
	t->oldMode.clear();   // asked again as a normal chat
	t->answerIntro.clear();
	t->choices.clear();
	t->thinking.clear();
	t->activity.clear();
	t->liveThinking.clear();
	t->liveText.clear();
	t->info.clear();
	t->sources.clear();
	t->projectFiles.clear();
	t->error.clear();
	t->nasResults = QJsonObject{};
	t->nasPlan = QJsonObject{};
	t->nasPlanState.clear();
	t->nasOpId.clear();
	t->nasOpSummary.clear();
	// H14: a retried turn starts clean: no rows, reference or sweep state from the failed run.
	t->nasRefsState.clear();
	t->nasEmptied.clear();
	t->nasSwept = false;
	m_nasRowCache.remove(id);
	// H14: a fresh id, so late callbacks of the cancelled attempt (MCP, retriever, LLM) find no turn
	// instead of writing into the retried one. Render() re-binds every button to the new id.
	t->id = m_nextId++;
	t->nasStep = 0;
	if (looseSort || pipeline)
	{
		looseSort ? RunLooseSort(*t) : RunPipelineTurn(*t);
		return;
	}
	t->state = TurnState::Searching;
	Render(*t);
	SaveChat();
	SetBusyUi();
	Dispatch(*t);
}

void ChatWindow::CancelCurrent()
{
	m_nasLoop.active = false;
	if (!m_historyUndoOpId.isEmpty())
	{
		// ■ during an Undo from 操作履歴: the server stops after the current item (the rest stays undoable).
		if (m_localMcp.HasPendingRequest(RequestId::Make(Req::HistoryUndo)))
		{
			m_localMcp.CancelRequest(RequestId::Make(Req::HistoryUndo));
			if (m_history) m_history->SetStatus(I18n::T("元に戻すのを中止しています…"));
		}
		else
		{
			// H16: nothing will answer any more (server restarted): clear the stuck Undo and its lock.
			m_historyUndoOpId.clear();
			if (!m_historyUndoLock.isEmpty()) { OpLock::Release(m_historyUndoLock); m_historyUndoLock.clear(); }
			if (m_history) m_history->SetUndoBusy(false);
		}
	}
	if (m_activeBulkPlanTurnId != 0)
	{
		const int tid{ m_activeBulkPlanTurnId };
		m_activeBulkPlanTurnId = 0;
		m_localMcp.CancelRequest(RequestId::Make(Req::Plan, tid));
		m_localMcp.CancelRequest(RequestId::Make(Req::LooseSort, tid));   // B3: the loose-files scan
		if (Turn* bt{ Find(tid) })
		{
			bt->nasResults.insert("loading", false);
			// The card must not go on saying "searching…" / "making the plan…".
			const SlashCommand sc{ ParseSlashCommand(bt->question) };
			if (sc.kind != SlashKind::None && !sc.rest.isEmpty() && IsLooseFilesRequest(sc.rest))
			{
				bt->state = TurnState::Cancelled;   // "Retry" runs the same scan again
				bt->answer.clear();
				bt->error = I18n::T("処理を停止しました。");
			}
			else if (bt->nasPlan.isEmpty()) bt->answer = I18n::T("計画の作成を中止しました。ファイルは変更されていません。");
			Render(*bt);
		}
	}
	if (m_activePipelineRunTurnId != 0)
	{
		const int tid{ m_activePipelineRunTurnId };
		m_activePipelineRunTurnId = 0;
		m_localMcp.CancelRequest(RequestId::Make(Req::PipelineRun, tid));
		if (Turn* pt{ Find(tid) })
		{
			pt->state = TurnState::Cancelled;
			pt->answer.clear();
			pt->error = I18n::T("処理を停止しました。");
			Render(*pt);
		}
	}
	for (Turn& t : m_turns)
	{
		NasMcpClient& mcp{ m_localMcp };
		if (t.nasPlanState == "running")
		{
			if (mcp.HasPendingRequest(RequestId::Make(Req::Execute, t.id)) || mcp.HasPendingRequest(RequestId::Make(Req::Undo, t.id)))
			{
				mcp.CancelRequest(RequestId::Make(Req::Execute, t.id));
				mcp.CancelRequest(RequestId::Make(Req::Undo, t.id));
			}
			else
			{
				// No call is in flight any more (server stopped / restarted): nothing will ever answer,
				// so reset the stuck "running" card instead of leaving the app busy forever.
				ReleaseOpLock(t.id);
				t.nasPlanState = "error";
				t.nasOpSummary = I18n::T("サーバーからの応答がないため、実行中の状態を解除しました。結果は「操作履歴」でご確認ください。");
				Render(t);
			}
		}
		if (t.nasRefsState == "running")
		{
			// H16: ■ also stops (or un-sticks) 参照の更新.
			if (mcp.HasPendingRequest(RequestId::Make(Req::References, t.id))) mcp.CancelRequest(RequestId::Make(Req::References, t.id));
			else
			{
				ReleaseOpLock(t.id);
				t.nasRefsState = "error";
				Render(t);
			}
		}
		if (t.state == TurnState::Searching || t.state == TurnState::Waiting)
		{
			mcp.CancelRequest(t.id);
			mcp.CancelRequest(RequestId::Make(Req::Plan, t.id));
			m_llm.Cancel(t.id);
			t.state = TurnState::Cancelled;
			t.error = I18n::T("処理を停止しました。");
			Render(t);
		}
	}
	SaveChat();
	SetBusyUi();
}

int ChatWindow::TurnIndex(int id) const
{
	int i{ 0 };
	while (i < m_turns.size() && m_turns[i].id != id) i++;
	return i;
}

Turn* ChatWindow::Find(int id)
{
	for (Turn& t : m_turns)
		if (t.id == id) return &t;
	return nullptr;
}

void ChatWindow::AddBubbles(Turn& t)
{
	auto addRow = [this](Bubble* b, bool user)
		{
			auto* row{ new QHBoxLayout };
			if (user)
			{
				row->addStretch(1);
				b->setMaximumWidth(640);
			}
			row->addWidget(b, user ? 0 : 1);
			m_list->insertLayout(m_list->count() - 1, row);
		};
	t.user = new Bubble(true);
	t.user->SetPlain(t.docName.isEmpty() ? t.question : "📄 " + t.docName + "\n" + t.question);
	addRow(t.user, true);
	t.bot = new Bubble(false);
	addRow(t.bot, false);
}

void ChatWindow::RenderWaitingOnly(Turn& t)
{
	if (!t.bot) return;
	static const char* dots[]{ "", ".", "..", "..." };
	t.bot->SetRich(QString(I18n::T("<span style='color:#94a3b8'><i>処理中%1</i></span>")).arg(dots[m_dotPhase]));
	t.bot->SetStatus(!t.info.isEmpty() ? t.info
		: t.mode == ChatMode::Local ? I18n::T("このPC を確認しています…")
		: t.mode == ChatMode::Rag ? I18n::T("ナレッジベースを検索中…")
		: I18n::T("回答を準備中…"));
	QString log{ t.activity };
	if (!t.liveThinking.trimmed().isEmpty() || !t.liveText.trimmed().isEmpty())
	{
		log += QString(I18n::T("… 生成中（ステップ %1）\n")).arg(t.nasStep + 1);
		if (!t.liveThinking.trimmed().isEmpty()) log += I18n::T("    思考: ") + QString(t.liveThinking.trimmed().right(6000)).replace("\n", "\n    ") + "\n";
		if (!t.liveText.trimmed().isEmpty()) log += I18n::T("    出力: ") + QString(t.liveText.trimmed().right(3000)).replace("\n", "\n    ") + "\n";
	}
	t.bot->SetThinking(log, true);
}

void ChatWindow::Render(Turn& t)
{
	if (!t.bot) return;
	static const char* dots[]{ "", ".", "..", "..." };
	const bool bad{ t.state == TurnState::Error || t.state == TurnState::Cancelled };
	const int id{ t.id };

	t.bot->SetError(bad);
	t.bot->SetRetry(bad);
	t.bot->onRetry = [this, id] { Retry(id); };
	t.bot->onExecutePlan = [this, id] { ExecuteNasPlan(id); };
	t.bot->onCancelPlan = [this, id] { CancelNasPlan(id); };
	t.bot->onStopOp = [this, id] { StopNasOp(id); };
	t.bot->onUndoOp = [this, id] { UndoNasOp(id); };
	t.bot->onUpdateRefs = [this, id] { UpdateNasRefs(id); };
	t.bot->onSweepEmpty = [this, id] { SweepEmptiedFolders(id); };
	t.bot->onSaveRule = [this, id] { SaveRuleFromPlan(id); };
	t.bot->onSavePipeline = [this, id] { SavePipelineFromRun(id); };
	t.bot->onPlanPipeline = [this, id] { PlanPipelineOutputFromRun(id); };
	t.bot->onPageChange = [this, id](int page) { ChangeNasPage(id, page); };
	t.bot->onCopyAllResults = [this, id] { CopyAllNasResults(id); };
	t.bot->onPreview = [this](const QString& path, bool open) { ShowPreview(path, open); };
	t.bot->onActSelectedResults = [this, id](const QString& action, const QStringList& paths) { ActSelectedNasResults(id, action, paths); };
	t.bot->onChoice = [this, id](const QString& choice)
		{
			if (Busy()) return;
			// A bare "あおば薬局" was not read as the answer: send it labelled, by the question it answers
			// (choices with @browse = where to save; with @type = the folder name).
			const Turn* qt{ Find(id) };
			const bool en{ qt ? (TurnIsEnglish(*qt) || I18n::English()) : I18n::English() };
			const bool locationQ{ qt && qt->choices.contains("@browse") };
			const bool nameQ{ qt && !locationQ && qt->choices.contains("@type") };
			const QString locPrefix{ en ? QString("Save to: ") : QString(I18n::T("保存先: ")) };
			const QString namePrefix{ en ? QString("Folder name: ") : QString(I18n::T("フォルダ名: ")) };
			if (choice == "@browse")
			{
				const QString dir{ QFileDialog::getExistingDirectory(this, I18n::T("保存先フォルダを選択"),
					QStandardPaths::writableLocation(QStandardPaths::DocumentsLocation)) };
				if (dir.isEmpty()) return;   // cancelled: the buttons stay
				SendPrompt(locPrefix + QDir::toNativeSeparators(dir));
				return;
			}
			if (choice == "@type")
			{
				m_input->clear();
				m_input->SetHint(I18n::T("フォルダの名前を入力して Enter"));
				m_nameHintActive = true;
				m_input->setFocus();
				return;
			}
			QString answer{ choice };
			static const QRegularExpression suggested{ R"(\s*[（(]\s*(おすすめ|suggested|recommended)\s*[)）]\s*$)", QRegularExpression::CaseInsensitiveOption };
			answer.remove(suggested);
			answer = answer.trimmed();
			// "No new folder" is an answer on its own; folder locations and names get their label.
			static const QRegularExpression noFolder{ R"(作らない|no new folder|don'?t make|straight in)", QRegularExpression::CaseInsensitiveOption };
			if (locationQ) answer = locPrefix + answer;
			else if (nameQ && !noFolder.match(answer).hasMatch()) answer = namePrefix + answer;
			SendPrompt(answer);
		};
	t.bot->onRecycleDuplicates = [this, id](const QStringList& copies, const QStringList& keeps)
		{
			m_pendingDupKeeps = keeps;
			ActSelectedNasResults(id, "recycle_dups", copies);
		};
	t.bot->SetCopyText({});

	// A chat from before 2026-12-30: its table and plan belong to a server that is gone, so there is nothing to press.
	const bool old{ !t.oldMode.isEmpty() };
	const QString record{ old ? ChatExport::OldRecord(t) : QString() };
	const QString oldRecord{ record.isEmpty() ? QString() : "\n\n```\n" + record + "\n```" };
	const QJsonObject results{ old ? QJsonObject{} : t.nasResults };

	if (t.state == TurnState::Searching || t.state == TurnState::Waiting)
	{
		RenderWaitingOnly(t);
		t.bot->SetNasResults(QJsonObject{});
		t.bot->SetNasPlan(QJsonObject{}, {}, {}, {});
	}
	else if (t.state == TurnState::NoRag)
	{
		t.bot->SetText(t.answer);
		t.bot->SetCopyText(t.answer);
		t.bot->SetStatus(t.info);
		t.bot->SetThinking({});
		t.bot->SetNasResults(QJsonObject{});
		t.bot->SetNasPlan(QJsonObject{}, {}, {}, {});
	}
	else if (t.state == TurnState::Done)
	{
		const QString text{ t.AnswerText() + oldRecord };
		QString shown{ text.isEmpty() ? I18n::T("*(応答が空でした)*") : text };
		t.bot->SetText(shown);
		t.bot->SetCopyText(text.isEmpty() ? QString() : shown);
		t.bot->SetStatus(t.info);
		t.bot->SetThinking(t.activity.isEmpty() ? t.thinking : t.activity, false);
		t.bot->SetNasResults(results);
		if (old) t.bot->SetNasPlan(QJsonObject{}, {}, {}, {});
		else t.bot->SetNasPlan(t.nasPlan, t.nasPlanState, t.nasOpId, t.nasOpSummary, t.nasRefsState,
			t.nasSwept ? 0 : (int)t.nasEmptied.size());
	}
	else
	{
		t.bot->SetText("**" + (t.state == TurnState::Cancelled ? QString(I18n::T("停止しました")) : QString(I18n::T("エラー"))) + "**\n\n" + t.error + oldRecord);
		t.bot->SetStatus({});
		t.bot->SetThinking(t.activity, false); // shows how far it got before stopping
		// Preserve any search results already retrieved before an LLM error (e.g., daily limit on step 1).
		t.bot->SetNasResults(results);
		t.bot->SetNasPlan(QJsonObject{}, {}, {}, {});
	}
	QStringList sources{ t.sources, t.projectFiles.isEmpty() ? QString() : I18n::T("プロジェクトのファイル: ") + t.projectFiles };
	sources.removeAll(QString());
	t.bot->SetSources(t.state == TurnState::Done ? sources.join("  ·  ") : QString());
	// Answer buttons only on the latest finished turn (older questions were already answered).
	{
		// Answer buttons only on the latest finished turn (older questions were already answered); the question (the last line
		// of the answer) is repeated above them at the bottom of the answer.
		const bool showChoices{ t.state == TurnState::Done && !old && !m_turns.isEmpty() && m_turns.last().id == t.id && !t.choices.isEmpty() };
		QString question;
		if (showChoices)
		{
			const QStringList lines{ t.answer.split('\n', Qt::SkipEmptyParts) };
			for (int i{ int(lines.size()) - 1 }; i >= 0 && question.isEmpty(); i--)
				if (!lines[i].trimmed().isEmpty()) question = lines[i].trimmed().remove(QRegularExpression(R"(^[-*#>\s]+|\*\*)"));
		}
		t.bot->SetChoices(showChoices ? t.choices : QStringList{}, question);
	}
}

void ChatWindow::ScrollToBottom()
{
	QTimer::singleShot(60, this, [this]
		{
			m_scroll->verticalScrollBar()->setValue(m_scroll->verticalScrollBar()->maximum());
		});
}

// ------------------------------------------------------------------ attachment

ChatWindow::Attachment* ChatWindow::AttachmentOf(int key)
{
	for (Attachment& a : m_attachments) if (a.key == key) return &a;
	return nullptr;
}

bool ChatWindow::AttachmentsReady() const
{
	return std::all_of(m_attachments.begin(), m_attachments.end(), [](const Attachment& a) { return a.ready; });
}

void ChatWindow::AttachFiles(QStringList paths)
{
	if (paths.isEmpty())
		paths = QFileDialog::getOpenFileNames(this, I18n::T("資料を添付（複数選べます）"), QSettings().value("lastPdfDir").toString(), DocReader::FileFilter());
	if (paths.isEmpty()) return;
	QSettings().setValue("lastPdfDir", QFileInfo(paths.first()).absolutePath());
	for (const QString& path : paths)
	{
		// the same file once more: read again, not attached twice
		for (const Attachment& a : QList<Attachment>(m_attachments))
			if (QFileInfo(a.path) == QFileInfo(path)) RemoveAttachment(a.key);
		Attachment a;
		a.key = m_nextAttachment++;
		a.path = path;
		a.name = QFileInfo(path).fileName();
		a.status = I18n::T("読み込み待ち");
		m_attachments.append(a);
	}
	UpdateChips();
	ReadNextAttachment();
	QTimer::singleShot(0, this, &ChatWindow::UpdatePrivacyBadge);
	SetBusyUi();
	m_input->setFocus();
}

void ChatWindow::ReadNextAttachment()
{
	if (m_readingAttachment) return;
	for (Attachment& a : m_attachments)
		if (!a.ready)
		{
			m_readingAttachment = a.key;
			a.status = I18n::T("読み込み中…");
			if (a.chip) a.chip->setText("📄 " + a.name + "  ·  " + a.status);
			m_reader.Read(a.path, AppConfig::DrawingOcrExe());   // may fail at once: a is not used after this
			return;
		}
}

void ChatWindow::RemoveAttachment(int key)
{
	const Attachment* a{ AttachmentOf(key) };
	if (!a) return;
	if (!a->cache.isEmpty()) QFile::remove(a->cache);
	if (m_readingAttachment == key)
	{
		m_reader.Cancel();
		m_readingAttachment = 0;
	}
	m_attachments.removeIf([key](const Attachment& x) { return x.key == key; });
	UpdateChips();
	ReadNextAttachment();
	QTimer::singleShot(0, this, &ChatWindow::UpdatePrivacyBadge);
	SetBusyUi();
}

void ChatWindow::ClearAttachments()
{
	m_reader.Cancel();
	m_readingAttachment = 0;
	for (const Attachment& a : m_attachments)
		if (!a.cache.isEmpty()) QFile::remove(a.cache);
	m_attachments.clear();
	UpdateChips();
	QTimer::singleShot(0, this, &ChatWindow::UpdatePrivacyBadge);
	SetBusyUi();
}

void ChatWindow::UpdateChips()
{
	if (!m_chips) return;
	auto* box{ new QWidget };
	box->setObjectName("chipBox");
	auto* rows{ new QVBoxLayout(box) };
	rows->setContentsMargins(0, 0, 0, 4);
	rows->setSpacing(4);
	for (Attachment& a : m_attachments)
	{
		auto* chip{ new QWidget };
		chip->setObjectName("chip");
		chip->setAttribute(Qt::WA_StyledBackground);
		auto* row{ new QHBoxLayout(chip) };
		row->setContentsMargins(10, 5, 6, 5);
		a.chip = new QLabel("📄 " + a.name + "  ·  " + a.status);
		a.chip->setObjectName("chipText");
		a.chip->setTextFormat(Qt::PlainText);
		auto* close{ new QToolButton };
		close->setObjectName("chipClose");
		close->setText("✕");
		close->setToolTip(I18n::T("この資料を外す"));
		close->setCursor(Qt::PointingHandCursor);
		// after the click: the button is deleted with its chip
		connect(close, &QToolButton::clicked, this, [this, key = a.key] { QTimer::singleShot(0, this, [this, key] { RemoveAttachment(key); }); });
		row->addWidget(a.chip, 1);
		row->addWidget(close);
		rows->addWidget(chip, 0, Qt::AlignLeft);
	}
	m_chips->setWidget(box);
	m_chips->setVisible(!m_attachments.isEmpty());
	if (m_attachments.isEmpty()) return;
	box->ensurePolished();
	for (QWidget* w : box->findChildren<QWidget*>()) w->ensurePolished();
	rows->activate();
	const int height{ box->sizeHint().height() };
	const int one{ height / (int)m_attachments.size() };
	m_chips->setFixedHeight(std::min(height, one * 4 + one / 2));   // more than four files: scroll
	m_chips->verticalScrollBar()->setSingleStep(one);
	QTimer::singleShot(0, this, [this] { m_chips->verticalScrollBar()->setValue(m_chips->verticalScrollBar()->maximum()); });
}

void ChatWindow::dragEnterEvent(QDragEnterEvent* e)
{
	for (const QUrl& u : e->mimeData()->urls())
		if (QFileInfo(u.toLocalFile()).isFile())   // one that cannot be read is answered with the reason
		{
			e->acceptProposedAction();
			return;
		}
}

void ChatWindow::dropEvent(QDropEvent* e)
{
	QStringList files;
	for (const QUrl& u : e->mimeData()->urls())
		if (QFileInfo(u.toLocalFile()).isFile()) files << u.toLocalFile();
	if (files.isEmpty()) return;
	// After the drop: a message box here would freeze the Explorer window the files came from.
	QTimer::singleShot(0, this, [this, files] { AttachFiles(files); });
}

// ---- Selected AI not installed: grey Send + notice (install only from Settings, never forced) -------------------------

QString ChatWindow::AiMissingReason() const
{
	const QString prov{ m_provider ? m_provider->currentData().toString() : QString() };
	if (prov.isEmpty()) return I18n::T("AI がまだ選ばれていません。「AI を準備する」を押してください。");
	if (prov == "claude" && LlmClient::ClaudeCli().isEmpty())
		return I18n::T("Claude がまだインストールされていません。「AI を準備する」を押すと入れられます。");
	if (prov == "google" && LlmClient::GoogleCli().isEmpty())
		return I18n::T("Google の AI がまだインストールされていません。「AI を準備する」を押すと入れられます。");
	if (prov == "llama" && LlmClient::LlamaServerExe().isEmpty())
		return I18n::T("この PC の中で動く AI がまだインストールされていません。「AI を準備する」を押すと入れられます。");
	if (prov == "llama" && LlmClient::LlamaModels().isEmpty())
		return I18n::T("この PC の中で動く AI のモデルがまだありません。「AI を準備する」を押すと入れられます。");
	if (prov == "claude" && m_claudeChecked && !m_claudeSignedIn)
		return I18n::T("Claude にまだサインインしていません。「AI を準備する」を押してサインインしてください。");
	return {};
}

QString ChatWindow::AiNotice() const
{
	// The Google check also fails without a network, so it only warns.
	if (m_provider && m_provider->currentData().toString() == "google" && !LlmClient::GoogleCli().isEmpty() && m_googleChecked && !m_googleSignedIn)
		return I18n::T("Google のサインインを確認できませんでした。回答が返らないときは「AI を準備する」からサインインしてください。");
	return {};
}

void ChatWindow::OpenSetup()
{
	SetupDialog d(this);
	const bool chosen{ d.exec() == QDialog::Accepted && !d.Chosen().isEmpty() };
	UpdateGreeting();
	if (chosen)
		if (const int i{ m_provider->findData(d.Chosen()) }; i >= 0)
		{
			m_provider->setCurrentIndex(i);
			QSettings().setValue("provider", d.Chosen());   // also when it was selected already (no change signal)
		}
	CheckClaudeSignIn();
	CheckGoogleSignIn();
	CheckLlamaStatus();
}

void ChatWindow::ShowFirstSetup()
{
	if (!m_newUser) return;
	QTimer::singleShot(300, this, [this]
		{
			QSettings().setValue("setupShown", true);
			OpenSetup();
		});
}

void ChatWindow::UpdateAiAvailability()
{
	if (!m_aiMissingBar) return;
	const QString missing{ AiMissingReason() };
	const QString notice{ missing.isEmpty() ? AiNotice() : missing };
	const QString update{ notice.isEmpty() ? ClaudeUpdateNotice() : QString() };
	const QString why{ notice.isEmpty() ? update : notice };
	const bool installing{ AiSetup::Instance().IsRunning() };
	m_aiMissingOpen->setVisible(update.isEmpty());
	m_claudeUpdate->setVisible(!update.isEmpty());
	m_claudeUpdate->setEnabled(!installing);
	m_claudeLater->setVisible(!update.isEmpty() && !installing);
	m_aiMissingLabel->setText(why);
	m_aiMissingBar->setVisible(!why.isEmpty());
	SetBusyUi();
}
