#include "SortingDialog.h"
#include "EnvPath.h"
#include "I18n.h"
#include "PreviewPanel.h"
#include "Theme.h"

#include "SettingsDialog.h"

#include <QCheckBox>
#include <QComboBox>
#include <QDate>
#include <QDir>
#include <QFileDialog>
#include <QFileInfo>
#include <QFrame>
#include <QGridLayout>
#include <QHBoxLayout>
#include <QHeaderView>
#include <QInputDialog>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QLabel>
#include <QLineEdit>
#include <QMenu>
#include <QMessageBox>
#include <QPlainTextEdit>
#include <QPushButton>
#include <QRegularExpression>
#include <QSpinBox>
#include <QSplitter>
#include <QStandardPaths>
#include <QTabWidget>
#include <QTableWidget>
#include <QToolButton>
#include <QVBoxLayout>
#include <algorithm>

namespace
{
	enum Col { ColCheck, ColName, ColFolder, ColDest, ColReason, ColCount };
	enum PipeCol { PColCheck, PColName, PColFolder, PColDetail, PColDest, PColCount };
	constexpr int RolePath{ Qt::UserRole + 1 };
	constexpr int RoleYear{ Qt::UserRole + 2 };

	QString DocumentsDir() { return QStandardPaths::writableLocation(QStandardPaths::DocumentsLocation); }

	QString FormatFileSize(qint64 bytes)
	{
		if (bytes >= 1024LL * 1024) return QString::number(bytes / 1024.0 / 1024.0, 'f', 1) + " MB";
		if (bytes >= 1024LL) return QString::number(bytes / 1024.0, 'f', 0) + " KB";
		return QString::number(bytes) + " B";
	}
}

SortingDialog::SortingDialog(QWidget* parent)
	: QDialog(parent)
{
	setWindowTitle(I18n::T("整理・詳細フィルタ"));
	resize(1060, 700);
	Theme::ApplyDarkTitleBar(this);
	auto* root{ new QVBoxLayout(this) };
	root->setContentsMargins(14, 12, 14, 12);

	m_preview = new PreviewPanel;
	m_tabs = new QTabWidget;
	// Deep Filter is default (Tab 0); Quick Sort (shallow top-level) is Tab 1.
	m_tabs->addTab(BuildDeepFilterTab(), I18n::T("🔬 詳細フィルタ（パイプライン）"));
	m_tabs->addTab(BuildQuickSortTab(), I18n::T("📥 受信箱・フォルダ整理（直下のみ）"));
	auto* split{ new QSplitter };
	split->setChildrenCollapsible(false);
	split->addWidget(m_tabs);
	split->addWidget(m_preview);
	split->setStretchFactor(0, 1);
	split->setSizes({ 700, 340 });
	root->addWidget(split, 1);

	connect(m_tabs, &QTabWidget::currentChanged, this, [this](int idx)
		{
			if (idx == 0 && !m_pipePresetsLoaded) emit pipelinePresetsRequested();
		});

	UpdateCount();
	UpdatePipelineCount();
}

// "Preview" for the chosen row; the table is followed while the preview is open.
QPushButton* SortingDialog::PreviewButton(QTableWidget* table, int nameColumn)
{
	auto pathOf = [nameColumn](const QModelIndex& i) { return i.siblingAtColumn(nameColumn).data(RolePath).toString(); };
	PreviewPanel::Follow(table, pathOf, [this](const QString& path, bool open) { m_preview->Show(path, open); });
	auto* b{ new QPushButton(I18n::T("プレビュー")) };
	b->setToolTip(I18n::T("選んだ行の中身を右側に表示します。開いている間は、選んだ行に合わせて変わります（スペースキーでも開けます）"));
	connect(b, &QPushButton::clicked, this, [this, table, pathOf]
		{ m_preview->Show(pathOf(table->model()->index(std::max(0, table->currentRow()), 0))); });
	return b;
}

