// ChatWindow: how the window is built (sidebar, header, chat box) and zoom.
#include "ChatWindow.h"
#include "Commands.h"
#include "AiSetup.h"
#include "AppConfig.h"
#include "Bubble.h"
#include "I18n.h"
#include "PreviewPanel.h"
#include "RagPanel.h"
#include "SettingsDialog.h"
#include "SlashCommand.h"
#include "Theme.h"
#include "UserName.h"

#include <QApplication>
#include <QComboBox>
#include <QFrame>
#include <QGridLayout>
#include <QGuiApplication>
#include <QHBoxLayout>
#include <QKeyEvent>
#include <QKeySequence>
#include <QLabel>
#include <QLineEdit>
#include <QListView>
#include <QListWidget>
#include <QMenu>
#include <QMessageBox>
#include <QPlainTextEdit>
#include <QPushButton>
#include <QScreen>
#include <QScrollArea>
#include <QScrollBar>
#include <QSettings>
#include <QShortcut>
#include <QSplitter>
#include <QSyntaxHighlighter>
#include <QTimer>
#include <QToolButton>
#include <QTreeWidget>
#include <QVBoxLayout>
#include <QWheelEvent>
#include <iterator>
#include <windows.h>
#include <dwmapi.h>

namespace
{
	// Highlights a recognized leading command right inside the composer (cobalt blue, crimson red for /tidy).
	class SlashHighlighter : public QSyntaxHighlighter
	{
	public:
		explicit SlashHighlighter(QTextDocument* doc) : QSyntaxHighlighter(doc) {}
	protected:
		void highlightBlock(const QString& text) override
		{
			if (currentBlock().blockNumber() != 0) return;
			const Commands::Typed t{ Commands::Parse(text, Commands::All()) };
			if (t.command.id == Commands::Id::None) return;
			QTextCharFormat fmt;
			fmt.setFontWeight(QFont::Bold);
			fmt.setForeground(QColor(t.command.id == Commands::Id::Tidy ? "#e89ca3" : "#8cb2f0"));
			setFormat(t.start, (int)t.token.size(), fmt);
		}
	};

	QPushButton* SideButton(const QString& text, const QString& name = "sideButton")
	{
		auto* b{ new QPushButton(text) };
		b->setObjectName(name);
		b->setFlat(true);
		b->setSizePolicy(QSizePolicy::Expanding, QSizePolicy::Fixed);
		b->setCursor(Qt::PointingHandCursor);
		return b;
	}

	class UpwardComboBox : public QComboBox
	{
	public:
		explicit UpwardComboBox(QWidget* parent = nullptr) : QComboBox(parent)
		{
			setObjectName("pill");
			auto* v{ new QListView(this) };
			v->setFrameShape(QFrame::NoFrame);
			setView(v);
			if (QWidget* popup{ v->window() })
			{
				popup->setWindowFlag(Qt::NoDropShadowWindowHint, true);
				popup->installEventFilter(this);
			}
			setCursor(Qt::PointingHandCursor);
			setSizeAdjustPolicy(QComboBox::AdjustToContents);
		}

	protected:
		bool eventFilter(QObject* obj, QEvent* e) override
		{
			QWidget* popup{ view() ? view()->window() : nullptr };
			if (obj == popup && popup != window() && !m_placing)
			{
				if (e->type() == QEvent::Move || e->type() == QEvent::Resize || e->type() == QEvent::Show)
				{
					m_placing = true;
					if (e->type() == QEvent::Show)
					{
						DWORD corner{ 3 };
						DwmSetWindowAttribute((HWND)popup->winId(), 33, &corner, sizeof(corner));
					}
					QPoint pos{ mapToGlobal(QPoint(0, -popup->height() - 4)) };
					if (QScreen* sc{ screen() ? screen() : QGuiApplication::primaryScreen() })
					{
						QRect avail{ sc->availableGeometry() };
						if (pos.y() < avail.top()) pos.setY(mapToGlobal(QPoint(0, height() + 4)).y());
						if (pos.x() + popup->width() > avail.right()) pos.setX(avail.right() - popup->width());
						if (pos.x() < avail.left()) pos.setX(avail.left());
					}
					if (popup->pos() != pos) popup->move(pos);
					m_placing = false;
				}
			}
			return QComboBox::eventFilter(obj, e);
		}

	private:
		bool m_placing{ false };
	};

	QComboBox* Pill(QWidget* parent = nullptr) { return new UpwardComboBox(parent); }
}