QWidget* SortingDialog::BuildQuickSortTab()
{
	auto* page{ new QWidget };
	auto* v{ new QVBoxLayout(page) };

	auto* intro{ new QLabel(I18n::T("選んだフォルダの直下にあるファイルと、移動先の提案です。"
		"チェックした行の移動先はダブルクリックで変更できます。「計画を作成」すると、チャットに計画が表示され、"
		"内容を確認して「✓ 実行する」を押すまでファイルは動きません。")) };
	intro->setWordWrap(true);
	v->addWidget(intro);

	// 6.1: which folder to sort. Whole PC (all indexed drives/folders) + inbox + standard folders.
	auto* folderRow{ new QHBoxLayout };
	folderRow->addWidget(new QLabel(I18n::T("整理するフォルダ:")));
	m_folder = new QComboBox;
	m_folder->addItem(I18n::T("PC 全体（未整理ファイルすべて）"), QStringLiteral("__WHOLE_PC__"));
	m_folder->addItem(I18n::T("受信箱フォルダ（整理プロファイルの設定）"), QString());
	const QString docs{ DocumentsDir() };
	for (const QString& p : { QStandardPaths::writableLocation(QStandardPaths::DesktopLocation),
			QStandardPaths::writableLocation(QStandardPaths::DownloadLocation), docs, docs + "/Code" })
		if (!p.isEmpty() && QDir(p).exists())
			m_folder->addItem(QDir::toNativeSeparators(p), QDir::toNativeSeparators(p));
	m_folder->setMinimumContentsLength(40);
	folderRow->addWidget(m_folder, 1);
	auto* choose{ new QPushButton(I18n::T("📁 フォルダを選択…")) };
	folderRow->addWidget(choose);
	m_subfolders = new QCheckBox(I18n::T("中のフォルダも表示"));
	m_subfolders->setToolTip(I18n::T("直下のファイルに加えて、直下のフォルダ（プロジェクトなど）も一覧に出します。"
		"検出したプロジェクトには言語ごとのコードフォルダを提案します。整理プロファイルの移動先フォルダは出しません。"));
	folderRow->addWidget(m_subfolders);
	v->addLayout(folderRow);
	m_scanned = new QLabel;
	m_scanned->setWordWrap(true);
	m_scanned->setTextInteractionFlags(Qt::TextSelectableByMouse);
	v->addWidget(m_scanned);
	connect(m_folder, &QComboBox::currentIndexChanged, this, [this] { emit reloadRequested(); });
	connect(m_subfolders, &QCheckBox::toggled, this, [this] { emit reloadRequested(); });
	connect(choose, &QPushButton::clicked, this, &SortingDialog::ChooseFolder);

	// U9 dashboard: one row of counts; each opens the matching next step.
	m_dash = new QWidget;
	auto* dash{ new QHBoxLayout(m_dash) };
	dash->setContentsMargins(0, 4, 0, 4);
	for (const char* key : { "inbox", "versions", "empty", "rules", "content", "history" })
	{
		auto* b{ new QToolButton };
		b->setObjectName("ragToggle");
		b->setProperty("dashKey", QString::fromLatin1(key));
		b->setText(I18n::T("読み込み中…"));
		b->setCursor(Qt::PointingHandCursor);
		connect(b, &QToolButton::clicked, this, [this, b]
			{
				// 6.1: the inbox chip switches the list back to the inbox folders.
				if (b->property("dashKey").toString() == "inbox")
				{
					const int inboxIdx{ m_folder->findData(QString()) };
					if (m_folder->currentIndex() == inboxIdx && !m_subfolders->isChecked()) return;
					const QSignalBlocker block(m_subfolders);
					m_subfolders->setChecked(false);
					if (m_folder->currentIndex() == inboxIdx) emit reloadRequested();
					else if (inboxIdx >= 0) m_folder->setCurrentIndex(inboxIdx);
					return;
				}
				emit dashboardAction(b->property("dashKey").toString());
			});
		dash->addWidget(b);
		m_dashButtons << b;
	}
	dash->addStretch(1);
	v->addWidget(m_dash);

	m_table = new QTableWidget(0, ColCount);
	m_table->setHorizontalHeaderLabels({ "", I18n::T("ファイル"), I18n::T("場所"), I18n::T("移動先（ダブルクリックで編集）"), I18n::T("理由") });
	m_table->horizontalHeader()->setSectionResizeMode(ColCheck, QHeaderView::ResizeToContents);
	m_table->horizontalHeader()->setSectionResizeMode(ColDest, QHeaderView::Stretch);
	m_table->setColumnWidth(ColName, 260);
	m_table->setColumnWidth(ColFolder, 150);
	m_table->setColumnWidth(ColReason, 220);
	m_table->setSelectionBehavior(QAbstractItemView::SelectRows);
	m_table->setEditTriggers(QAbstractItemView::DoubleClicked | QAbstractItemView::EditKeyPressed);
	m_table->setShowGrid(false);
	m_table->setAlternatingRowColors(true);
	m_table->setVerticalScrollMode(QAbstractItemView::ScrollPerPixel);
	m_table->setHorizontalScrollMode(QAbstractItemView::ScrollPerPixel);
	m_table->verticalHeader()->setVisible(false);
	m_table->verticalHeader()->setDefaultSectionSize(31);
	v->addWidget(m_table, 1);

	m_status = new QLabel;
	m_status->setWordWrap(true);
	v->addWidget(m_status);

	auto* buttons{ new QHBoxLayout };
	m_reload = new QPushButton(I18n::T("↻ 再読み込み"));
	m_setDest = new QPushButton(I18n::T("📁 選択した行の移動先を変更…"));
	m_profileDest = new QToolButton;
	m_profileDest->setText(I18n::T("プロファイルの移動先"));
	m_profileDest->setToolTip(I18n::T("選択した行の移動先を、整理プロファイルの移動先にまとめて設定します"));
	m_profileDest->setPopupMode(QToolButton::InstantPopup);
	m_profileDest->setMenu(new QMenu(m_profileDest));
	connect(m_profileDest->menu(), &QMenu::aboutToShow, this, [this] { FillProfileMenu(m_profileDest->menu(), false); });
	auto* all{ new QPushButton(I18n::T("すべて選択")) };
	auto* none{ new QPushButton(I18n::T("選択解除")) };
	m_plan = new QPushButton(I18n::T("計画を作成"));
	m_plan->setDefault(true);
	auto* close{ new QPushButton(I18n::T("閉じる")) };
	buttons->addWidget(m_reload);
	buttons->addWidget(m_setDest);
	buttons->addWidget(m_profileDest);
	buttons->addWidget(all);
	buttons->addWidget(none);
	buttons->addWidget(PreviewButton(m_table, ColName));
	buttons->addStretch(1);
	buttons->addWidget(m_plan);
	buttons->addWidget(close);
	v->addLayout(buttons);

	auto setAll{ [this](bool on)
		{
			m_filling = true;
			for (int r{ 0 }; r < m_table->rowCount(); r++)
				m_table->item(r, ColCheck)->setCheckState(on && !m_table->item(r, ColDest)->text().trimmed().isEmpty() ? Qt::Checked : Qt::Unchecked);
			m_filling = false;
			UpdateCount();
		} };
	connect(all, &QPushButton::clicked, this, [setAll] { setAll(true); });
	connect(none, &QPushButton::clicked, this, [setAll] { setAll(false); });
	connect(m_reload, &QPushButton::clicked, this, &SortingDialog::reloadRequested);
	connect(m_setDest, &QPushButton::clicked, this, &SortingDialog::SetDestinationForSelected);
	connect(close, &QPushButton::clicked, this, &QDialog::reject);
	connect(m_table, &QTableWidget::itemChanged, this, [this](QTableWidgetItem* it)
		{
			if (m_filling || !it) return;
			if (it->column() == ColDest)
			{
				m_filling = true;
				m_table->item(it->row(), ColCheck)->setCheckState(it->text().trimmed().isEmpty() ? Qt::Unchecked : Qt::Checked);
				m_filling = false;
			}
			UpdateCount();
		});
	connect(m_plan, &QPushButton::clicked, this, [this]
		{
			QList<QPair<QString, QString>> moves;
			for (int r{ 0 }; r < m_table->rowCount(); r++)
				if (m_table->item(r, ColCheck)->checkState() == Qt::Checked)
				{
					const QString dest{ m_table->item(r, ColDest)->text().trimmed() };
					if (!dest.isEmpty())
						moves.append({ m_table->item(r, ColName)->data(RolePath).toString(), QDir::toNativeSeparators(dest) });
				}
			if (!moves.isEmpty()) emit planRequested(moves);
		});

	return page;
}