void ChatWindow::BuildUi()
{
	setWindowTitle("Skippy");
	resize(1320, 860);
	qApp->setStyleSheet(Theme::StyleSheet());

	m_splitter = new QSplitter(Qt::Horizontal);
	m_splitter->setObjectName("root");
	m_splitter->setChildrenCollapsible(false);

	m_sidebar = BuildSidebar();
	m_sidebar->setMinimumWidth(208);
	m_sidebar->setMaximumWidth(340);
	m_splitter->addWidget(m_sidebar);

	auto* main{ new QWidget };
	main->setObjectName("main");
	main->setMinimumWidth(560);
	auto* v{ new QVBoxLayout(main) };
	v->setContentsMargins(0, 0, 0, 0);
	v->setSpacing(0);
	v->addWidget(BuildHeader());

	m_scroll = new QScrollArea;
	m_scroll->setObjectName("scroll");
	m_scroll->setWidgetResizable(true);
	m_scroll->setFrameShape(QFrame::NoFrame);
	m_scroll->setHorizontalScrollBarPolicy(Qt::ScrollBarAlwaysOff);
	m_scroll->verticalScrollBar()->setSingleStep(24);

	auto* host{ new QWidget };
	host->setObjectName("conversation");
	auto* center{ new QHBoxLayout(host) };
	center->setContentsMargins(28, 12, 28, 24);
	auto* column{ new QWidget };
	column->setMaximumWidth(920);
	m_list = new QVBoxLayout(column);
	m_list->setContentsMargins(0, 0, 0, 0);
	m_list->setSpacing(22);

	m_empty = new QWidget;
	auto* ev{ new QVBoxLayout(m_empty) };
	ev->setContentsMargins(0, 84, 0, 0);
	ev->setSpacing(8);
	m_hello = new QLabel;
	m_hello->setObjectName("hello");
	m_hello->setAlignment(Qt::AlignCenter);
	m_hello->setTextFormat(Qt::PlainText);   // a name is never markup
	m_hello->setWordWrap(true);
	UpdateGreeting();
	m_helloSub = new QLabel;
	m_helloSub->setObjectName("helloSub");
	m_helloSub->setAlignment(Qt::AlignCenter);
	m_helloSub->setWordWrap(true);
	ev->addWidget(m_hello);
	ev->addWidget(m_helloSub);

	auto* chipWrap{ new QWidget };
	chipWrap->setMaximumWidth(680);
	auto* chipGrid{ new QGridLayout(chipWrap) };
	chipGrid->setContentsMargins(0, 14, 0, 0);
	chipGrid->setHorizontalSpacing(10);
	chipGrid->setVerticalSpacing(10);
	m_quickChips.clear();
	for (int i{ 0 }; i < 4; i++)
	{
		auto* b{ new QPushButton };
		b->setObjectName("quickChip");
		b->setCursor(Qt::PointingHandCursor);
		b->setSizePolicy(QSizePolicy::Expanding, QSizePolicy::Preferred);
		connect(b, &QPushButton::clicked, this, [this, b]
			{
				const QString prompt{ b->property("prompt").toString() };
				if (prompt.isEmpty() || !m_input) return;
				m_input->setPlainText(prompt);
				m_input->setFocus();
				QTextCursor cur{ m_input->textCursor() };
				cur.movePosition(QTextCursor::End);
				m_input->setTextCursor(cur);
			});
		chipGrid->addWidget(b, i / 2, i % 2);
		m_quickChips << b;
	}
	ev->addWidget(chipWrap, 0, Qt::AlignHCenter);
	m_list->addWidget(m_empty);
	m_list->addStretch();

	center->addStretch(1);
	center->addWidget(column, 100);
	center->addStretch(1);
	m_scroll->setWidget(host);
	v->addWidget(m_scroll, 1);
	v->addWidget(BuildComposer());
	m_splitter->addWidget(main);

	m_preview = new PreviewPanel;
	m_splitter->addWidget(m_preview);

	m_rag = new RagPanel;
	m_rag->SetBackend(&m_retriever);
	m_rag->Load();
	// Keep the right Knowledge Base panel collapsed outside RAG mode by default so the workspace stays calm.
	const bool initialRag{ QSettings().value("ragPanelPinned", false).toBool()
		|| (m_mode && m_mode->currentData().toString() == "rag") };
	m_rag->setVisible(initialRag);
	{
		const QSignalBlocker block(m_ragToggle);
		m_ragToggle->setChecked(initialRag);
	}
	m_splitter->addWidget(m_rag);

	m_splitter->setStretchFactor(0, 0);
	m_splitter->setStretchFactor(1, 1);
	m_splitter->setStretchFactor(2, 0);
	m_splitter->setStretchFactor(3, 0);
	m_splitter->setSizes({ 232, 820, 380, 320 });

	UpdateModeUi();
	UpdatePrivacyBadge();
	setCentralWidget(m_splitter);
}

void ChatWindow::ShowPreview(const QString& path, bool open)
{
	m_preview->Show(path, open);
}

QWidget* ChatWindow::BuildSidebar()
{
	auto* side{ new QFrame };
	side->setObjectName("sidebar");
	auto* v{ new QVBoxLayout(side) };
	v->setContentsMargins(12, 14, 12, 12);
	v->setSpacing(6);

	auto* brand{ new QLabel("Skippy") };
	brand->setObjectName("brand");
	v->addWidget(brand);

	auto* newChat{ SideButton(I18n::T("+  新しいチャット"), "newChat") };
	connect(newChat, &QPushButton::clicked, this, &ChatWindow::NewChat);
	v->addWidget(newChat);
	auto* newProject{ SideButton(I18n::T("+  新しいプロジェクト"), "newChat") };
	newProject->setToolTip(I18n::T("チャットをまとめ、共通の指示とファイルを AI に渡します"));
	connect(newProject, &QPushButton::clicked, this, &ChatWindow::NewProject);
	v->addWidget(newProject);
	v->addSpacing(8);

	auto* chatsLabel{ new QLabel(I18n::T("チャット履歴")) };
	chatsLabel->setObjectName("sectionLabel");
	v->addWidget(chatsLabel);

	m_chatSearch = new QLineEdit;
	m_chatSearch->setObjectName("chatSearch");
	m_chatSearch->setPlaceholderText(I18n::T("チャットを検索"));
	m_chatSearch->setToolTip(I18n::T("チャットの名前・質問・回答・添付資料名から探します"));
	m_chatSearch->setClearButtonEnabled(true);
	auto* searchWait{ new QTimer(this) };
	searchWait->setSingleShot(true);
	searchWait->setInterval(250);
	connect(m_chatSearch, &QLineEdit::textChanged, searchWait, qOverload<>(&QTimer::start));
	connect(searchWait, &QTimer::timeout, this, &ChatWindow::RefreshChatList);
	v->addWidget(m_chatSearch);

	m_chats = new QListWidget;
	m_chats->setObjectName("chatList");
	m_chats->setFrameShape(QFrame::NoFrame);
	m_chats->setHorizontalScrollBarPolicy(Qt::ScrollBarAlwaysOff);
	m_chats->setVerticalScrollMode(QAbstractItemView::ScrollPerPixel);
	m_chats->setTextElideMode(Qt::ElideRight);
	connect(m_chats, &QListWidget::itemClicked, this, [this](QListWidgetItem* it)
		{
			if (const QString project{ it->data(ProjectRole).toString() }; !project.isEmpty())
			{
				SetProjectOpen(project, !ProjectOpen(project));
				QTimer::singleShot(0, this, &ChatWindow::RefreshChatList);   // not while the list handles the click
			}
			else if (const QString chat{ it->data(Qt::UserRole).toString() }; !chat.isEmpty()) OpenChat(chat);
		});
	m_chats->setContextMenuPolicy(Qt::CustomContextMenu);
	connect(m_chats, &QListWidget::customContextMenuRequested, this, [this](const QPoint& p)
		{
			const QListWidgetItem* it{ m_chats->itemAt(p) };
			if (!it || !it->flags()) return;
			const QPoint at{ m_chats->viewport()->mapToGlobal(p) };
			if (const QString project{ it->data(ProjectRole).toString() }; !project.isEmpty()) ShowProjectMenu(project, at);
			else ShowChatMenu(it->data(Qt::UserRole).toString(), at);
		});
	v->addWidget(m_chats, 1);

	auto* div{ new QFrame };
	div->setObjectName("sideDivider");
	v->addWidget(div);

	m_keyStateBtn = new QPushButton;
	m_keyStateBtn->setObjectName("keyStateBtn");
	m_keyStateBtn->setCursor(Qt::PointingHandCursor);
	connect(m_keyStateBtn, &QPushButton::clicked, this, &ChatWindow::OpenSettings);
	v->addWidget(m_keyStateBtn);

	auto* settings{ SideButton(I18n::T("設定")) };
	connect(settings, &QPushButton::clicked, this, &ChatWindow::OpenSettings);
	v->addWidget(settings);
	return side;
}

QWidget* ChatWindow::BuildHeader()
{
	auto* header{ new QFrame };
	header->setObjectName("header");
	auto* h{ new QHBoxLayout(header) };
	h->setContentsMargins(12, 9, 14, 9);
	h->setSpacing(6);

	m_sidebarToggle = new QToolButton;
	m_sidebarToggle->setObjectName("iconGhost");
	m_sidebarToggle->setText("☰");
	m_sidebarToggle->setCursor(Qt::PointingHandCursor);
	m_sidebarToggle->setToolTip(I18n::T("左サイドバーの表示／非表示を切り替えます"));
	connect(m_sidebarToggle, &QToolButton::clicked, this, [this]
		{
			if (m_sidebar) m_sidebar->setVisible(!m_sidebar->isVisible());
		});
	h->addWidget(m_sidebarToggle);

	m_title = new ElidedLabel;
	m_title->setObjectName("chatTitle");
	h->addWidget(m_title, 1);

	m_localBadge = new QLabel;
	m_localBadge->setObjectName("keyState");
	m_localBadge->setVisible(false);
	h->addWidget(m_localBadge);

	m_localRefresh = new QToolButton;
	m_localRefresh->setObjectName("iconGhost");
	m_localRefresh->setText("↻");
	m_localRefresh->setCursor(Qt::PointingHandCursor);
	m_localRefresh->setToolTip(I18n::T("ローカル PC のメタデータ＆本文インデックスを今すぐ差分更新します"));
	m_localRefresh->setVisible(false);
	connect(m_localRefresh, &QToolButton::clicked, this, &ChatWindow::TriggerLocalIndexRefresh);
	h->addWidget(m_localRefresh);

	m_sortBtn = new QToolButton;
	m_sortBtn->setObjectName("ragToggle");
	m_sortBtn->setText(I18n::T("整理"));
	m_sortBtn->setCursor(Qt::PointingHandCursor);
	m_sortBtn->setToolTip(I18n::T("フォルダの未整理ファイル整理・詳細フィルタ（既定: 詳細フィルタ / チャットで /sort・/整理 も利用可）"));
	connect(m_sortBtn, &QToolButton::clicked, this, [this] { OpenSorting(false); });
	h->addWidget(m_sortBtn);

	m_toolsBtn = new QToolButton;
	m_toolsBtn->setObjectName("ragToggle");
	m_toolsBtn->setText(I18n::T("ツール ▾"));
	m_toolsBtn->setCursor(Qt::PointingHandCursor);
	m_toolsBtn->setPopupMode(QToolButton::InstantPopup);
	m_toolsBtn->setToolTip(I18n::T("操作履歴・タグ・保存した検索・整理ルール"));
	auto* toolsMenu{ new QMenu(m_toolsBtn) };
	connect(toolsMenu->addAction(I18n::T("操作履歴…")), &QAction::triggered, this, &ChatWindow::OpenHistory);
	m_tagsMenu = toolsMenu->addMenu(I18n::Label(I18n::T("タグ・保存した検索")));
	connect(m_tagsMenu, &QMenu::aboutToShow, this, &ChatWindow::RebuildTagsMenu);
	m_rulesMenu = toolsMenu->addMenu(I18n::T("整理ルール"));
	connect(m_rulesMenu, &QMenu::aboutToShow, this, &ChatWindow::RebuildRulesMenu);
	toolsMenu->addSeparator();
	connect(toolsMenu->addAction(I18n::T("覚えていること…")), &QAction::triggered, this, &ChatWindow::OpenMemory);
	connect(toolsMenu->addAction(I18n::T("コマンド…")), &QAction::triggered, this, &ChatWindow::OpenCommands);
	connect(toolsMenu->addAction(I18n::T("インデックスを更新")), &QAction::triggered, this, &ChatWindow::TriggerLocalIndexRefresh);
	m_toolsBtn->setMenu(toolsMenu);
	h->addWidget(m_toolsBtn);

	// Scheduled check: 90 s after start, then hourly; only talks to the server when rules exist.
	m_rulesTimer = new QTimer(this);
	m_rulesTimer->setInterval(60 * 60 * 1000);
	connect(m_rulesTimer, &QTimer::timeout, this, &ChatWindow::CheckRules);
	m_rulesTimer->start();
	QTimer::singleShot(90 * 1000, this, &ChatWindow::CheckRules);

	m_ragToggle = new QToolButton;
	m_ragToggle->setObjectName("ragToggle");
	m_ragToggle->setText(I18n::T("資料"));
	m_ragToggle->setCheckable(true);
	m_ragToggle->setCursor(Qt::PointingHandCursor);
	m_ragToggle->setToolTip(I18n::T("右側のナレッジベース（RAG）パネルの表示／非表示を切り替えます"));
	connect(m_ragToggle, &QToolButton::toggled, this, [this](bool on)
		{
			if (!m_rag) return;
			m_rag->setVisible(on);
			QSettings().setValue("ragPanelPinned", on);
		});
	h->addWidget(m_ragToggle);

	RefreshKeyState();
	return header;
}