QWidget* SortingDialog::BuildDeepFilterTab()
{
	auto* page{ new QWidget };
	auto* v{ new QVBoxLayout(page) };
	v->setSpacing(8);

	auto* intro{ new QLabel(I18n::T("サブフォルダ全体を対象に重複を除外し、種類・サイズ・本文キーワード・プリセットで絞り込みます。"
		"残ったファイルは下の表で行ごとに移動先／コピー先を選べるほか、右下の 📦 ボタンで全件を一覧 CSV・バッチ分割・フォルダ整理できます。")) };
	intro->setWordWrap(true);
	v->addWidget(intro);

	// Compact filter panel
	auto* filterBox{ new QFrame };
	filterBox->setFrameShape(QFrame::StyledPanel);
	auto* fg{ new QGridLayout(filterBox) };
	fg->setContentsMargins(10, 8, 10, 8);
	fg->setHorizontalSpacing(8);
	fg->setVerticalSpacing(6);

	// Row 0: Folder (blank = Whole PC) + Whole PC reset + Browse + Preset + Run
	m_pipeFolder = new QLineEdit;
	m_pipeFolder->setPlaceholderText(I18n::T("PC 全体（空欄 = インデックス済みの全ドライブ・フォルダ）"));
	auto* wholePcBtn{ new QPushButton(I18n::T("PC 全体")) };
	wholePcBtn->setToolTip(I18n::T("対象フォルダをクリアして PC 全体を対象にします"));
	connect(wholePcBtn, &QPushButton::clicked, this, [this] { m_pipeFolder->clear(); });
	auto* browse{ new QPushButton(I18n::T("📁 参照…")) };
	connect(browse, &QPushButton::clicked, this, [this]
		{
			const QString start{ m_pipeFolder->text().trimmed().isEmpty() ? DocumentsDir() : m_pipeFolder->text().trimmed() };
			const QString d{ QFileDialog::getExistingDirectory(this, I18n::T("対象フォルダ"), start) };
			if (!d.isEmpty()) m_pipeFolder->setText(QDir::toNativeSeparators(d));
		});
	m_pipePreset = new QComboBox;
	m_pipePreset->addItem(I18n::T("（なし: 下の条件だけで実行）"), QString());
	m_pipePreset->setMinimumWidth(200);
	m_pipeRunBtn = new QPushButton(I18n::T("▶ 絞込を実行"));
	m_pipeRunBtn->setObjectName("primaryButton");
	m_pipeRunBtn->setCursor(Qt::PointingHandCursor);
	connect(m_pipeRunBtn, &QPushButton::clicked, this, [this]
		{
			if (!m_pipeBusy) { TriggerPipelineRun(); return; }
			m_pipeRunBtn->setEnabled(false);
			m_pipeStatus->setText(I18n::T("停止しています…"));
			emit pipelineStopRequested();
		});

	auto* folderWrap{ new QHBoxLayout };
	folderWrap->setContentsMargins(0, 0, 0, 0);
	folderWrap->addWidget(m_pipeFolder, 1);
	folderWrap->addWidget(wholePcBtn);
	folderWrap->addWidget(browse);

	fg->addWidget(new QLabel(I18n::T("対象フォルダ:")), 0, 0);
	fg->addLayout(folderWrap, 0, 1, 1, 3);
	fg->addWidget(new QLabel(I18n::T("パイプライン:")), 0, 4);
	fg->addWidget(m_pipePreset, 0, 5);
	fg->addWidget(m_pipeRunBtn, 0, 6);

	// Row 1: Preset description (shown when preset has one)
	m_pipePresetDesc = new QLabel;
	m_pipePresetDesc->setWordWrap(true);
	m_pipePresetDesc->setObjectName("nasCardHint");
	m_pipePresetDesc->setVisible(false);
	connect(m_pipePreset, &QComboBox::currentIndexChanged, this, [this]
		{
			const QString tip{ m_pipePreset->currentData(Qt::ToolTipRole).toString() };
			m_pipePresetDesc->setText(tip);
			m_pipePresetDesc->setVisible(!tip.isEmpty());
		});
	fg->addWidget(m_pipePresetDesc, 1, 0, 1, 7);

	// Row 2: Simple fields (Types, Min size, Must-have words, Exclude words)
	m_pipeTypes = new QLineEdit;
	m_pipeTypes->setPlaceholderText(I18n::T("PDF, XLSX, JPG"));
	m_pipeMinSize = new QSpinBox;
	m_pipeMinSize->setRange(0, 999999);
	m_pipeMinSize->setSpecialValueText(I18n::T("指定なし"));
	m_pipeMinUnit = new QComboBox;
	m_pipeMinUnit->addItem("KB", 1024);
	m_pipeMinUnit->addItem("MB", 1024 * 1024);
	m_pipeMinUnit->setCurrentIndex(1);
	auto* sizeWrap{ new QHBoxLayout };
	sizeWrap->setContentsMargins(0, 0, 0, 0);
	sizeWrap->addWidget(m_pipeMinSize);
	sizeWrap->addWidget(m_pipeMinUnit);

	m_pipeReqAny = new QLineEdit;
	m_pipeReqAny->setPlaceholderText(I18n::T("例: 旅行, 請求（いずれかを含む）"));
	m_pipeExcAny = new QLineEdit;
	m_pipeExcAny->setPlaceholderText(I18n::T("例: テンプレート, 控"));

	fg->addWidget(new QLabel(I18n::T("種類:")), 2, 0);
	fg->addWidget(m_pipeTypes, 2, 1);
	fg->addWidget(new QLabel(I18n::T("最小:")), 2, 2);
	fg->addLayout(sizeWrap, 2, 3);
	fg->addWidget(new QLabel(I18n::T("含む語句:")), 2, 4);
	fg->addWidget(m_pipeReqAny, 2, 5, 1, 2);

	// Row 3: Exclude words + Dedup + Advanced JSON toggle + Build with AI
	m_pipeDedup = new QCheckBox(I18n::T("重複を除外（SHA-256）"));
	m_pipeDedup->setChecked(true);
	m_pipeAdvToggle = new QToolButton;
	m_pipeAdvToggle->setText(I18n::T("▸ 詳細（JSON）"));
	m_pipeAdvToggle->setCheckable(true);
	m_pipeAdvToggle->setAutoRaise(true);
	m_pipeAdvToggle->setCursor(Qt::PointingHandCursor);

	fg->addWidget(new QLabel(I18n::T("除外語句:")), 3, 0);
	fg->addWidget(m_pipeExcAny, 3, 1, 1, 3);
	fg->addWidget(m_pipeDedup, 3, 4, 1, 2);
	fg->addWidget(m_pipeAdvToggle, 3, 6);

	// Row 4: Natural-language AI builder (optional, no JSON needed)
	m_pipeAiEdit = new QLineEdit;
	m_pipeAiEdit->setPlaceholderText(I18n::T("自然文で依頼（任意）: 例「重複を除いて旅行を含む PDF と Excel をバケット分けして」"));
	m_pipeAiBtn = new QPushButton(I18n::T("AI で作成"));
	connect(m_pipeAiBtn, &QPushButton::clicked, this, [this]
		{
			const QString want{ m_pipeAiEdit->text().trimmed() };
			if (want.isEmpty()) { QMessageBox::warning(this, I18n::T("詳細フィルタ"), I18n::T("やりたいことを入力してください。")); return; }
			const QString folder{ m_pipeFolder->text().trimmed() };
			if (!folder.isEmpty() && !QDir(folder).exists()) { QMessageBox::warning(this, I18n::T("詳細フィルタ"), I18n::T("対象フォルダがありません。")); return; }
			emit pipelineBuildWithAiRequested(folder, want);
		});
	fg->addWidget(new QLabel(I18n::T("AI に依頼:")), 4, 0);
	fg->addWidget(m_pipeAiEdit, 4, 1, 1, 5);
	fg->addWidget(m_pipeAiBtn, 4, 6);

	// Row 5: Collapsible Advanced JSON (hidden by default)
	m_pipeJsonEdit = new QPlainTextEdit;
	m_pipeJsonEdit->setVisible(false);
	m_pipeJsonEdit->setMaximumHeight(90);
	m_pipeJsonEdit->setPlaceholderText(I18n::T("上級者向け JSON 配列（入力するとプリセット／簡易条件の代わりに使用）: [{\"name\":\"big\",\"label\":\"1 MB+\",\"min_size_bytes\":1048576}]"));
	connect(m_pipeAdvToggle, &QToolButton::toggled, this, [this](bool on)
		{
			m_pipeAdvToggle->setText(on ? I18n::T("▾ 詳細（JSON）") : I18n::T("▸ 詳細（JSON）"));
			m_pipeJsonEdit->setVisible(on);
		});
	fg->addWidget(m_pipeJsonEdit, 5, 0, 1, 7);

	fg->setColumnStretch(1, 2);
	fg->setColumnStretch(5, 2);
	v->addWidget(filterBox);

	// Compact funnel summary strip (shown after a run — even when 0 items survive!)
	m_pipeFunnelBox = new QFrame;
	m_pipeFunnelBox->setVisible(false);
	auto* funnelLay{ new QHBoxLayout(m_pipeFunnelBox) };
	funnelLay->setContentsMargins(6, 4, 6, 4);
	auto* funnelTextCol{ new QVBoxLayout };
	funnelTextCol->setSpacing(2);
	m_pipeFunnelLabel = new QLabel;
	m_pipeFunnelLabel->setWordWrap(true);
	m_pipeChipsLabel = new QLabel;
	m_pipeChipsLabel->setWordWrap(true);
	m_pipeChipsLabel->setObjectName("nasCardHint");
	funnelTextCol->addWidget(m_pipeFunnelLabel);
	funnelTextCol->addWidget(m_pipeChipsLabel);
	m_pipeSaveBtn = new QPushButton(I18n::T("💾 パイプライン保存"));
	m_pipeSaveBtn->setEnabled(false);
	connect(m_pipeSaveBtn, &QPushButton::clicked, this, [this]
		{
			if (m_pipeRunId.isEmpty()) return;
			bool ok{ false };
			const QString name{ QInputDialog::getText(this, I18n::T("パイプラインとして保存"),
				I18n::T("名前（英数字と _ 推奨。次から「保存済みパイプライン」として選べます）:"), QLineEdit::Normal, QString(), &ok).trimmed() };
			if (ok && !name.isEmpty()) emit pipelineSaveRequested(m_pipeRunId, name);
		});
	funnelLay->addLayout(funnelTextCol, 1);
	funnelLay->addWidget(m_pipeSaveBtn);
	v->addWidget(m_pipeFunnelBox);

	// Sort-style interactive checkbox table!
	m_pipeTable = new QTableWidget(0, PColCount);
	m_pipeTable->setHorizontalHeaderLabels({ "", I18n::T("ファイル"), I18n::T("場所"), I18n::T("詳細"), I18n::T("保存先（ダブルクリックで編集）") });
	m_pipeTable->horizontalHeader()->setSectionResizeMode(PColCheck, QHeaderView::ResizeToContents);
	m_pipeTable->horizontalHeader()->setSectionResizeMode(PColDest, QHeaderView::Stretch);
	m_pipeTable->setColumnWidth(PColName, 240);
	m_pipeTable->setColumnWidth(PColFolder, 150);
	m_pipeTable->setColumnWidth(PColDetail, 210);
	m_pipeTable->setSelectionBehavior(QAbstractItemView::SelectRows);
	m_pipeTable->setEditTriggers(QAbstractItemView::DoubleClicked | QAbstractItemView::EditKeyPressed);
	m_pipeTable->setShowGrid(false);
	m_pipeTable->setAlternatingRowColors(true);
	m_pipeTable->setVerticalScrollMode(QAbstractItemView::ScrollPerPixel);
	m_pipeTable->setHorizontalScrollMode(QAbstractItemView::ScrollPerPixel);
	m_pipeTable->verticalHeader()->setVisible(false);
	m_pipeTable->verticalHeader()->setDefaultSectionSize(31);
	v->addWidget(m_pipeTable, 1);

	m_pipeStatus = new QLabel(I18n::T("上の条件またはプリセットを選んで「▶ 絞込を実行」を押してください。"));
	m_pipeStatus->setWordWrap(true);
	v->addWidget(m_pipeStatus);

	// Bottom action bar (same Sort convenience + Copy/Move + Export All)
	auto* btns{ new QHBoxLayout };
	m_pipeSetDest = new QPushButton(I18n::T("📁 選択した行の保存先を変更…"));
	m_pipeProfileDest = new QToolButton;
	m_pipeProfileDest->setText(I18n::T("プロファイルの移動先"));
	m_pipeProfileDest->setToolTip(I18n::T("選択した行の保存先を、整理プロファイルの移動先にまとめて設定します"));
	m_pipeProfileDest->setPopupMode(QToolButton::InstantPopup);
	m_pipeProfileDest->setMenu(new QMenu(m_pipeProfileDest));
	connect(m_pipeProfileDest->menu(), &QMenu::aboutToShow, this, [this] { FillProfileMenu(m_pipeProfileDest->menu(), true); });
	auto* pAll{ new QPushButton(I18n::T("すべて選択")) };
	auto* pNone{ new QPushButton(I18n::T("選択解除")) };
	m_pipeOpBox = new QComboBox;
	m_pipeOpBox->addItem(I18n::T("コピー"), "copy");
	m_pipeOpBox->addItem(I18n::T("移動"), "move");
	m_pipeExportAll = new QPushButton(I18n::T("📦 全件を出力…"));
	m_pipeExportAll->setToolTip(I18n::T("一致した全件（表に収まらない分も含む）を一覧 CSV・バッチ分割・フォルダ整理します"));
	m_pipeExportAll->setEnabled(false);
	m_pipePlan = new QPushButton(I18n::T("計画を作成（0 件）"));
	m_pipePlan->setEnabled(false);
	auto* pClose{ new QPushButton(I18n::T("閉じる")) };

	btns->addWidget(m_pipeSetDest);
	btns->addWidget(m_pipeProfileDest);
	btns->addWidget(pAll);
	btns->addWidget(pNone);
	btns->addWidget(PreviewButton(m_pipeTable, PColName));
	btns->addWidget(m_pipeOpBox);
	btns->addStretch(1);
	btns->addWidget(m_pipeExportAll);
	btns->addWidget(m_pipePlan);
	btns->addWidget(pClose);
	v->addLayout(btns);

	// Selecting all in Tab 2: if rows have destinations, check all of them; if none have destinations yet,
	// highlight all rows so one click on "📁 選択した行の保存先を変更…" or "プロファイルの移動先" fills every row!
	connect(pAll, &QPushButton::clicked, this, [this]
		{
			bool anyDest{ false };
			for (int r{ 0 }; r < m_pipeTable->rowCount(); r++)
				if (!m_pipeTable->item(r, PColDest)->text().trimmed().isEmpty()) { anyDest = true; break; }
			if (!anyDest)
			{
				m_pipeTable->selectAll();
				if (m_pipeTable->rowCount() > 0)
					m_pipeStatus->setText(I18n::T("全行を選択しました。「📁 選択した行の保存先を変更…」または「プロファイルの移動先」で保存先を設定してください。"));
				return;
			}
			m_pipeFilling = true;
			for (int r{ 0 }; r < m_pipeTable->rowCount(); r++)
				m_pipeTable->item(r, PColCheck)->setCheckState(!m_pipeTable->item(r, PColDest)->text().trimmed().isEmpty() ? Qt::Checked : Qt::Unchecked);
			m_pipeFilling = false;
			UpdatePipelineCount();
		});
	connect(pNone, &QPushButton::clicked, this, [this]
		{
			m_pipeFilling = true;
			for (int r{ 0 }; r < m_pipeTable->rowCount(); r++)
				m_pipeTable->item(r, PColCheck)->setCheckState(Qt::Unchecked);
			m_pipeFilling = false;
			m_pipeTable->clearSelection();
			UpdatePipelineCount();
		});
	connect(m_pipeSetDest, &QPushButton::clicked, this, &SortingDialog::SetPipelineDestinationForSelected);
	connect(m_pipeExportAll, &QPushButton::clicked, this, [this]
		{
			if (!m_pipeRunId.isEmpty() && m_pipeTotalKept > 0) emit pipelineExportAllRequested(m_pipeRunId);
		});
	connect(pClose, &QPushButton::clicked, this, &QDialog::reject);
	connect(m_pipeTable, &QTableWidget::itemChanged, this, [this](QTableWidgetItem* it)
		{
			if (m_pipeFilling || !it) return;
			if (it->column() == PColDest)
			{
				m_pipeFilling = true;
				m_pipeTable->item(it->row(), PColCheck)->setCheckState(it->text().trimmed().isEmpty() ? Qt::Unchecked : Qt::Checked);
				m_pipeFilling = false;
			}
			UpdatePipelineCount();
		});
	connect(m_pipePlan, &QPushButton::clicked, this, [this]
		{
			QList<QPair<QString, QString>> items;
			QSet<QString> seenSrc;
			for (int r{ 0 }; r < m_pipeTable->rowCount(); r++)
				if (m_pipeTable->item(r, PColCheck)->checkState() == Qt::Checked)
				{
					const QString dest{ m_pipeTable->item(r, PColDest)->text().trimmed() };
					const QString src{ m_pipeTable->item(r, PColName)->data(RolePath).toString() };
					if (!dest.isEmpty() && !src.isEmpty() && !seenSrc.contains(src.toLower()))
					{
						seenSrc.insert(src.toLower());
						items.append({ src, QDir::toNativeSeparators(dest) });
					}
				}
			if (!items.isEmpty()) emit pipelinePlanRequested(m_pipeOpBox->currentData().toString(), items);
		});

	return page;
}