QWidget* ChatWindow::BuildComposer()
{
	auto* wrap{ new QWidget };
	wrap->setObjectName("composerWrap");
	auto* outer{ new QHBoxLayout(wrap) };
	outer->setContentsMargins(16, 4, 16, 14);

	m_composerBox = new QFrame;
	m_composerBox->setObjectName("composer");
	m_composerBox->setMaximumWidth(960);
	m_composerBox->setSizePolicy(QSizePolicy::Expanding, QSizePolicy::Preferred);
	auto* v{ new QVBoxLayout(m_composerBox) };
	v->setContentsMargins(14, 10, 12, 10);
	v->setSpacing(6);
	{
		m_aiMissingBar = new QWidget;
		auto* h{ new QHBoxLayout(m_aiMissingBar) };
		h->setContentsMargins(0, 0, 0, 2);
		h->setSpacing(8);
		m_aiMissingLabel = new QLabel;
		m_aiMissingLabel->setWordWrap(true);
		m_aiMissingLabel->setStyleSheet("color: #e8c07d; font-weight: 600;");
		h->addWidget(m_aiMissingLabel, 1);
		auto button = [this, h](const QString& text)
			{
				auto* b{ new QPushButton(text) };
				b->setObjectName("secondaryButton");
				b->setCursor(Qt::PointingHandCursor);
				h->addWidget(b);
				return b;
			};
		m_aiMissingOpen = button(I18n::T("AI を準備する"));
		connect(m_aiMissingOpen, &QPushButton::clicked, this, [this] { OpenSetup(); });
		m_claudeUpdate = button(I18n::T("更新する"));
		connect(m_claudeUpdate, &QPushButton::clicked, this, [this]
			{
				m_claudeUpdateError.clear();
				AiSetup::Instance().InstallClaude();
				UpdateAiAvailability();
			});
		m_claudeLater = button(I18n::T("あとで"));
		connect(m_claudeLater, &QPushButton::clicked, this, [this]
			{
				QSettings().setValue("claudeUpdateLater", QDateTime::currentSecsSinceEpoch() + 14 * 24 * 60 * 60);
				m_newClaude.clear();
				m_claudeUpdateError.clear();
				UpdateAiAvailability();
			});
		m_aiMissingBar->setVisible(false);
		v->addWidget(m_aiMissingBar);
	}

	{
		m_newBar = new QWidget;
		auto* h{ new QHBoxLayout(m_newBar) };
		h->setContentsMargins(0, 0, 0, 2);
		h->setSpacing(8);
		m_newLabel = new QLabel;
		m_newLabel->setTextFormat(Qt::PlainText);   // names of files
		m_newLabel->setWordWrap(true);
		m_newLabel->setStyleSheet("color: #8cb2f0; font-weight: 600;");
		h->addWidget(m_newLabel, 1);
		m_newSort = new QPushButton;
		auto* later{ new QPushButton(I18n::T("いいえ")) };
		later->setToolTip(I18n::T("これらのファイルについては、もうお知らせしません"));
		for (QPushButton* b : { m_newSort, later })
		{
			b->setObjectName("secondaryButton");
			b->setCursor(Qt::PointingHandCursor);
			h->addWidget(b);
		}
		connect(m_newSort, &QPushButton::clicked, this, [this] { AnswerNewFiles(true); });
		connect(later, &QPushButton::clicked, this, [this] { AnswerNewFiles(false); });
		m_newBar->setVisible(false);
		v->addWidget(m_newBar);
	}

	m_slashPill = new QLabel;
	m_slashPill->setObjectName("slashPill");
	m_slashPill->setTextFormat(Qt::PlainText);   // shows what is typed
	m_slashPill->setVisible(false);
	v->addWidget(m_slashPill, 0, Qt::AlignLeft);

	m_chips = new QScrollArea;
	m_chips->setFrameShape(QFrame::NoFrame);
	m_chips->setWidgetResizable(true);
	m_chips->setHorizontalScrollBarPolicy(Qt::ScrollBarAlwaysOff);
	m_chips->setStyleSheet("QScrollArea, #chipBox { background: transparent; }");
	m_chips->setVisible(false);
	v->addWidget(m_chips);

	m_input = new ComposerEdit(I18n::T("メッセージを入力…   （Enter で送信）"));
	m_input->setObjectName("input");
	m_input->installEventFilter(this);

	// An AI tool finished installing (from Settings): re-check and enable Send when the selected AI is now there.
	connect(&AiSetup::Instance(), &AiSetup::Progress, this, [this](AiSetup::Tool tool, const QString&, int)
		{
			if (tool == AiSetup::Tool::Claude) UpdateAiAvailability();
		});
	connect(&AiSetup::Instance(), &AiSetup::Finished, this, [this](AiSetup::Tool tool, bool ok, const QString& message)
		{
			if (tool == AiSetup::Tool::Claude)
			{
				if (ok) m_newClaude.clear();
				m_claudeUpdateError = ok || m_newClaude.isEmpty() ? QString() : message;
			}
			UpdateAiAvailability();
			CheckClaudeSignIn();
			CheckGoogleSignIn();
			CheckLlamaStatus();
		});
	connect(&AiSetup::Instance(), &AiSetup::SignInFinished, this, [this](const QString&, bool, const QString&)
		{
			CheckClaudeSignIn();
			CheckGoogleSignIn();
			RefreshKeyState();
		});

	// UI zoom (Ctrl + mouse wheel anywhere in the app, Ctrl+= / Ctrl+- / Ctrl+0).
	qApp->installEventFilter(this);
	for (const QKeySequence& ks : { QKeySequence(QKeySequence::ZoomIn), QKeySequence("Ctrl+="), QKeySequence("Ctrl+Shift+=") })
	{
		auto* sc{ new QShortcut(ks, this) };
		sc->setContext(Qt::ApplicationShortcut);
		connect(sc, &QShortcut::activated, this, [this] { StepZoom(+1); });
	}
	{
		auto* sc{ new QShortcut(QKeySequence(QKeySequence::ZoomOut), this) };
		sc->setContext(Qt::ApplicationShortcut);
		connect(sc, &QShortcut::activated, this, [this] { StepZoom(-1); });
		auto* sc0{ new QShortcut(QKeySequence("Ctrl+0"), this) };
		sc0->setContext(Qt::ApplicationShortcut);
		connect(sc0, &QShortcut::activated, this, [this] { StepZoom(0); });
	}
	new SlashHighlighter(m_input->document());
	connect(m_input, &QPlainTextEdit::textChanged, this, &ChatWindow::UpdateSlashFeedback);
	v->addWidget(m_input);

	auto* row{ new QHBoxLayout };
	row->setSpacing(6);

	auto* attach{ new QToolButton };
	attach->setObjectName("attach");
	attach->setText("＋");
	attach->setToolTip(I18n::T("資料を添付（PDF・Excel・Word・画像・テキスト。複数選べます。ドラッグ＆ドロップもできます）\n画像は、写っている文字を読み取ります"));
	attach->setCursor(Qt::PointingHandCursor);
	connect(attach, &QToolButton::clicked, this, [this] { AttachFiles(); });
	row->addWidget(attach);

	m_mode = Pill();
	m_mode->addItem(I18n::T("通常チャット"), "normal");
	m_mode->addItem(I18n::T("このPC"), "local");
	m_mode->addItem(I18n::T("RAG検索"), "rag");
	m_mode->setToolTip(
		I18n::T("通常チャット: 検索を使わずに AI と会話。\n"
		"このPC: ローカルPC内のファイル・プロジェクト・本文検索、整理（移動・コピー・名前変更・ごみ箱・ZIP・重複検出）。\n"
		"RAG検索: 右側ナレッジベースでチェックした資料から検索して回答。"));
	row->addWidget(m_mode);

	m_provider = Pill();
	m_provider->addItem("Claude", "claude");
	m_provider->addItem("Google", "google");
	m_provider->addItem(I18n::T("llama.cpp (ローカル)"), "llama");
	m_provider->setToolTip(
		I18n::T("Claude: Claude Code CLI（既定）\n"
		"Google: Google CLI / Antigravity（Gemini）\n"
		"llama.cpp: 完全ローカル LLM（外部送信なし・モデルフォルダの .gguf を使用）"));
	row->addWidget(m_provider);

	m_model = Pill();
	m_model->setToolTip(I18n::T("応答モデルを選択"));
	row->addWidget(m_model);

	m_effort = Pill();
	m_effort->setToolTip(I18n::T("推論レベル（low → xhigh / max）"));
	row->addWidget(m_effort);
	row->addStretch(1);

	m_stop = new QToolButton;
	m_stop->setObjectName("stop");
	m_stop->setText("■");
	m_stop->setToolTip(I18n::T("停止"));
	m_stop->setVisible(false);
	m_stop->setCursor(Qt::PointingHandCursor);

	m_send = new QToolButton;
	m_send->setObjectName("send");
	m_send->setText("↑");
	m_send->setToolTip(I18n::T("送信 (Enter)"));
	m_send->setCursor(Qt::PointingHandCursor);

	m_privacyBadge = new QToolButton;
	m_privacyBadge->setObjectName("privacyPill");
	m_privacyBadge->setCursor(Qt::PointingHandCursor);
	m_privacyBadge->setPopupMode(QToolButton::InstantPopup);
	{
		auto* menu{ new QMenu(m_privacyBadge) };
		QAction* blind{ menu->addAction(I18n::T("クラウドの AI にファイルの中身を送らない（推奨）")) };
		blind->setCheckable(true);
		QAction* send{ menu->addAction(I18n::T("📎 添付資料・RAG（本文を AI に送る機能）を使う")) };
		send->setCheckable(true);
		connect(menu, &QMenu::aboutToShow, this, [blind, send]
			{
				blind->setChecked(ContentBlindSetting());
				send->setChecked(ContentSendAllowed());
			});
		connect(blind, &QAction::toggled, this, [this](bool on) { QSettings().setValue("contentBlind", on); UpdatePrivacyBadge(); });
		connect(send, &QAction::toggled, this, [this](bool on) { QSettings().setValue("allowContentSend", on); UpdatePrivacyBadge(); });
		m_privacyBadge->setMenu(menu);
	}
	row->addWidget(m_privacyBadge);
	row->addWidget(m_stop);
	row->addWidget(m_send);
	v->addLayout(row);

	connect(m_send, &QToolButton::clicked, this, &ChatWindow::Send);
	connect(m_stop, &QToolButton::clicked, this, &ChatWindow::CancelCurrent);

	QSettings s;
	m_filling = true;
	int modeIdx{ m_mode->findData(s.value("mode", "normal")) };
	m_mode->setCurrentIndex(modeIdx >= 0 ? modeIdx : 0);
	if (s.value("provider").toString() == "ollama") s.setValue("provider", "llama"); // Ollama was replaced by llama.cpp
	int provIdx{ m_provider->findData(s.value("provider", "claude")) };
	m_provider->setCurrentIndex(provIdx >= 0 ? provIdx : 0);
	m_filling = false;
	FillModelList();

	connect(m_provider, &QComboBox::currentIndexChanged, this, [this]
		{
			if (m_filling) return;
			QSettings st;
			QString prov{ m_provider->currentData().toString() };
			st.setValue("provider", prov);
			FillModelList();
			SaveChoices();
			UpdatePrivacyBadge();
			if (prov == "llama") CheckLlamaStatus();
			UpdateAiAvailability();
		});
	connect(m_model, &QComboBox::currentIndexChanged, this, [this]
		{
			if (m_filling) return;
			FillEffortList();
			SaveChoices();
		});
	connect(m_effort, &QComboBox::currentIndexChanged, this, [this] { if (!m_filling) SaveChoices(); });
	connect(m_mode, &QComboBox::currentIndexChanged, this, [this]
		{
			UpdateModeUi();
			UpdatePrivacyBadge();
			if (!m_filling) SaveChoices();
		});

	outer->addStretch(1);
	outer->addWidget(m_composerBox, 100);
	outer->addStretch(1);
	return wrap;
}

void ChatWindow::SetComposerFocused(bool on)
{
	if (!m_composerBox) return;
	if (m_composerBox->property("focused").toBool() == on) return;
	m_composerBox->setProperty("focused", on);
	m_composerBox->style()->unpolish(m_composerBox);
	m_composerBox->style()->polish(m_composerBox);
	m_composerBox->update();
}

void ChatWindow::UpdateSlashFeedback()
{
	if (!m_composerBox || !m_slashPill || !m_input) return;
	UpdateCommandMenu();
	if (const bool noAi{ CommandWithoutAi() }; noAi != m_noAiCommand)
	{
		m_noAiCommand = noAi;
		SetBusyUi();
	}
	const SlashCommand sc{ ParseSlashCommand(m_input->toPlainText()) };
	const Commands::Typed typed{ Commands::Parse(m_input->toPlainText(), Commands::All()) };
	const bool command{ typed.command.id != Commands::Id::None };
	const QString modeVal{ sc.kind == SlashKind::ShallowSort ? QStringLiteral("shallow") : command ? QStringLiteral("deep") : QString() };
	if (m_composerBox->property("slashCmd").toString() != modeVal)
	{
		m_composerBox->setProperty("slashCmd", modeVal);
		m_composerBox->style()->unpolish(m_composerBox);
		m_composerBox->style()->polish(m_composerBox);
		m_composerBox->update();
	}
	if (!command)
	{
		if (m_slashPill->isVisible()) m_slashPill->setVisible(false);
		return;
	}
	if (m_slashPill->property("slashCmd").toString() != modeVal)
	{
		m_slashPill->setProperty("slashCmd", modeVal);
		m_slashPill->style()->unpolish(m_slashPill);
		m_slashPill->style()->polish(m_slashPill);
	}
	const QString pillText{ sc.kind == SlashKind::DeepSort
		? QString(I18n::T("✓ %1 · 詳細フィルタ（全サブフォルダ・重複除去）→ 計画を作成（実行はボタン承認）")).arg(sc.token)
		: sc.kind == SlashKind::ShallowSort
			? QString(I18n::T("✓ %1 · 直下のみ整理（浅い整理）→ 計画を作成（実行はボタン承認）")).arg(sc.token)
			: QString("✓ %1 · %2").arg(typed.token, typed.command.about) };
	if (m_slashPill->text() != pillText) m_slashPill->setText(pillText);
	if (!m_slashPill->isVisible()) m_slashPill->setVisible(true);
}