void SortingDialog::SwitchToFilterTab()
{
	if (m_tabs) m_tabs->setCurrentIndex(0);
}

void SortingDialog::SwitchToQuickSortTab()
{
	if (m_tabs) m_tabs->setCurrentIndex(1);
}

void SortingDialog::SetPipelinePresets(const QJsonArray& presets)
{
	const QString prev{ m_pipePreset->currentData().toString() };
	const QSignalBlocker block(m_pipePreset);
	m_pipePreset->clear();
	for (const QJsonValue& v : presets)
	{
		const QJsonObject p{ v.toObject() };
		m_pipePreset->addItem(p.value("name").toString() + (p.value("builtin").toBool() ? QString() : I18n::T("（保存済み）")), p.value("name").toString());
		m_pipePreset->setItemData(m_pipePreset->count() - 1, p.value("description").toString(), Qt::ToolTipRole);
	}
	m_pipePreset->addItem(I18n::T("（なし: 下の条件だけで実行）"), QString());
	const int idx{ m_pipePreset->findData(prev) };
	m_pipePreset->setCurrentIndex(idx >= 0 ? idx : 0);
	const QString tip{ m_pipePreset->currentData(Qt::ToolTipRole).toString() };
	m_pipePresetDesc->setText(tip);
	m_pipePresetDesc->setVisible(!tip.isEmpty());
	m_pipePresetsLoaded = true;
}