void ChatWindow::UpdateQuickChips(const QString& mode)
{
	if (m_quickChips.size() < 4) return;
	struct ChipSpec { QString label; QString prompt; };
	QList<ChipSpec> specs;
	if (mode == "local")
	{
		specs = {
			{ I18n::T("/sort  PDFを探して整理"),
			  I18n::Pick("/整理 PDFファイルを探してドキュメントのフォルダにまとめて", "/sort find all PDF files and put them in a folder in documents") },
			{ I18n::T("/tidy  デスクトップ直下を整理"),
			  I18n::Pick("/片付け デスクトップの未整理ファイルを種類ごとに整理して", "/tidy organize loose files on Desktop by type") },
			{ I18n::T("/dupes  重複ファイルを検出"),
			  I18n::Pick("/重複 ダウンロード", "/dupes Downloads") },
			{ I18n::T("/space  ディスク容量を分析"),
			  I18n::Pick("/容量 ドキュメント", "/space Documents") }
		};
	}
	else if (mode == "rag")
	{
		specs = {
			{ I18n::T("選択中の資料から要点を要約"),
			  I18n::Pick("選択中の資料の重要ポイントを箇条書きで要約して", "Summarize the key points from the selected knowledge base documents") },
			{ I18n::T("仕様・基準値を横断チェック"),
			  I18n::Pick("該当する基準値や注意点を出典付きで教えて", "Find relevant specifications and constraints with citations") },
			{ I18n::T("資料の条件を比較表に整理"),
			  I18n::Pick("資料内の条件の違いを表にまとめて", "Compare the requirements across the selected documents in a table") },
			{ I18n::T("手順をステップごとに確認"),
			  I18n::Pick("手順の流れをステップごとに説明して", "Explain the procedure step by step from the selected docs") }
		};
	}
	else
	{
		specs = {
			{ I18n::T("文章を簡潔に校正"),
			  I18n::Pick("次の文章をビジネスメール向けに簡潔に整えてください:\n", "Rewrite the following text clearly and concisely:\n") },
			{ I18n::T("作業前チェックリストを作成"),
			  I18n::Pick("作業前の確認チェックリストを作って: ", "Create a pre-work checklist for: ") },
			{ I18n::T("Excel 数式・関数を相談"),
			  I18n::Pick("Excel の数式を教えて: ", "Help me write an Excel formula for: ") },
			{ I18n::T("日本語 / English 翻訳"),
			  I18n::Pick("次を自然な英語に翻訳してください:\n", "Translate the following into natural Japanese:\n") }
		};
	}
	for (int i{ 0 }; i < 4; i++)
	{
		m_quickChips[i]->setText(I18n::Label(specs[i].label));
		m_quickChips[i]->setProperty("prompt", specs[i].prompt);
		m_quickChips[i]->setToolTip(specs[i].prompt);
	}
}

void ChatWindow::UpdateModeUi()
{
	m_nameHintActive = false;   // the hint for it goes away here
	QString mode{ m_mode->currentData().toString() };
	if (mode == "local")
	{
		m_helloSub->setText(I18n::T("このPC のファイル検索・分類・安全な整理を行います。"));
		m_input->SetHint(I18n::T("探したいもの、片付けたいことを入力…   （/ でコマンド一覧）"));
		RefreshLocalIndexBadge();
		// BUG-17: privatePaths empty by default -> personal files (payslips…) can reach the AI. Ask once.
		if (!QSettings().value("privatePathsHintShown").toBool() && SettingsDialog::ReadPrivatePaths().isEmpty())
		{
			QSettings().setValue("privatePathsHintShown", true);
			QTimer::singleShot(300, this, [this]
				{
					const auto r{ QMessageBox::question(this, I18n::T("非公開フォルダの設定"),
						I18n::T("非公開フォルダがまだ設定されていません。\n\n"
						"給与明細や個人書類などのフォルダを「設定 → 非公開フォルダ」に追加すると、"
						"その中のファイルは AI に送られず、AI の計画で移動・名前変更もされません。\n\n今すぐ設定しますか？"),
						QMessageBox::Yes | QMessageBox::No, QMessageBox::Yes) };
					if (r == QMessageBox::Yes) OpenSettings();
				});
		}
	}
	else if (mode == "rag")
	{
		m_helloSub->setText(I18n::T("選択したナレッジベース資料から出典付きで回答します。"));
		m_input->SetHint(I18n::T("ナレッジベースに質問…   （Enter で送信）"));
	}
	else
	{
		m_helloSub->setText(I18n::T("ファイル操作を使わずに AI と自由に会話できます。"));
		m_input->SetHint(I18n::T("メッセージを入力…   （/ でコマンド一覧）"));
	}
	if (m_localBadge) m_localBadge->setVisible(mode == "local");
	if (m_localRefresh) m_localRefresh->setVisible(mode == "local");
	if (mode != "local" && m_localStatusTimer) m_localStatusTimer->stop();
	if (mode != "rag" && m_retriever.IsRunning() && !m_retriever.HasPending())
		m_retriever.Stop(300);
	if (m_rag)
	{
		m_rag->SetActive(mode == "rag");
		const bool wantRag{ mode == "rag" || QSettings().value("ragPanelPinned", false).toBool() };
		if (m_rag->isVisible() != wantRag)
		{
			m_rag->setVisible(wantRag);
			if (m_ragToggle)
			{
				const QSignalBlocker block(m_ragToggle);
				m_ragToggle->setChecked(wantRag);
			}
		}
	}
	UpdateQuickChips(mode);
}