void SortingDialog::TriggerPipelineRun()
{
	const QString folder{ m_pipeFolder->text().trimmed() };
	if (!folder.isEmpty() && !QDir(folder).exists())
	{
		QMessageBox::warning(this, I18n::T("詳細フィルタ"), I18n::T("対象フォルダがありません。"));
		return;
	}
	auto splitTokens = [](const QString& raw) -> QStringList
		{
			return raw.trimmed().split(QRegularExpression(QStringLiteral("[,、;\\s]+")), Qt::SkipEmptyParts);
		};

	const QString preset{ m_pipePreset->currentData().toString() };
	// Only while the editor is open: a forgotten text in the closed one must not replace the conditions on screen.
	const QString json{ m_pipeAdvToggle->isChecked() ? m_pipeJsonEdit->toPlainText().trimmed() : QString() };
	QJsonArray stages;
	QJsonObject args{ { "roots", folder.isEmpty() ? QJsonArray{} : QJsonArray{ folder } }, { "sample_limit", 200 } };
	if (!preset.isEmpty()) args.insert("preset", preset);

	QJsonObject specObj;
	const QStringList typeList{ splitTokens(m_pipeTypes->text()) };
	if (!typeList.isEmpty())
	{
		QJsonArray ta;
		for (const QString& t : typeList) ta.append(t);
		specObj.insert("source", QJsonObject{ { "types", ta } });
	}
	if (!m_pipeDedup->isChecked())
		specObj.insert("deduplicate", QJsonObject{ { "mode", "none" } });
	if (!specObj.isEmpty()) args.insert("spec", specObj);

	if (!json.isEmpty())
	{
		QJsonParseError pe{};
		const QJsonDocument doc{ QJsonDocument::fromJson(json.toUtf8(), &pe) };
		if (pe.error != QJsonParseError::NoError || !doc.isArray())
		{
			QMessageBox::warning(this, I18n::T("詳細フィルタ"), I18n::T("条件は JSON の配列 [ … ] で書いてください: ") + pe.errorString());
			return;
		}
		stages = doc.array();
		args.insert("stages", stages);
	}
	else
	{
		QJsonArray simple;
		if (m_pipeMinSize->value() > 0)
		{
			const qint64 mult{ m_pipeMinUnit->currentData().toLongLong() };
			const qint64 bytes{ (qint64)m_pipeMinSize->value() * mult };
			const QString lbl{ QString("%1 %2+").arg(m_pipeMinSize->value()).arg(m_pipeMinUnit->currentText()) };
			simple.append(QJsonObject{ { "name", "min_size" }, { "label", lbl }, { "min_size_bytes", bytes } });
		}
		const QStringList reqWords{ splitTokens(m_pipeReqAny->text()) };
		if (!reqWords.isEmpty())
		{
			QJsonArray ka;
			for (const QString& w : reqWords) ka.append(w);
			simple.append(QJsonObject{ { "name", "require_words" }, { "label", I18n::T("含む語句: ") + reqWords.join(" / ") }, { "require_any", ka } });
		}
		const QStringList excWords{ splitTokens(m_pipeExcAny->text()) };
		if (!excWords.isEmpty())
		{
			QJsonArray ka;
			for (const QString& w : excWords) ka.append(w);
			simple.append(QJsonObject{ { "name", "exclude_words" }, { "label", I18n::T("除外語句: ") + excWords.join(" / ") }, { "exclude_any", ka } });
		}
		if (!simple.isEmpty())
		{
			if (!preset.isEmpty()) args.insert("append_stages", simple);
			else { stages = simple; args.insert("stages", stages); }
		}
	}

	if (preset.isEmpty() && stages.isEmpty() && typeList.isEmpty())
	{
		QMessageBox::warning(this, I18n::T("詳細フィルタ"), I18n::T("パイプラインを選ぶか、条件を入力してください。"));
		return;
	}

	m_pipeRunId.clear();   // until the new result is there, "save" and "export" would mean the old one
	m_pipeSaveBtn->setEnabled(false);
	m_pipeExportAll->setEnabled(false);
	SetPipelineBusy(true, I18n::T("絞り込みを実行しています…（重複の確認とファイルの読み取り）"));
	emit pipelineRunRequested(args);
}

void SortingDialog::SetPipelineBusy(bool busy, const QString& statusText)
{
	m_pipeBusy = busy;
	m_pipeRunBtn->setEnabled(true);
	m_pipeRunBtn->setText(busy ? I18n::T("■ 停止") : I18n::T("▶ 絞込を実行"));
	m_pipeAiBtn->setEnabled(!busy);
	if (!statusText.isEmpty()) m_pipeStatus->setText(statusText);
}

void SortingDialog::SetPipelineError(const QString& error)
{
	SetPipelineBusy(false, "✖ " + error);
}

void SortingDialog::SetPipelineResult(const QJsonObject& payload)
{
	SetPipelineBusy(false);
	m_pipeRunId = payload.value("run_id").toString();
	m_pipeTotalKept = payload.value("kept_units").toInt();

	// Funnel summary & diagnostic chips (shown even when 0 items survive!)
	const QJsonArray funnel{ payload.value("funnel").toArray() };
	QStringList parts;
	QStringList tipLines;
	for (const QJsonValue& fv : funnel)
	{
		const QJsonObject f{ fv.toObject() };
		const QString lbl{ f.value("label").toString(f.value("stage").toString()) };
		const qint64 rem{ f.value("remaining").toInteger() };
		const qint64 rm{ f.value("removed").toInteger() };
		parts << QString("%1: %2%3").arg(lbl).arg(rem).arg(rm > 0 ? QString(" (−%1)").arg(rm) : QString());
		tipLines << QString("%1: %2%3").arg(lbl).arg(rem).arg(rm > 0 ? QString("  −%1").arg(rm) : QString());
	}
	m_pipeFunnelBox->setVisible(!funnel.isEmpty());
	m_pipeFunnelLabel->setText(parts.join("  →  "));
	m_pipeFunnelLabel->setToolTip(tipLines.join("\n"));

	QStringList chips;
	auto chip = [&](const char* key, const char* fmt) { const qint64 n{ payload.value(key).toInteger() }; if (n > 0) chips << QString(I18n::T(fmt)).arg(n); };
	chip("dedup_skipped", "🔁 重複除外: %1 件");
	chip("skipped_private", "🔒 非公開スキップ: %1 件");
	chip("skipped_cloud_only", "☁ クラウド専用スキップ: %1 件");
	chip("no_text_layer", "📄 テキストなし: %1 件");
	chip("read_errors", "⚠ 読めなかったファイル: %1 件");
	chip("unreadable_folders", "⚠ 開けなかったフォルダ: %1 件");
	if (payload.value("candidates_truncated").toBool()) chips << I18n::T("✂ 対象が多いため先頭 50,000 件まで");
	m_pipeChipsLabel->setText(chips.join("　"));
	m_pipeChipsLabel->setVisible(!chips.isEmpty());
	m_pipeSaveBtn->setEnabled(!m_pipeRunId.isEmpty());

	// Populate interactive checkbox table
	m_pipeFilling = true;
	m_pipeTable->setRowCount(0);
	const QJsonArray items{ payload.value("items").toArray() };
	m_pipeTable->setRowCount((int)items.size());
	for (int r{ 0 }; r < items.size(); r++)
	{
		const QJsonObject o{ items[r].toObject() };
		const QString path{ o.value("path").toString() };
		const QString name{ o.value("name").toString() };
		const QString parentPath{ QFileInfo(path).absolutePath() };
		const QString parentName{ QDir(parentPath).dirName().isEmpty() ? parentPath : QDir(parentPath).dirName() };
		const QString mod{ o.value("modified").toString() };

		auto* check{ new QTableWidgetItem };
		check->setFlags(Qt::ItemIsEnabled | Qt::ItemIsUserCheckable | Qt::ItemIsSelectable);
		check->setCheckState(Qt::Unchecked);

		auto* nameItem{ new QTableWidgetItem(name) };
		nameItem->setData(RolePath, path);
		nameItem->setData(RoleYear, mod.left(4));
		nameItem->setToolTip(path + (mod.isEmpty() ? QString() : "\n" + mod));
		nameItem->setFlags(nameItem->flags() & ~Qt::ItemIsEditable);

		auto* folderItem{ new QTableWidgetItem(parentName) };
		folderItem->setToolTip(QDir::toNativeSeparators(parentPath));
		folderItem->setFlags(folderItem->flags() & ~Qt::ItemIsEditable);

		QStringList details;
		if (!o.value("unit_label").toString().isEmpty()) details << o.value("unit_label").toString();
		const qint64 sz{ o.value("size_bytes").toInteger() };
		if (sz > 0) details << FormatFileSize(sz);
		if (o.value("width").toInt() > 0) details << QString("%1×%2").arg(o.value("width").toInt()).arg(o.value("height").toInt());
		if (!o.value("bucket").toString().isEmpty()) details << o.value("bucket").toString();
		auto* detailItem{ new QTableWidgetItem(details.join(" · ")) };
		detailItem->setFlags(detailItem->flags() & ~Qt::ItemIsEditable);

		auto* destItem{ new QTableWidgetItem };
		m_pipeTable->setItem(r, PColCheck, check);
		m_pipeTable->setItem(r, PColName, nameItem);
		m_pipeTable->setItem(r, PColFolder, folderItem);
		m_pipeTable->setItem(r, PColDetail, detailItem);
		m_pipeTable->setItem(r, PColDest, destItem);
	}
	m_pipeFilling = false;

	const qint64 ms{ payload.value("elapsed_ms").toInteger(-1) };
	if (m_pipeTotalKept == 0)
	{
		m_pipeStatus->setText(I18n::T("条件に一致するファイルはありませんでした。上のファネルでどの段階で除外されたか確認できます。"));
	}
	else if (m_pipeTotalKept > items.size())
	{
		m_pipeStatus->setText(QString(I18n::T("一致 %1 件中、先頭 %2 件を表示しています（%3 ms）。全件を一括で CSV 保存・整理・分割するときは右下の「📦 全 %1 件を出力…」を使ってください。"))
			.arg(m_pipeTotalKept).arg(items.size()).arg(ms));
	}
	else
	{
		m_pipeStatus->setText(QString(I18n::T("一致 %1 件（%2 ms）。行を選んで保存先を指定して「計画を作成」、または「📦 全 %1 件を出力…」で CSV／一括整理できます。"))
			.arg(m_pipeTotalKept).arg(ms));
	}
	m_pipeExportAll->setText(m_pipeTotalKept > 0 ? QString(I18n::T("📦 全 %1 件を出力…")).arg(m_pipeTotalKept) : I18n::T("📦 全件を出力…"));
	m_pipeExportAll->setEnabled(!m_pipeRunId.isEmpty() && m_pipeTotalKept > 0);
	UpdatePipelineCount();
}

void SortingDialog::SetDashboardError(const QString& error)
{
	for (QToolButton* b : m_dashButtons)
	{
		b->setText("—");
		b->setToolTip(I18n::T("ダッシュボードを読み込めませんでした: ") + error);
	}
}

void SortingDialog::SetDashboard(const QJsonObject& p)
{
	auto mb{ [](qint64 b) { return b >= 1024LL * 1024 * 1024 ? QString::number(b / 1024.0 / 1024.0 / 1024.0, 'f', 1) + " GB"
		: QString::number(b / 1024.0 / 1024.0, 'f', b >= 10LL * 1024 * 1024 ? 0 : 1) + " MB"; } };
	for (QToolButton* b : m_dashButtons)
	{
		const QString k{ b->property("dashKey").toString() };
		if (k == "inbox")
		{
			if (!p.contains("inbox_files")) continue;   // filled from the list below (SetItems)
			b->setText(QString(I18n::T("📥 受信箱 %1 件（提案 %2）")).arg(p.value("inbox_files").toInt()).arg(p.value("inbox_suggested").toInt()));
			b->setToolTip(I18n::T("受信箱フォルダ直下の未整理ファイル（下の一覧）"));
		}
		else if (k == "versions")
		{
			const int g{ p.value("version_groups").toInt() };
			b->setText(QString(I18n::T("🗂 古い版 %1 グループ")).arg(g) + (g > 0 ? " (" + mb(p.value("version_recoverable_bytes").toInteger()) + ")" : QString()));
			b->setToolTip(I18n::T("クリックするとチャットで古い版・コピーを確認します"));
		}
		else if (k == "empty")
		{
			b->setText(QString(I18n::T("📁 空フォルダ %1 件")).arg(p.value("empty_folders").toInt()));
			b->setToolTip(I18n::T("クリックするとチャットで空フォルダをごみ箱へ移す計画を作ります"));
		}
		else if (k == "rules")
		{
			b->setText(QString(I18n::T("⚙ ルール待ち %1 件")).arg(p.value("rule_pending").toInt()));
			b->setToolTip(I18n::T("保存したルール %1 個。クリックでルールのメニューを開きます").arg(p.value("rules").toInt()));
		}
		else if (k == "content")
		{
			b->setText(QString(I18n::T("📄 本文未反映 %1 件")).arg(p.value("content_pending").toInt()));
			b->setToolTip(I18n::T("クリックで本文インデックスを更新します"));
		}
		else if (k == "history")
		{
			b->setText(QString(I18n::T("🕘 今日の操作 %1 件")).arg(p.value("operations_today").toInt()));
			b->setToolTip(I18n::T("クリックで操作履歴を開きます"));
		}
	}
}