bool ChatWindow::eventFilter(QObject* obj, QEvent* e)
{
	// UI zoom: sizes set in code follow the zoom when a widget (window, dialog, card, table) is first shown.
	if (e->type() == QEvent::Polish && obj && obj->isWidgetType() && std::abs(Theme::ZoomFactor() - 1.0) > 0.001)
		Theme::ApplyZoomToWidget(static_cast<QWidget*>(obj));
	// UI zoom: Ctrl + mouse wheel anywhere in Skippy (also over text boxes, which would otherwise zoom only themselves).
	if (e->type() == QEvent::Wheel && obj && obj->isWidgetType())
	{
		auto* w{ static_cast<QWheelEvent*>(e) };
		if (w->modifiers() & Qt::ControlModifier)
		{
			m_zoomWheelAccum += w->angleDelta().y();   // touchpads send small steps: one zoom step per 120
			while (m_zoomWheelAccum >= 120) { m_zoomWheelAccum -= 120; StepZoom(+1); }
			while (m_zoomWheelAccum <= -120) { m_zoomWheelAccum += 120; StepZoom(-1); }
			return true;
		}
	}

	// Back from a browser or terminal: a sign-in that was missing may be done now.
	if (obj == this && e->type() == QEvent::WindowActivate && m_aiMissingOpen && !m_aiMissingOpen->isHidden() && !m_aiMissingBar->isHidden())
	{
		const QString prov{ m_provider->currentData().toString() };
		if (prov == "claude") CheckClaudeSignIn();
		else if (prov == "google") CheckGoogleSignIn();
		else CheckLlamaStatus();
	}

	if ((obj == this || obj == m_composerBox) && (e->type() == QEvent::Resize || e->type() == QEvent::Move) && m_commandMenu && m_commandMenu->isVisible())
		QTimer::singleShot(0, this, [this] { PlaceCommandMenu(); });   // after the layout

	if (obj == m_input)
	{
		if (e->type() == QEvent::FocusIn) SetComposerFocused(true);
		else if (e->type() == QEvent::FocusOut)
		{
			SetComposerFocused(false);
			if (m_commandMenu) m_commandMenu->hide();
		}
		else if (e->type() == QEvent::KeyPress)
		{
			auto* k{ static_cast<QKeyEvent*>(e) };
			if (CommandMenuKey(k)) return true;
			if ((k->key() == Qt::Key_Return || k->key() == Qt::Key_Enter) && !(k->modifiers() & Qt::ShiftModifier))
			{
				if (m_send->isEnabled()) Send();
				return true;
			}
		}
	}
	return QMainWindow::eventFilter(obj, e);
}

// ---- UI zoom (Ctrl + mouse wheel / Ctrl+= / Ctrl+- / Ctrl+0) ---------------------------------------------------------

void ChatWindow::StepZoom(int dir)
{
	static const double steps[]{ 0.7, 0.8, 0.9, 1.0, 1.1, 1.25, 1.5, 1.75, 2.0 };
	const double cur{ Theme::ZoomFactor() };
	double next{ 1.0 };
	if (dir > 0)
	{
		next = steps[std::size(steps) - 1];
		for (double s : steps) if (s > cur + 0.001) { next = s; break; }
	}
	else if (dir < 0)
	{
		next = steps[0];
		for (int i{ int(std::size(steps)) - 1 }; i >= 0; i--) if (steps[i] < cur - 0.001) { next = steps[i]; break; }
	}
	QSettings().setValue("uiZoom", next);

	if (!m_zoomBadge)
	{
		m_zoomBadge = new QLabel(this);
		m_zoomBadge->setAlignment(Qt::AlignCenter);
		m_zoomBadge->setAttribute(Qt::WA_TransparentForMouseEvents);
		m_zoomBadgeTimer = new QTimer(this);
		m_zoomBadgeTimer->setSingleShot(true);
		connect(m_zoomBadgeTimer, &QTimer::timeout, m_zoomBadge, &QLabel::hide);
		m_zoomTimer = new QTimer(this);
		m_zoomTimer->setSingleShot(true);
		m_zoomTimer->setInterval(150);   // several wheel steps -> one restyle
		connect(m_zoomTimer, &QTimer::timeout, this, &ChatWindow::ApplyZoomNow);
	}
	// The badge keeps a fixed look (it is shown while the rest of the UI changes size).
	m_zoomBadge->setStyleSheet("background: rgba(20,24,34,230); color: #e8eef6; border: 1px solid #3b63ad; border-radius: 10px; "
		"padding: 8px 16px; font-size: 13pt; font-weight: 700;");
	m_zoomBadge->setText(QString("🔍 %1%").arg(qRound(next * 100)));
	m_zoomBadge->adjustSize();
	m_zoomBadge->move((width() - m_zoomBadge->width()) / 2, 64);
	m_zoomBadge->show();
	m_zoomBadge->raise();
	m_zoomBadgeTimer->start(1200);
	m_zoomTimer->start();
}

void ChatWindow::ApplyZoomNow()
{
	Theme::ApplyAppTheme(qApp);
	for (QWidget* w : QApplication::allWidgets()) Theme::ApplyZoomToWidget(w);
	for (Turn& t : m_turns)
		if (t.bot) t.bot->RefreshTypography();
	if (m_zoomBadge && m_zoomBadge->isVisible())
	{
		m_zoomBadge->adjustSize();
		m_zoomBadge->move((width() - m_zoomBadge->width()) / 2, 64);
		m_zoomBadge->raise();
	}
}