QStringList SortingDialog::Folders() const
{
	const QString f{ m_folder->currentData().toString() };
	return (f.isEmpty() || f == QStringLiteral("__WHOLE_PC__")) ? QStringList{} : QStringList{ f };
}

bool SortingDialog::IsWholePc() const
{
	return m_folder && m_folder->currentData().toString() == QStringLiteral("__WHOLE_PC__");
}

bool SortingDialog::IncludeSubfolders() const
{
	return m_subfolders->isChecked();
}

QString SortingDialog::RequestKey() const
{
	return (IsWholePc() ? QStringLiteral("__WHOLE_PC__") : Folders().join('|')) + (IncludeSubfolders() ? "|+sub" : "");
}

void SortingDialog::ChooseFolder()
{
	const QString cur{ m_folder->currentData().toString() };
	const QString startDir{ (cur.isEmpty() || cur == QStringLiteral("__WHOLE_PC__")) ? DocumentsDir() : cur };
	const QString dir{ QFileDialog::getExistingDirectory(this, I18n::T("整理するフォルダを選択"), startDir) };
	if (dir.isEmpty()) return;
	const QString native{ QDir::toNativeSeparators(dir) };
	int i{ m_folder->findData(native) };
	if (i < 0)
	{
		m_folder->addItem(native, native);
		i = m_folder->count() - 1;
	}
	if (i == m_folder->currentIndex()) emit reloadRequested();
	else m_folder->setCurrentIndex(i);   // currentIndexChanged reloads
}

QList<int> SortingDialog::SelectedRows(QTableWidget* table) const
{
	QList<int> rows;
	if (!table) return rows;
	for (const QModelIndex& i : table->selectionModel()->selectedRows()) rows << i.row();
	std::sort(rows.begin(), rows.end());
	return rows;
}

void SortingDialog::SetDestinationRows(const QList<int>& rows, const QString& dir)
{
	for (int r : rows)
		if (r < m_table->rowCount())
			if (QTableWidgetItem* it{ m_table->item(r, ColDest) }) it->setText(QDir::toNativeSeparators(dir));   // itemChanged ticks each row
}

void SortingDialog::SetPipelineDestinationRows(const QList<int>& rows, const QString& dir)
{
	for (int r : rows)
		if (r < m_pipeTable->rowCount())
			if (QTableWidgetItem* it{ m_pipeTable->item(r, PColDest) }) it->setText(QDir::toNativeSeparators(dir));
}

// 6.2: the profile's destinations as a menu. {year} is filled per row from the file's date; a destination that
// needs another value ({language} …) cannot be chosen here and is shown disabled.
QString SortingDialog::ExpandEnv(const QString& path) { return ExpandEnvPath(path); }

void SortingDialog::FillProfileMenu(QMenu* menu, bool forPipeline)
{
	menu->clear();
	QString err;
	const QJsonArray dests{ SettingsDialog::ReadOrganizationProfile(&err).value("destinations").toArray() };
	if (dests.isEmpty())
	{
		menu->addAction(err.isEmpty() ? I18n::T("整理プロファイルに移動先がありません") : err)->setEnabled(false);
		return;
	}
	for (const QJsonValue& d : dests)
	{
		const QJsonObject o{ d.toObject() };
		const QString pattern{ QDir::toNativeSeparators(o.value("pattern").toString()) };
		QString rest{ pattern };
		rest.replace("{year}", "", Qt::CaseInsensitive);
		const bool usable{ !pattern.isEmpty() && !rest.contains('{') };
		const QString label{ o.value("name").toString() + "  —  " + pattern
			+ (o.value("description").toString().isEmpty() ? QString() : "  (" + o.value("description").toString() + ")") };
		QAction* a{ menu->addAction(I18n::Label(label)) };
		a->setEnabled(usable);
		if (!usable) a->setToolTip(I18n::T("{language} などの値が必要なため、ここでは選べません"));
		const QString name{ o.value("name").toString() };
		connect(a, &QAction::triggered, this, [this, name, forPipeline]
			{
				if (forPipeline) ApplyProfileDestinationToPipeline(name);
				else ApplyProfileDestination(name);
			});
	}
	menu->setToolTipsVisible(true);
}

bool SortingDialog::ApplyProfileDestination(const QString& name)
{
	QString pattern;
	for (const QJsonValue& d : SettingsDialog::ReadOrganizationProfile().value("destinations").toArray())
		if (d.toObject().value("name").toString().compare(name, Qt::CaseInsensitive) == 0)
			pattern = ExpandEnv(QDir::toNativeSeparators(d.toObject().value("pattern").toString()));
	QString rest{ pattern };
	rest.replace("{year}", "", Qt::CaseInsensitive);
	if (pattern.isEmpty() || rest.contains('{')) return false;
	const QList<int> rows{ SelectedRows(m_table) };
	if (rows.isEmpty()) { SetStatus(I18n::T("先に行を選択してください（Ctrl / Shift で複数選択）。")); return false; }
	for (int r : rows)
	{
		if (r >= m_table->rowCount() || !m_table->item(r, ColName)) continue;
		QString year{ m_table->item(r, ColName)->data(RoleYear).toString() };
		if (year.isEmpty()) year = QString::number(QDate::currentDate().year());
		QString dir{ pattern };
		dir.replace("{year}", year, Qt::CaseInsensitive);
		SetDestinationRows({ r }, dir);
	}
	return true;
}

bool SortingDialog::ApplyProfileDestinationToPipeline(const QString& name)
{
	QString pattern;
	for (const QJsonValue& d : SettingsDialog::ReadOrganizationProfile().value("destinations").toArray())
		if (d.toObject().value("name").toString().compare(name, Qt::CaseInsensitive) == 0)
			pattern = ExpandEnv(QDir::toNativeSeparators(d.toObject().value("pattern").toString()));
	QString rest{ pattern };
	rest.replace("{year}", "", Qt::CaseInsensitive);
	if (pattern.isEmpty() || rest.contains('{')) return false;
	const QList<int> rows{ SelectedRows(m_pipeTable) };
	if (rows.isEmpty()) { m_pipeStatus->setText(I18n::T("先に行を選択してください（Ctrl / Shift で複数選択）。")); return false; }
	for (int r : rows)
	{
		if (r >= m_pipeTable->rowCount() || !m_pipeTable->item(r, PColName)) continue;
		QString year{ m_pipeTable->item(r, PColName)->data(RoleYear).toString() };
		if (year.isEmpty()) year = QString::number(QDate::currentDate().year());
		QString dir{ pattern };
		dir.replace("{year}", year, Qt::CaseInsensitive);
		SetPipelineDestinationRows({ r }, dir);
	}
	return true;
}

void SortingDialog::SetFolder(const QString& folder, bool subfolders)
{
	SwitchToQuickSortTab();
	const QSignalBlocker block1(m_folder), block2(m_subfolders);
	if (!folder.isEmpty())
	{
		const QString native{ QDir::toNativeSeparators(folder) };
		if (m_folder->findData(native) < 0) m_folder->addItem(native, native);
		m_folder->setCurrentIndex(m_folder->findData(native));
	}
	else if (const int inboxIdx{ m_folder->findData(QString()) }; inboxIdx >= 0)
	{
		m_folder->setCurrentIndex(inboxIdx);
	}
	m_subfolders->setChecked(subfolders);
}

#if !defined(NDEBUG) || defined(SKIPPY_DEV_TOOLS)
int SortingDialog::SelectRowsWithoutDestination()
{
	m_table->clearSelection();
	int n{ 0 };
	for (int r{ 0 }; r < m_table->rowCount(); r++)
		if (m_table->item(r, ColDest)->text().trimmed().isEmpty())
		{
			m_table->selectionModel()->select(m_table->model()->index(r, 0), QItemSelectionModel::Select | QItemSelectionModel::Rows);
			n++;
		}
	return n;
}

QJsonArray SortingDialog::RowsForTest() const
{
	QJsonArray a;
	for (int r{ 0 }; r < m_table->rowCount(); r++)
		a.append(QJsonObject{ { "name", m_table->item(r, ColName)->text() }, { "destination", m_table->item(r, ColDest)->text() },
			{ "reason", m_table->item(r, ColReason)->text() }, { "checked", m_table->item(r, ColCheck)->checkState() == Qt::Checked } });
	return a;
}

QString SortingDialog::StatusText() const
{
	return m_scanned->text() + "\n" + m_status->text() + "\n" + m_plan->text();
}
#endif

void SortingDialog::SetStatus(const QString& text)
{
	m_status->setText(text);
}

void SortingDialog::SetItems(const QJsonObject& payload)
{
	m_filling = true;
	m_table->setRowCount(0);
	const QJsonArray items{ payload.value("items").toArray() };
	m_table->setRowCount((int)items.size());
	for (int r{ 0 }; r < items.size(); r++)
	{
		const QJsonObject o{ items[r].toObject() };
		const QString dest{ o.value("destination").toString() };
		auto* check{ new QTableWidgetItem };
		check->setFlags(Qt::ItemIsEnabled | Qt::ItemIsUserCheckable | Qt::ItemIsSelectable);
		check->setCheckState(dest.isEmpty() ? Qt::Unchecked : Qt::Checked);
		auto* name{ new QTableWidgetItem(o.value("name").toString()) };
		name->setData(RolePath, o.value("path").toString());
		name->setData(RoleYear, o.value("modified").toString().left(4));
		if (o.value("is_folder").toBool()) name->setText("📁 " + o.value("name").toString());
		name->setToolTip(o.value("is_folder").toBool() ? o.value("path").toString() + "\n" + o.value("modified").toString()
			: o.value("path").toString() + QString("\n%1 · %2 KB").arg(o.value("modified").toString()).arg(o.value("size_bytes").toInteger() / 1024));
		name->setFlags(name->flags() & ~Qt::ItemIsEditable);
		auto* folder{ new QTableWidgetItem(QDir(o.value("folder").toString()).dirName()) };
		folder->setToolTip(o.value("folder").toString());
		folder->setFlags(folder->flags() & ~Qt::ItemIsEditable);
		auto* destItem{ new QTableWidgetItem(dest) };
		destItem->setToolTip(dest);
		auto* reason{ new QTableWidgetItem(o.value("reason").toString()) };
		reason->setFlags(reason->flags() & ~Qt::ItemIsEditable);
		m_table->setItem(r, ColCheck, check);
		m_table->setItem(r, ColName, name);
		m_table->setItem(r, ColFolder, folder);
		m_table->setItem(r, ColDest, destItem);
		m_table->setItem(r, ColReason, reason);
	}
	m_filling = false;
	const int total{ payload.value("total").toInt() };
	for (QToolButton* b : m_dashButtons)
		if (b->property("dashKey").toString() == "inbox" && !(Folders().isEmpty() && !IsWholePc() && !IncludeSubfolders()))
		{
			b->setText(I18n::T("📥 受信箱を表示"));
			b->setToolTip(I18n::T("一覧を受信箱フォルダに戻します"));
		}
		else if (b->property("dashKey").toString() == "inbox")
		{
			b->setText(QString(I18n::T("📥 受信箱 %1 件（提案 %2）")).arg(total).arg(payload.value("suggested").toInt()));
			b->setToolTip(I18n::T("受信箱フォルダ直下の未整理ファイル（下の一覧）"));
		}
	QStringList scanned;
	for (const QJsonValue& f : payload.value("folders").toArray()) scanned << f.toString();
	m_scanned->setText(scanned.isEmpty() ? I18n::T("対象フォルダ: （なし — フォルダが見つからないか、プライベートフォルダです）")
		: I18n::T("対象フォルダ: ") + scanned.join("  ·  "));
	QString status{ items.isEmpty() ? QString(I18n::T("このフォルダに未整理のファイルはありません。"))
		: QString(I18n::T("%1 件中 %2 件に移動先の提案があります%3。")).arg(total).arg(payload.value("suggested").toInt())
			.arg(payload.value("truncated").toBool() ? QString(I18n::T("（先頭 %1 件を表示）")).arg(items.size()) : QString()) };
	if (const int cloud{ payload.value("skipped_cloud_only").toInt() }; cloud > 0)
		status += " " + QString(I18n::T("オンライン専用のファイル %1 件は表示していません（移動するとダウンロードされるため）。")).arg(cloud);
	if (const int locked{ payload.value("unreadable_folders").toInt() }; locked > 0)
		status += " " + QString(I18n::T("⚠ 開けなかったフォルダ: %1 件")).arg(locked);
	SetStatus(status);
	UpdateCount();
}

void SortingDialog::SetDestinationForSelected()
{
	const QList<int> rows{ SelectedRows(m_table) };
	if (rows.isEmpty())
	{
		SetStatus(I18n::T("先に行を選択してください（Ctrl / Shift で複数選択）。"));
		return;
	}
	const QTableWidgetItem* first{ m_table->item(rows.first(), ColDest) };
	QString start{ first ? first->text().trimmed() : QString() };
	if (start.isEmpty() || !QDir(start).exists()) start = !m_lastDir.isEmpty() ? m_lastDir : DocumentsDir();
	const QString dir{ QFileDialog::getExistingDirectory(this, I18n::T("移動先フォルダを選択"), start) };
	if (dir.isEmpty()) return;
	m_lastDir = dir;
	SetDestinationRows(rows, dir);
}

void SortingDialog::SetPipelineDestinationForSelected()
{
	const QList<int> rows{ SelectedRows(m_pipeTable) };
	if (rows.isEmpty())
	{
		m_pipeStatus->setText(I18n::T("先に行を選択してください（Ctrl / Shift で複数選択）。"));
		return;
	}
	const QTableWidgetItem* first{ m_pipeTable->item(rows.first(), PColDest) };
	QString start{ first ? first->text().trimmed() : QString() };
	if (start.isEmpty() || !QDir(start).exists()) start = !m_lastDir.isEmpty() ? m_lastDir : DocumentsDir();
	const QString dir{ QFileDialog::getExistingDirectory(this, I18n::T("保存先フォルダを選択"), start) };
	if (dir.isEmpty()) return;
	m_lastDir = dir;
	SetPipelineDestinationRows(rows, dir);
}

void SortingDialog::UpdateCount()
{
	int n{ 0 };
	for (int r{ 0 }; r < m_table->rowCount(); r++)
		if (m_table->item(r, ColCheck) && m_table->item(r, ColCheck)->checkState() == Qt::Checked
			&& !m_table->item(r, ColDest)->text().trimmed().isEmpty())
			n++;
	m_plan->setText(QString(I18n::T("計画を作成（%1 件）")).arg(n));
	m_plan->setEnabled(n > 0);
}

void SortingDialog::UpdatePipelineCount()
{
	int n{ 0 };
	for (int r{ 0 }; r < m_pipeTable->rowCount(); r++)
		if (m_pipeTable->item(r, PColCheck) && m_pipeTable->item(r, PColCheck)->checkState() == Qt::Checked
			&& !m_pipeTable->item(r, PColDest)->text().trimmed().isEmpty())
			n++;
	m_pipePlan->setText(QString(I18n::T("計画を作成（%1 件）")).arg(n));
	m_pipePlan->setEnabled(n > 0);
}
