#include "SettingsDialog.h"
#include "I18n.h"
#include "AppConfig.h"
#include "LlmClient.h"
#include "Theme.h"
#include "NewFiles.h"
#include "PathInside.h"
#include "QuickOpen.h"
#include "UserName.h"
#include "AiSetup.h"
#include <QProgressBar>

#include <QApplication>
#include <QDialogButtonBox>
#include <QDir>
#include <QFileDialog>
#include <QFile>
#include <QFileInfo>
#include <QFontDatabase>
#include <QFormLayout>
#include <QGroupBox>
#include <QHBoxLayout>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QLabel>
#include <QLineEdit>
#include <QListWidget>
#include <QSaveFile>
#include <QPlainTextEdit>
#include <QCheckBox>
#include <QKeySequenceEdit>
#include <QComboBox>
#include <QMessageBox>
#include <QProcess>
#include <QPushButton>
#include <QScrollArea>
#include <QScrollBar>
#include <QSettings>
#include <QTimer>
#include <QVBoxLayout>

SettingsDialog::SettingsDialog(QWidget* parent) : QDialog(parent)
{
	setWindowTitle(I18n::T("設定"));
	resize(720, 600);
	Theme::ApplyDarkTitleBar(this);
	QSettings s;
	auto* outerLayout{ new QVBoxLayout(this) };
	outerLayout->setContentsMargins(14, 12, 14, 12);
	outerLayout->setSpacing(10);

	auto* scroll{ new QScrollArea };
	scroll->setWidgetResizable(true);
	scroll->setFrameShape(QFrame::NoFrame);
	scroll->verticalScrollBar()->setSingleStep(24);
	auto* content{ new QWidget };
	auto* layout{ new QVBoxLayout(content) };
	layout->setContentsMargins(4, 2, 8, 4);
	layout->setSpacing(12);

	// ---- あなたについて: the name the start page and the AI use
	{
		auto* youBox{ new QGroupBox(I18n::T("あなたについて")) };
		auto* youForm{ new QFormLayout(youBox) };
		m_userName = new QLineEdit(UserName::Get());
		m_userName->setMaxLength(UserName::MaxLength);
		m_userName->setPlaceholderText(I18n::T("Skippy にどう呼ばれたいですか？"));
		youForm->addRow(I18n::T("名前・ニックネーム"), m_userName);
		auto* youNote{ new QLabel(I18n::T("画面のあいさつに使い、質問と一緒に選択中の AI にも伝えます。空欄なら使いません。")) };
		youNote->setWordWrap(true);
		youForm->addRow("", youNote);
		layout->addWidget(youBox);
	}

	// ---- クイックオープン: the shortcut that works everywhere in Windows
	{
		auto* quickBox{ new QGroupBox(I18n::T("クイックオープン")) };
		auto* quickForm{ new QFormLayout(quickBox) };
		m_quickOn = new QCheckBox(I18n::T("どのアプリを使っていても、ショートカットで Skippy を開く"));
		m_quickOn->setChecked(QuickOpen::On());
		quickForm->addRow(m_quickOn);
		m_quickKey = new QKeySequenceEdit(QuickOpen::Key());
		m_quickKey->setMaximumSequenceLength(1);
		m_quickKey->setMaximumWidth(220);
		m_quickKey->setEnabled(m_quickOn->isChecked());
		connect(m_quickOn, &QCheckBox::toggled, m_quickKey, &QWidget::setEnabled);
		quickForm->addRow(I18n::T("ショートカット"), m_quickKey);
		m_keepRunning = new QCheckBox(I18n::T("× で閉じても終了せず、タスクバー右端のアイコンで待つ"));
		m_keepRunning->setChecked(QuickOpen::KeepRunning());
		quickForm->addRow(m_keepRunning);
		auto* quickNote{ new QLabel(I18n::T("ショートカットは Skippy が動いている間だけ使えます。もう一度押すと隠れます。")) };
		quickNote->setWordWrap(true);
		quickForm->addRow(quickNote);
		layout->addWidget(quickBox);
	}

	// ---- 新しいファイルのお知らせ (NewFiles.h)
	{
		auto* newBox{ new QGroupBox(I18n::T("新しいファイルのお知らせ")) };
		auto* newForm{ new QFormLayout(newBox) };
		m_newFileAlerts = new QCheckBox(I18n::T("受信箱フォルダに新しいファイルが来たら知らせる"));
		m_newFileAlerts->setChecked(NewFiles::On());
		newForm->addRow(m_newFileAlerts);
		auto* newNote{ new QLabel(I18n::T("受信箱フォルダ（はじめはデスクトップとダウンロード）は、下の「整理プロファイル」で変更できます。ファイルは、計画を確認して実行するまで動きません。")) };
		newNote->setWordWrap(true);
		newForm->addRow(newNote);
		layout->addWidget(newBox);
	}

	// ---- フォント・表示 / Font & Display (applies live on Save)
	{
		const Theme::FontSettings curFont{ Theme::ReadFontSettings(false) };
		auto* fontBox{ new QGroupBox(I18n::Label(I18n::T("フォント・表示 / Font & Display"))) };
		auto* fontForm{ new QFormLayout(fontBox) };
		fontForm->setVerticalSpacing(8);

		m_fontFamily = new QComboBox;
		m_fontFamily->setMaxVisibleItems(16);
		const QStringList allFams{ QFontDatabase::families() };
		QStringList added;
		const QStringList curated{
			QStringLiteral("BIZ UDPGothic"),
			QStringLiteral("BIZ UDPゴシック"),
			QStringLiteral("Meiryo UI"),
			QStringLiteral("Yu Gothic UI"),
			QStringLiteral("Noto Sans JP"),
			QStringLiteral("Segoe UI Variable Text"),
			QStringLiteral("Segoe UI"),
			QStringLiteral("Source Sans Pro"),
			QStringLiteral("BIZ UDP明朝 Medium"),
			QStringLiteral("Cascadia Code")
		};
		for (const QString& cf : curated)
		{
			if (allFams.contains(cf, Qt::CaseInsensitive) && !added.contains(cf, Qt::CaseInsensitive))
			{
				const bool isDef{ cf.compare(Theme::DefaultFontFamily(), Qt::CaseInsensitive) == 0 };
				m_fontFamily->addItem(isDef ? cf + I18n::T("（推奨）") : cf, cf);
				added << cf;
			}
		}
		bool sepAdded{ false };
		for (const QString& fam : allFams)
		{
			if (fam.startsWith('@') || added.contains(fam, Qt::CaseInsensitive)) continue;
			if (!sepAdded && !added.isEmpty()) { m_fontFamily->insertSeparator(m_fontFamily->count()); sepAdded = true; }
			m_fontFamily->addItem(fam, fam);
		}
		int famIdx{ m_fontFamily->findData(curFont.family, Qt::UserRole, Qt::MatchFixedString) };
		if (famIdx < 0) famIdx = 0;
		m_fontFamily->setCurrentIndex(famIdx);

		m_fontSize = new QComboBox;
		for (double sz : { 9.0, 9.5, 10.0, 10.5, 11.0, 11.5, 12.0, 13.0, 14.0 })
			m_fontSize->addItem(QString::number(sz, 'f', sz == int(sz) ? 0 : 1) + " pt", sz);
		int bestSzIdx{ 3 };
		double bestDiff{ 99.0 };
		for (int i{ 0 }; i < m_fontSize->count(); i++)
		{
			const double diff{ std::abs(m_fontSize->itemData(i).toDouble() - curFont.sizePt) };
			if (diff < bestDiff) { bestDiff = diff; bestSzIdx = i; }
		}
		m_fontSize->setCurrentIndex(bestSzIdx);

		m_fontWeight = new QComboBox;
		m_fontWeight->addItem(I18n::T("標準 (Regular)"), 400);
		m_fontWeight->addItem(I18n::T("やや太め (Medium)"), 500);
		m_fontWeight->addItem(I18n::T("太め (SemiBold)"), 600);
		int wtIdx{ m_fontWeight->findData(curFont.weight) };
		m_fontWeight->setCurrentIndex(wtIdx >= 0 ? wtIdx : 0);

		auto* resetFontBtn{ new QPushButton(I18n::T("既定に戻す")) };
		resetFontBtn->setAutoDefault(false);
		resetFontBtn->setCursor(Qt::PointingHandCursor);

		auto* sizeWeightRow{ new QHBoxLayout };
		sizeWeightRow->setSpacing(8);
		sizeWeightRow->addWidget(m_fontSize);
		sizeWeightRow->addWidget(m_fontWeight, 1);
		sizeWeightRow->addWidget(resetFontBtn);

		m_fontPreview = new QLabel;
		m_fontPreview->setObjectName("fontPreview");
		m_fontPreview->setWordWrap(true);

		auto updatePreview = [this]
			{
				Theme::FontSettings pf;
				pf.family = m_fontFamily->currentData().toString();
				pf.sizePt = m_fontSize->currentData().toDouble();
				pf.weight = m_fontWeight->currentData().toInt();
				const QString fCss{ Theme::CssFontFamilyList(pf.family) };
				const QString titlePt{ QString::number(pf.sizePt + 1.5, 'f', 1) };
				const QString bodyPt{ QString::number(pf.sizePt, 'f', 1) };
				m_fontPreview->setText(QString(
					"<div style=\"font-family:%1; font-size:%2pt; font-weight:700; color:#e8eef6; margin-bottom:4px;\">"
					"ファイル・プロジェクト整理  /  Project &amp; File Manager"
					"</div>"
					"<div style=\"font-family:%1; font-size:%3pt; font-weight:%4; color:#cbd5e1;\">"
					"このPC内のファイルを検索し、確認付きで安全に整理します。<br>"
					"Search, filter, and safely organize files with approval (0123456789)."
					"</div>")
					.arg(fCss, titlePt, bodyPt).arg(pf.weight));
			};
		connect(m_fontFamily, &QComboBox::currentIndexChanged, this, updatePreview);
		connect(m_fontSize, &QComboBox::currentIndexChanged, this, updatePreview);
		connect(m_fontWeight, &QComboBox::currentIndexChanged, this, updatePreview);
		connect(resetFontBtn, &QPushButton::clicked, this, [this]
			{
				int di{ m_fontFamily->findData(Theme::DefaultFontFamily(), Qt::UserRole, Qt::MatchFixedString) };
				if (di >= 0) m_fontFamily->setCurrentIndex(di);
				int si{ m_fontSize->findData(10.5) };
				if (si >= 0) m_fontSize->setCurrentIndex(si);
				m_fontWeight->setCurrentIndex(0);
			});
		updatePreview();

		fontForm->addRow(I18n::T("フォント"), m_fontFamily);
		fontForm->addRow(I18n::T("サイズ・太さ"), sizeWeightRow);
		fontForm->addRow(I18n::T("プレビュー"), m_fontPreview);
		layout->addWidget(fontBox);
	}

	// ---- 言語 / Language (U14): applied after a restart
	{
		auto* langBox{ new QGroupBox(I18n::T("言語 / Language")) };
		auto* langForm{ new QFormLayout(langBox) };
		m_language = new QComboBox;
		m_language->addItem(I18n::T("日本語"), "ja");
		m_language->addItem("English", "en");
		m_language->setCurrentIndex(QSettings().value("uiLanguage").toString() == "en" ? 1 : 0);
		langForm->addRow(I18n::T("表示言語 / UI language"), m_language);
		auto* langNote{ new QLabel(I18n::T("再起動後に反映されます。フォルダ名・整理先のパスは変わりません。 / Takes effect after a restart. Folder names and destination paths do not change.")) };
		langNote->setWordWrap(true);
		langForm->addRow("", langNote);
		layout->addWidget(langBox);
	}

	// ---- このPC ローカルファイル管理 (LocalFiles.Mcp)
	auto* localBox{ new QGroupBox(I18n::T("このPC ファイル管理（LocalFiles.Mcp サーバー）")) };
	auto* localForm{ new QFormLayout(localBox) };
	localForm->setVerticalSpacing(8);

	m_localMcp = new QLineEdit(s.value("localMcpPath").toString());
	QString detectedLocal{ AppConfig::FindLocalMcpExe() };
	m_localMcp->setPlaceholderText(detectedLocal.isEmpty()
		? QString(I18n::T("自動検出: LocalFiles.Mcp.exe"))
		: detectedLocal + I18n::T("  （自動検出）"));
	auto* browseLocalMcp{ new QPushButton(I18n::T("参照…")) };
	browseLocalMcp->setAutoDefault(false);
	connect(browseLocalMcp, &QPushButton::clicked, this, [this]
		{
			QString f{ QFileDialog::getOpenFileName(this, I18n::T("LocalFiles.Mcp.exe を選択"), m_localMcp->text(), I18n::T("実行ファイル (*.exe);;すべて (*.*)")) };
			if (!f.isEmpty()) { m_localMcp->setText(f); RefreshLocalMcpState(); }
		});
	connect(m_localMcp, &QLineEdit::textChanged, this, [this] { RefreshLocalMcpState(); });
	auto* localMcpRow{ new QHBoxLayout };
	localMcpRow->addWidget(m_localMcp, 1);
	localMcpRow->addWidget(browseLocalMcp);
	localForm->addRow(I18n::T("ローカル MCP 実行ファイル"), localMcpRow);

	m_localMcpState = new QLabel;
	m_localMcpState->setWordWrap(true);
	localForm->addRow(I18n::T("状態"), m_localMcpState);

	auto* rebuildBtn{ new QPushButton(I18n::T("↻  本文インデックスを再構築 (Rebuild)")) };
	rebuildBtn->setAutoDefault(false);
	rebuildBtn->setToolTip(I18n::T("local_content.db を初期化して PDF / Office 文書の本文インデックスを最初から作り直します。"));
	connect(rebuildBtn, &QPushButton::clicked, this, [this]
		{
			if (QMessageBox::question(this, I18n::T("本文インデックス再構築"),
				I18n::T("ローカル PC の本文インデックス (local_content.db) を全削除して再構築しますか？\n（元のファイルには一切影響しません）")) == QMessageBox::Yes)
			{
				emit RebuildLocalContentRequested();
				QMessageBox::information(this, I18n::T("再構築開始"), I18n::T("バックグラウンドで本文インデックスの再構築を開始しました。ヘッダーのステータス表示で進捗を確認できます。"));
			}
		});

	auto* regStartupBtn{ new QPushButton(I18n::T("ログオン自動更新を登録")) };
	regStartupBtn->setAutoDefault(false);
	regStartupBtn->setToolTip(I18n::T("PC ログオン 45 秒後にバックグラウンドで差分更新するタスクを登録します（バッテリ駆動時は本文抽出を一時停止）。"));
	connect(regStartupBtn, &QPushButton::clicked, this, [this, regStartupBtn]
		{
			RunStartupTool(regStartupBtn, "--register-startup", I18n::T("自動更新登録"), I18n::T("PC ログオン時の自動インデックス更新を登録しました。"),
				I18n::T("自動更新の登録に失敗しました（権限またはポリシーを確認してください）。"));
		});

	auto* unregStartupBtn{ new QPushButton(I18n::T("登録解除")) };
	unregStartupBtn->setAutoDefault(false);
	connect(unregStartupBtn, &QPushButton::clicked, this, [this, unregStartupBtn]
		{
			RunStartupTool(unregStartupBtn, "--unregister-startup", I18n::T("登録解除"), I18n::T("PC ログオン時の自動インデックス更新を解除しました。"),
				I18n::T("自動更新の登録を解除できませんでした（権限またはポリシーを確認してください）。"));
		});

	auto* localActions{ new QHBoxLayout };
	localActions->addWidget(rebuildBtn);
	localActions->addWidget(regStartupBtn);
	localActions->addWidget(unregStartupBtn);
	localActions->addStretch(1);
	localForm->addRow(I18n::T("メンテナンス"), localActions);

	// BUG-17: 非公開フォルダ (privatePaths) — files inside are never sent to the AI and never moved by it.
	m_privateList = new QListWidget;
	m_privateList->setMaximumHeight(90);
	{
		QString perr;
		m_privateList->addItems(ReadPrivatePaths(&perr));
		if (!perr.isEmpty()) m_privateList->setToolTip(perr);
	}
	auto* addPrivBtn{ new QPushButton(I18n::T("＋ 追加…")) };
	auto* delPrivBtn{ new QPushButton(I18n::T("－ 削除")) };
	auto savePrivate = [this]
		{
			QStringList paths;
			for (int i{ 0 }; i < m_privateList->count(); i++) paths << m_privateList->item(i)->text();
			QString err;
			if (!WritePrivatePaths(paths, &err)) { QMessageBox::warning(this, I18n::T("非公開フォルダ"), err); return false; }
			m_privateChanged = true;
			return true;
		};
	connect(addPrivBtn, &QPushButton::clicked, this, [this, savePrivate]
		{
			const QString d{ QFileDialog::getExistingDirectory(this, I18n::T("非公開にするフォルダを選択")) };
			if (d.isEmpty()) return;
			const QString native{ QDir::toNativeSeparators(QDir::cleanPath(d)) };
			if (!m_privateList->findItems(native, Qt::MatchFixedString).isEmpty()) return;
			m_privateList->addItem(native);
			if (!savePrivate()) delete m_privateList->takeItem(m_privateList->count() - 1);
		});
	connect(delPrivBtn, &QPushButton::clicked, this, [this, savePrivate]
		{
			auto* it{ m_privateList->currentItem() };
			if (!it) return;
			const QString text{ it->text() };
			const int row{ m_privateList->row(it) };
			delete m_privateList->takeItem(row);
			if (!savePrivate()) m_privateList->insertItem(row, text);
		});
	auto* privBtns{ new QVBoxLayout };
	privBtns->addWidget(addPrivBtn);
	privBtns->addWidget(delPrivBtn);
	privBtns->addStretch(1);
	auto* privRow{ new QHBoxLayout };
	privRow->addWidget(m_privateList, 1);
	privRow->addLayout(privBtns);
	localForm->addRow(I18n::T("非公開フォルダ"), privRow);
	auto* privNote{ new QLabel(I18n::T("給与明細・個人書類などのフォルダを追加してください。中のファイルは AI に送られず、AI の計画で移動・名前変更されません（ローカル MCP の次回起動から有効）。")) };
	privNote->setWordWrap(true);
	privNote->setStyleSheet("color: gray;");
	localForm->addRow("", privNote);
	layout->addWidget(localBox);

	// ---- U1: 整理プロファイル (organization_profile.json)
	auto* profBox{ new QGroupBox(I18n::T("整理プロファイル（AI が整理するときの決まり）")) };
	auto* profForm{ new QFormLayout(profBox) };
	auto mkEdit = [](int h) { auto* e{ new QPlainTextEdit }; e->setMaximumHeight(h); e->setLineWrapMode(QPlainTextEdit::NoWrap); return e; };
	m_profInbox = mkEdit(60);
	m_profDest = mkEdit(130);
	m_profNever = mkEdit(90);
	m_profLang = new QLineEdit;
	m_profCloud = new QComboBox;
	m_profCloud->addItem(I18n::T("スキップする（ダウンロードしない）"), "skip");
	m_profCloud->addItem(I18n::T("ダウンロードして処理する"), "download");
	m_profBackup = new QComboBox;
	m_profBackup->addItem(I18n::T("その場に残す"), "keep");
	m_profBackup->addItem(I18n::T("Archive に移す"), "archive");
	m_profDup = new QComboBox;
	m_profDup->addItem(I18n::T("毎回確認する"), "ask");
	m_profDup->addItem(I18n::T("新しい方を残す"), "keep_newest");
	m_profDup->addItem(I18n::T("すべて残す"), "keep_all");
	{
		QString perr;
		const QJsonObject p{ ReadOrganizationProfile(&perr) };
		m_profLoaded = !p.isEmpty();
		auto lines = [](const QJsonArray& a) { QStringList l; for (const auto& v : a) l << v.toString(); return l.join("\n"); };
		m_profInbox->setPlainText(lines(p.value("inboxFolders").toArray()));
		m_profNever->setPlainText(lines(p.value("neverOrganize").toArray()));
		QStringList dl;
		for (const auto& v : p.value("destinations").toArray())
		{
			const QJsonObject d{ v.toObject() };
			dl << QString("%1 | %2 | %3").arg(d.value("name").toString(), d.value("pattern").toString(), d.value("description").toString());
		}
		m_profDest->setPlainText(dl.join("\n"));
		QStringList ll;
		const QJsonObject lf{ p.value("languageFolders").toObject() };
		for (auto it{ lf.begin() }; it != lf.end(); ++it) ll << it.key() + "=" + it.value().toString();
		m_profLang->setText(ll.join(", "));
		auto pick = [](QComboBox* c, const QString& v) { const int i{ c->findData(v) }; if (i >= 0) c->setCurrentIndex(i); };
		pick(m_profCloud, p.value("cloudOnlyPolicy").toString("skip"));
		pick(m_profBackup, p.value("backupFolderPolicy").toString("keep"));
		pick(m_profDup, p.value("duplicatePolicy").toString("ask"));
		if (!m_profLoaded)
		{
			profBox->setEnabled(false);
			profBox->setToolTip(perr.isEmpty() ? QString(I18n::T("ローカル MCP を一度起動すると既定のプロファイルが作られます。")) : perr);
		}
	}
	profForm->addRow(I18n::T("受信箱フォルダ"), m_profInbox);
	profForm->addRow(I18n::T("整理先"), m_profDest);
	profForm->addRow(I18n::T("言語フォルダ"), m_profLang);
	profForm->addRow(I18n::T("整理しないフォルダ"), m_profNever);
	profForm->addRow(I18n::T("クラウド専用ファイル"), m_profCloud);
	profForm->addRow(I18n::T("*_backup_* フォルダ"), m_profBackup);
	profForm->addRow(I18n::T("重複ファイル"), m_profDup);
	auto* profNote{ new QLabel(
		I18n::T("1 行に 1 件。整理先は「名前 | パターン | 説明」で、{language}（言語フォルダ）・{year} が使えます。"
		"言語フォルダは「python=Python, csharp=CSharp」の形式です。整理しないフォルダは検索できますが、移動元・移動先・名前変更の対象になりません。"
		"プロファイルにない新しいフォルダを作る計画には警告が出ます。")) };
	profNote->setWordWrap(true);
	profNote->setStyleSheet("color: gray;");
	profForm->addRow("", profNote);
	layout->addWidget(profBox);

	// ---- ローカル LLM (llama.cpp)
	auto* llamaBox{ new QGroupBox(I18n::T("ローカル LLM（llama.cpp — 外部送信なし）")) };
	auto* llamaForm{ new QFormLayout(llamaBox) };
	llamaForm->setVerticalSpacing(8);

	m_llamaExe = new QLineEdit(s.value("llamaServerExe").toString());
	m_llamaExe->setPlaceholderText(LlmClient::LlamaServerExe().isEmpty() ? QString(I18n::T("llama-server.exe のパス")) : I18n::T("自動検出: ") + LlmClient::LlamaServerExe());
	auto* exeBtn{ new QPushButton(I18n::T("参照…")) };
	exeBtn->setAutoDefault(false);
	connect(exeBtn, &QPushButton::clicked, this, [this]
		{
			const QString f{ QFileDialog::getOpenFileName(this, I18n::T("llama-server.exe を選択"), m_llamaExe->text(), I18n::T("llama-server (llama-server.exe);;実行ファイル (*.exe)")) };
			if (!f.isEmpty()) { m_llamaExe->setText(QDir::toNativeSeparators(f)); RefreshLlamaState(); }
		});
	auto* exeRow{ new QHBoxLayout };
	exeRow->addWidget(m_llamaExe, 1);
	exeRow->addWidget(exeBtn);
	llamaForm->addRow("llama-server", exeRow);

	m_llamaDir = new QLineEdit(QDir::toNativeSeparators(LlmClient::LlamaModelDir()));
	auto* dirBtn{ new QPushButton(I18n::T("参照…")) };
	dirBtn->setAutoDefault(false);
	connect(dirBtn, &QPushButton::clicked, this, [this]
		{
			const QString d{ QFileDialog::getExistingDirectory(this, I18n::T("モデルフォルダ（.gguf）を選択"), m_llamaDir->text()) };
			if (!d.isEmpty()) { m_llamaDir->setText(QDir::toNativeSeparators(d)); RefreshLlamaState(); }
		});
	auto* dirRow{ new QHBoxLayout };
	dirRow->addWidget(m_llamaDir, 1);
	dirRow->addWidget(dirBtn);
	llamaForm->addRow(I18n::T("モデルフォルダ"), dirRow);

	m_llamaNumCtx = new QLineEdit(QString::number(LlmClient::LlamaNumCtx()));
	m_llamaNumCtx->setPlaceholderText(I18n::T("12288（推奨: 8192〜16384）"));
	m_llamaNumCtx->setToolTip(I18n::T("コンテキスト長。GPU に収まらない分は自動で CPU に回します（--fit）。"));
	llamaForm->addRow(I18n::T("コンテキスト長"), m_llamaNumCtx);

	m_llamaIdle = new QLineEdit(QString::number(LlmClient::LlamaIdleSeconds()));
	m_llamaIdle->setPlaceholderText("120");
	m_llamaIdle->setToolTip(I18n::T("使われていない状態がこの秒数続くとモデルを VRAM から解放します（10〜86400 秒）。\n"
		"会話は失われません。次のメッセージでモデルを再読み込みします。変更は次にモデルを読み込むときから有効です。"));
	llamaForm->addRow(I18n::T("アイドル解放（秒）"), m_llamaIdle);

	m_llamaState = new QLabel;
	m_llamaState->setWordWrap(true);
	llamaForm->addRow(I18n::T("状態"), m_llamaState);

	// Optional install: the engine, then one model sized for this PC (the user may pick another).
	llamaForm->addRow(I18n::T("エンジン"), MakeSetupRow(m_llamaSetup, I18n::T("llama-server をインストール"),
		[] { AiSetup::Instance().InstallLlamaServer(); }));
	{
		const AiSetup::PcInfo pc{ AiSetup::DetectPc() };
		const QString suggested{ AiSetup::SuggestedModelKey(pc) };
		m_modelPick = new QComboBox;
		for (const AiSetup::ModelChoice& m : AiSetup::Models())
			m_modelPick->addItem(m.label + (m.key == suggested ? QString(I18n::T("（この PC におすすめ）")) : QString()), m.key);
		m_modelPick->setCurrentIndex(std::max(0, m_modelPick->findData(suggested)));
		auto* pcNote{ new QLabel(AiSetup::PcSummary(pc)) };
		pcNote->setObjectName("nasCardHint");
		llamaForm->addRow(I18n::T("モデル"), m_modelPick);
		llamaForm->addRow("", pcNote);
		llamaForm->addRow("", MakeSetupRow(m_modelSetup, I18n::T("このモデルをダウンロード"),
			[this] { AiSetup::Instance().InstallModel(m_modelPick->currentData().toString()); }));
	}
	connect(m_llamaExe, &QLineEdit::editingFinished, this, [this] { RefreshLlamaState(); });
	connect(m_llamaDir, &QLineEdit::editingFinished, this, [this] { RefreshLlamaState(); });
	layout->addWidget(llamaBox);

	// ---- Google CLI (Antigravity / Gemini)
	auto* googleBox{ new QGroupBox(I18n::T("Google CLI（Antigravity / Gemini）")) };
	auto* googleForm{ new QFormLayout(googleBox) };
	googleForm->setVerticalSpacing(8);

	m_googleCli = new QLineEdit(s.value("googleCli").toString());
	QString foundGoogle{ LlmClient::GoogleCli() };
	m_googleCli->setPlaceholderText(foundGoogle.isEmpty()
		? QString(I18n::T("agy.exe が見つかりません（%LOCALAPPDATA%\\agy\\bin または PATH を自動検出）"))
		: QDir::toNativeSeparators(foundGoogle) + I18n::T("  （自動検出）"));
	auto* browseGoogle{ new QPushButton(I18n::T("参照…")) };
	browseGoogle->setAutoDefault(false);
	connect(browseGoogle, &QPushButton::clicked, this, [this]
		{
			QString f{ QFileDialog::getOpenFileName(this, I18n::T("agy.exe を選択"), m_googleCli->text(), I18n::T("実行ファイル (*.exe);;すべて (*.*)")) };
			if (!f.isEmpty()) { m_googleCli->setText(f); RefreshGoogleStateAsync(); }
		});
	connect(m_googleCli, &QLineEdit::editingFinished, this, [this] { RefreshGoogleStateAsync(); });
	auto* googleRow{ new QHBoxLayout };
	googleRow->addWidget(m_googleCli, 1);
	googleRow->addWidget(browseGoogle);
	googleForm->addRow("Google CLI (agy)", googleRow);

	m_googleState = new QLabel(I18n::T("確認中…"));
	m_googleState->setWordWrap(true);
	m_googleLoginBtn = new QPushButton(I18n::T("Google にサインイン…"));
	m_googleLoginBtn->setAutoDefault(false);
	connect(m_googleLoginBtn, &QPushButton::clicked, this, [this]
		{
			QString exe{ GoogleCliPath() };
			if (exe.isEmpty())
			{
				QMessageBox::warning(this, "Google CLI", I18n::T("agy.exe が見つかりません。上のパスを設定してください。"));
				return;
			}
			AiSetup::Instance().SignIn("google", exe);
			m_googleState->setText(I18n::T("ブラウザでサインインを完了してください…"));
			WatchSignIn("google");
		});
	auto* googleCheckBtn{ new QPushButton(I18n::T("残量・接続確認")) };
	googleCheckBtn->setAutoDefault(false);
	connect(googleCheckBtn, &QPushButton::clicked, this, [this] { RefreshGoogleStateAsync(); });
	auto* googleBtns{ new QHBoxLayout };
	googleBtns->addWidget(m_googleLoginBtn);
	googleBtns->addWidget(googleCheckBtn);
	googleBtns->addWidget(m_googleState, 1);
	googleForm->addRow(I18n::T("Google アカウント"), googleBtns);
	googleForm->addRow(I18n::T("インストール"), MakeSetupRow(m_googleSetup, I18n::T("Antigravity CLI をインストール"),
		[] { AiSetup::Instance().InstallAntigravity(); }));
	layout->addWidget(googleBox);

	// ---- Claude CLI（テスト用）
	auto* claudeBox{ new QGroupBox(I18n::T("Claude Code CLI（高速テスト用）")) };
	auto* claudeForm{ new QFormLayout(claudeBox) };
	claudeForm->setVerticalSpacing(8);

	m_claudeCli = new QLineEdit(s.value("claudeCli").toString());
	QString foundClaude{ LlmClient::ClaudeCli() };
	m_claudeCli->setPlaceholderText(foundClaude.isEmpty()
		? QString(I18n::T("claude.exe が見つかりません（PATH または ~/.local/bin を自動検出）"))
		: QDir::toNativeSeparators(foundClaude) + I18n::T("  （自動検出）"));
	auto* browseClaude{ new QPushButton(I18n::T("参照…")) };
	browseClaude->setAutoDefault(false);
	connect(browseClaude, &QPushButton::clicked, this, [this]
		{
			QString f{ QFileDialog::getOpenFileName(this, I18n::T("claude.exe を選択"), m_claudeCli->text(), I18n::T("実行ファイル (*.exe);;すべて (*.*)")) };
			if (!f.isEmpty()) { m_claudeCli->setText(f); RefreshClaudeStateAsync(); }
		});
	connect(m_claudeCli, &QLineEdit::editingFinished, this, [this] { RefreshClaudeStateAsync(); });
	auto* claudeRow{ new QHBoxLayout };
	claudeRow->addWidget(m_claudeCli, 1);
	claudeRow->addWidget(browseClaude);
	claudeForm->addRow("Claude CLI", claudeRow);

	m_claudeState = new QLabel(I18n::T("確認中…"));
	m_claudeLoginBtn = new QPushButton(I18n::T("Claude にサインイン…"));
	m_claudeLoginBtn->setAutoDefault(false);
	connect(m_claudeLoginBtn, &QPushButton::clicked, this, [this]
		{
			QString exe{ ClaudeCliPath() };
			if (exe.isEmpty())
			{
				QMessageBox::warning(this, I18n::T("Claude サインイン"), I18n::T("claude.exe が見つかりません。上のパスを設定してください。"));
				return;
			}
			AiSetup::Instance().SignIn("claude", exe);
			m_claudeState->setText(I18n::T("ブラウザでサインインを完了してください…"));
			WatchSignIn("claude");
		});
	m_claudeLogoutBtn = new QPushButton(I18n::T("サインアウト"));
	m_claudeLogoutBtn->setAutoDefault(false);
	m_claudeLogoutBtn->setVisible(false);
	connect(m_claudeLogoutBtn, &QPushButton::clicked, this, [this]
		{
			QString exe{ ClaudeCliPath() };
			if (exe.isEmpty()) return;
			if (QMessageBox::question(this, I18n::T("Claude サインアウト"),
				I18n::T("Claude CLI からサインアウトしますか？\n再サインインするまで Claude は利用できなくなります。")) != QMessageBox::Yes)
				return;
			m_claudeLoginBtn->setEnabled(false);
			m_claudeLogoutBtn->setEnabled(false);
			m_claudeState->setText(I18n::T("サインアウト中…"));
			auto* p{ new QProcess(this) };
			p->setProcessEnvironment(LlmClient::CliEnvironment());
			connect(p, &QProcess::finished, this, [this, p]
				{
					p->deleteLater();
					m_claudeLoginBtn->setEnabled(true);
					m_claudeLogoutBtn->setEnabled(true);
					RefreshClaudeStateAsync();
				});
			connect(p, &QProcess::errorOccurred, this, [this, p](QProcess::ProcessError e)
				{
					if (e != QProcess::FailedToStart) return; /* M17: Crashed also emits finished */ p->deleteLater();
					m_claudeLoginBtn->setEnabled(true);
					m_claudeLogoutBtn->setEnabled(true);
					RefreshClaudeStateAsync();
				});
			p->start(exe, { "auth", "logout" });
		});
	auto* claudeBtns{ new QHBoxLayout };
	claudeBtns->addWidget(m_claudeLoginBtn);
	claudeBtns->addWidget(m_claudeLogoutBtn);
	claudeBtns->addWidget(m_claudeState, 1);
	claudeForm->addRow(I18n::T("Claude アカウント"), claudeBtns);
	claudeForm->addRow(I18n::T("インストール"), MakeSetupRow(m_claudeSetup, I18n::T("Claude CLI をインストール"),
		[] { AiSetup::Instance().InstallClaude(); }));

	auto* claudeNote{ new QLabel(I18n::T("※ OAuth セッション切れエラーが出る場合は「再サインイン…」からブラウザでログインし直してください。")) };
	claudeNote->setWordWrap(true);
	claudeNote->setStyleSheet("color: #6b7280; font-size: 8.5pt;");
	claudeForm->addRow("", claudeNote);
	layout->addWidget(claudeBox);

	// ---- RAG バックエンド・ツール
	auto* backendBox{ new QGroupBox(I18n::T("RAG ナレッジベース設定")) };
	auto* paths{ new QFormLayout(backendBox) };
	paths->setVerticalSpacing(8);

	m_backendDir = new QLineEdit(AppConfig::BackendDir());
	auto* browseBackend{ new QPushButton(I18n::T("参照…")) };
	browseBackend->setAutoDefault(false);
	connect(browseBackend, &QPushButton::clicked, this, [this]
		{
			QString d{ QFileDialog::getExistingDirectory(this, I18n::T("バックエンドフォルダを選択"), m_backendDir->text()) };
			if (!d.isEmpty()) m_backendDir->setText(d);
		});
	auto* backendRow{ new QHBoxLayout };
	backendRow->addWidget(m_backendDir, 1);
	backendRow->addWidget(browseBackend);
	paths->addRow(I18n::T("バックエンドフォルダ"), backendRow);

	m_sharedRagDir = new QLineEdit(s.value("sharedRagDir").toString());
	m_sharedRagDir->setPlaceholderText(QDir::toNativeSeparators(AppConfig::BackendDir() + "/rag_db") + I18n::T("  （既定）"));
	m_sharedRagDir->setToolTip(I18n::T("共有 RAG データの保存先フォルダ。空欄の場合は backend/rag_db を使用します。"));
	auto* browseShared{ new QPushButton(I18n::T("参照…")) };
	browseShared->setAutoDefault(false);
	connect(browseShared, &QPushButton::clicked, this, [this]
		{
			QString d{ QFileDialog::getExistingDirectory(this, I18n::T("共有 RAG フォルダを選択"), m_sharedRagDir->text()) };
			if (!d.isEmpty()) m_sharedRagDir->setText(d);
		});
	auto* sharedRow{ new QHBoxLayout };
	sharedRow->addWidget(m_sharedRagDir, 1);
	sharedRow->addWidget(browseShared);
	paths->addRow(I18n::T("共有 RAG フォルダ"), sharedRow);

	m_drawingOcr = new QLineEdit(s.value("drawingOcr").toString());
	m_drawingOcr->setPlaceholderText(I18n::T("任意: スキャン PDF の OCR 用 DrawingOcr.exe"));
	auto* browseOcr{ new QPushButton(I18n::T("参照…")) };
	browseOcr->setAutoDefault(false);
	connect(browseOcr, &QPushButton::clicked, this, [this]
		{
			QString f{ QFileDialog::getOpenFileName(this, I18n::T("DrawingOcr.exe を選択"), m_drawingOcr->text(), I18n::T("実行ファイル (*.exe)")) };
			if (!f.isEmpty()) m_drawingOcr->setText(f);
		});
	auto* ocrRow{ new QHBoxLayout };
	ocrRow->addWidget(m_drawingOcr, 1);
	ocrRow->addWidget(browseOcr);
	paths->addRow(I18n::T("PDF OCR ツール"), ocrRow);
	layout->addWidget(backendBox);

	// Claude / Google sign in through the browser without a terminal; the terminal is only the fallback.
	connect(&AiSetup::Instance(), &AiSetup::SignInFinished, this, [this](const QString& provider, bool ok, const QString& msg)
		{
			if (provider == "claude") RefreshClaudeStateAsync(); else RefreshGoogleStateAsync();
			if (!ok && provider == m_watchFor) m_watch->stop();
			// The first-start window shows its own message. Not isActiveWindow(): the user comes back from the browser.
			if (ok || msg.isEmpty() || QApplication::activeModalWidget() != this) return;
			if (QMessageBox::question(this, I18n::T("サインイン"), msg + "\n\n" + I18n::T("黒い画面（ターミナル）を開いてサインインしますか？")) == QMessageBox::Yes)
				AiSetup::Instance().SignInHelp(provider);
		});

	m_watch = new QTimer(this);
	m_watch->setInterval(3000);
	connect(m_watch, &QTimer::timeout, this, [this]
		{
			// Only the account being signed in to, and not for ever: each check starts a program.
			if ((m_watchFor == "claude" ? m_claudeSignedIn : m_googleSignedIn) || ++m_watchTicks > 200) { m_watch->stop(); return; }
			if (m_watchFor == "claude") RefreshClaudeStateAsync(); else RefreshGoogleStateAsync();
		});

	RefreshGoogleStateAsync();
	RefreshClaudeStateAsync();
	RefreshLocalMcpState();
	RefreshLlamaState();
	SyncSetupRows();   // Install buttons: installed / running state (an install may still run from an earlier visit)

	layout->addStretch(1);
	scroll->setWidget(content);
	outerLayout->addWidget(scroll, 1);

	// These show the path that Skippy found by itself; saving it would keep it even after it has moved.
	for (QLineEdit* e : { m_backendDir, m_llamaDir }) e->setProperty("shown", e->text());

	auto* buttons{ new QDialogButtonBox };
	auto* okBtn{ buttons->addButton(I18n::T("保存"), QDialogButtonBox::AcceptRole) };
	okBtn->setDefault(true);
	buttons->addButton(I18n::T("キャンセル"), QDialogButtonBox::RejectRole);
	connect(buttons, &QDialogButtonBox::accepted, this, [this]
		{
			auto number = [this](QLineEdit* edit, const QString& name, int min, int max, int* value)
				{
					bool ok{ false };
					*value = edit->text().trimmed().toInt(&ok);
					if (edit->text().trimmed().isEmpty()) { *value = 0; return true; }   // empty = the default
					if (ok && *value >= min && *value <= max) return true;
					QMessageBox::warning(this, I18n::T("設定"), QString(I18n::T("「%1」は %2～%3 の数字で入力してください。")).arg(name).arg(min).arg(max));
					edit->setFocus();
					edit->selectAll();
					return false;
				};
			int ctxVal{ 0 }, idleVal{ 0 };
			if (!number(m_llamaNumCtx, I18n::T("コンテキスト長"), 2048, 131072, &ctxVal)) return;
			if (!number(m_llamaIdle, I18n::T("アイドル解放（秒）"), 10, 86400, &idleVal)) return;

			if (m_quickOn->isChecked())
			{
				const QKeySequence key{ m_quickKey->keySequence() };
				const QString wrong{ !QuickOpen::Usable(key) ? I18n::T("Ctrl か Alt と、文字・数字・F キー・スペースのどれかを一緒に押してください（例: Ctrl+Alt+K）。")
					: !QuickOpen::Free(key) ? QString(I18n::T("%1 は別のアプリが使っています。ほかの組み合わせにしてください。")).arg(QuickOpen::KeyText(key)) : QString() };
				// A shortcut that was fine before must not block the other settings when another program has it today.
				if (!wrong.isEmpty() && (key != QuickOpen::Key() || !QuickOpen::On()))
				{
					QMessageBox::warning(this, I18n::T("クイックオープン"), wrong);
					m_quickKey->setFocus();
					return;
				}
			}

			// M17: validate (and save) the organization profile FIRST: a profile error used to leave the other
			// settings already saved and the restart notice already shown, although the dialog stayed open.
			QString profErr;
			if (m_profLoaded && !SaveOrganizationProfile(&profErr))
			{
				QMessageBox::warning(this, I18n::T("整理プロファイル"), profErr);
				return;
			}
			UserName::Set(m_userName->text());
			QuickOpen::Save(m_quickOn->isChecked(), m_quickKey->keySequence(), m_keepRunning->isChecked());
			NewFiles::SetOn(m_newFileAlerts->isChecked());
			QSettings st;
			if (m_fontFamily && m_fontSize && m_fontWeight)
			{
				const Theme::FontSettings prev{ Theme::ReadFontSettings(false) };
				const QString fam{ m_fontFamily->currentData().toString() };
				const double sz{ m_fontSize->currentData().toDouble() };
				const int wt{ m_fontWeight->currentData().toInt() };
				if (!fam.isEmpty()) st.setValue("uiFontFamily", fam);
				st.setValue("uiFontSize", sz);
				st.setValue("uiFontWeight", wt);
				m_fontChanged = (fam != prev.family || std::abs(sz - prev.sizePt) > 0.05 || wt != prev.weight);
			}
			if (m_language)
			{
				const QString lang{ m_language->currentData().toString() };
				if (lang != st.value("uiLanguage", "ja").toString())
					QMessageBox::information(this, I18n::T("言語 / Language"), I18n::T("アプリを再起動すると表示言語が切り替わります。\nRestart the app to switch the language."));
				st.setValue("uiLanguage", lang);
			}
			auto savePath = [&st](const char* key, const QLineEdit* e)
				{
					if (e->text() != e->property("shown").toString()) st.setValue(key, e->text().trimmed());
				};
			savePath("backendDir", m_backendDir);
			st.setValue("sharedRagDir", SharedRagDir());
			st.setValue("drawingOcr", m_drawingOcr->text().trimmed());
			st.setValue("localMcpPath", m_localMcp->text().trimmed());
			st.setValue("googleCli", m_googleCli->text().trimmed());
			st.setValue("claudeCli", m_claudeCli->text().trimmed());
			st.setValue("llamaServerExe", m_llamaExe->text().trimmed());
			savePath("llamaModelDir", m_llamaDir);
			if (ctxVal > 0) st.setValue("llamaNumCtx", ctxVal); else st.remove("llamaNumCtx");
			if (idleVal > 0) st.setValue("llamaIdleSeconds", idleVal); else st.remove("llamaIdleSeconds");
			accept();
		});
	connect(buttons, &QDialogButtonBox::rejected, this, &QDialog::reject);
	outerLayout->addWidget(buttons);
}

SettingsDialog::~SettingsDialog()
{
	// As in ~SetupDialog: no answers of killed checks into a window that is going away.
	for (QProcess* p : findChildren<QProcess*>(Qt::FindDirectChildrenOnly)) p->disconnect(this);
}

void SettingsDialog::WatchSignIn(const QString& provider)
{
	m_watchFor = provider;
	m_watchTicks = 0;
	if (provider == "claude") m_claudeSignedIn = false;   // signing in again: wait for a new answer
	if (provider == "google") m_googleSignedIn = false;
	m_watch->start();
}

// Runs LocalFiles.Startup.exe without blocking the window and reports what really happened.
void SettingsDialog::RunStartupTool(QPushButton* button, const QString& arg, const QString& title, const QString& okText, const QString& failText)
{
	const QString exe{ AppConfig::FindLocalStartupExe() };
	if (exe.isEmpty()) { QMessageBox::warning(this, title, I18n::T("LocalFiles.Startup.exe が見つかりません。")); return; }
	button->setEnabled(false);
	auto* p{ new QProcess(this) };
	auto finish = [this, p, button, title, okText, failText](bool ok)
		{
			p->deleteLater();
			button->setEnabled(true);
			if (ok) QMessageBox::information(this, title, okText);
			else QMessageBox::warning(this, title, failText);
		};
	connect(p, &QProcess::finished, this, [finish](int code, QProcess::ExitStatus st) { finish(st == QProcess::NormalExit && code == 0); });
	connect(p, &QProcess::errorOccurred, this, [finish](QProcess::ProcessError e) { if (e == QProcess::FailedToStart) finish(false); }, Qt::QueuedConnection);
	QTimer::singleShot(30000, p, [p] { p->kill(); });
	p->start(exe, { arg });
}

void SettingsDialog::RefreshGoogleStateAsync()
{
	QString exe{ GoogleCliPath() };
	if (exe.isEmpty())
	{
		m_googleSignedIn = false;
		m_googleState->setText(I18n::T("○ agy.exe が見つかりません"));
		return;
	}
	if (m_googleCheckProc && m_googleCheckProc->state() != QProcess::NotRunning) return;

	m_googleState->setText(I18n::T("確認中…"));
	auto* p{ new QProcess(this) };
	m_googleCheckProc = p;
	QTimer::singleShot(60 * 1000, p, [p] { p->kill(); });
	connect(p, &QProcess::finished, this, [this, p](int code, QProcess::ExitStatus)
		{
			QString out{ QString::fromUtf8(p->readAllStandardOutput()) };
			p->deleteLater();
			m_googleSignedIn = (code == 0 && out.contains("Gemini", Qt::CaseInsensitive));
			if (m_googleSignedIn)
			{
				QStringList quotas;
				for (const QString& line : out.split('\n', Qt::SkipEmptyParts))
				{
					const QStringList cols{ line.trimmed().split('\t') };
					if (cols.size() >= 3 && cols[0].contains("Gemini", Qt::CaseInsensitive))
					{
						QString label{ cols[1].contains("Five Hour", Qt::CaseInsensitive) ? QString(I18n::T("5時間"))
							: cols[1].contains("Weekly", Qt::CaseInsensitive) ? QString(I18n::T("週間")) : cols[1] };
						quotas << (label + " " + cols[2]);
					}
				}
				m_googleState->setText(I18n::T("● サインイン済み")
					+ (quotas.isEmpty() ? QString() : I18n::T("（Gemini 残量: ") + quotas.join(" / ") + I18n::Pick("）", ")")));   // M12
			}
			else
			{
				m_googleState->setText(I18n::T("○ 未サインイン（または接続エラー）"));
			}
		});
	connect(p, &QProcess::errorOccurred, this, [this, p](QProcess::ProcessError e)
		{
			if (e != QProcess::FailedToStart) return; /* M17: Crashed also emits finished */ p->deleteLater();
			m_googleSignedIn = false;
			m_googleState->setText(I18n::T("○ agy.exe を起動できません"));
		});
	p->start(exe, { "usage" });
}

QString SettingsDialog::GoogleCliPath() const
{
	QString p{ m_googleCli->text().trimmed() };
	return !p.isEmpty() && QFileInfo::exists(p) ? p : LlmClient::GoogleCli();
}

void SettingsDialog::RefreshClaudeStateAsync()
{
	QString exe{ ClaudeCliPath() };
	if (exe.isEmpty())
	{
		m_claudeSignedIn = false;
		m_claudeLoginBtn->setText(I18n::T("Claude にサインイン…"));
		m_claudeLogoutBtn->setVisible(false);
		m_claudeState->setText(I18n::T("○ claude.exe が見つかりません"));
		return;
	}
	if (m_claudeCheckProc && m_claudeCheckProc->state() != QProcess::NotRunning) return;

	auto* p{ new QProcess(this) };
	m_claudeCheckProc = p;
	QTimer::singleShot(60 * 1000, p, [p] { p->kill(); });
	p->setProcessEnvironment(LlmClient::CliEnvironment());
	connect(p, &QProcess::finished, this, [this, p]
		{
			QByteArray out{ p->readAllStandardOutput() };
			p->deleteLater();
			int a{ (int)out.indexOf('{') }, b{ (int)out.lastIndexOf('}') };
			QJsonObject o{ a >= 0 && b > a ? QJsonDocument::fromJson(out.mid(a, b - a + 1)).object() : QJsonObject{} };
			m_claudeSignedIn = o.value("loggedIn").toBool();
			QString who{ o.value("email").toString() };
			m_claudeLoginBtn->setText(m_claudeSignedIn ? I18n::T("再サインイン…") : I18n::T("Claude にサインイン…"));
			m_claudeLogoutBtn->setVisible(m_claudeSignedIn);
			m_claudeState->setText(m_claudeSignedIn
				? I18n::T("● サインイン済み") + (who.isEmpty() ? QString() : " (" + who + ")")
				: I18n::T("○ 未サインイン"));
		});
	connect(p, &QProcess::errorOccurred, this, [this, p](QProcess::ProcessError e)
		{
			if (e != QProcess::FailedToStart) return; /* M17: Crashed also emits finished */ p->deleteLater();
			m_claudeSignedIn = false;
			m_claudeLoginBtn->setText(I18n::T("Claude にサインイン…"));
			m_claudeLogoutBtn->setVisible(false);
			m_claudeState->setText(I18n::T("○ 未サインイン"));
		});
	p->start(exe, { "auth", "status", "--json" });
}

QString SettingsDialog::ClaudeCliPath() const
{
	QString p{ m_claudeCli->text().trimmed() };
	return !p.isEmpty() && QFileInfo::exists(p) ? p : LlmClient::ClaudeCli();
}

void SettingsDialog::RefreshLocalMcpState()
{
	QString p{ LocalMcpPath() };
	if (!p.isEmpty() && QFileInfo::exists(p))
		m_localMcpState->setText(I18n::T("● 検出済み: ") + QDir::toNativeSeparators(p));
	else
		m_localMcpState->setText(I18n::T("○ LocalFiles.Mcp.exe が見つかりません（パスを指定してください）"));
}

void SettingsDialog::RefreshLlamaState()
{
	if (!m_llamaState) return;
	const QString exeText{ m_llamaExe->text().trimmed() };
	const QString exe{ exeText.isEmpty() ? LlmClient::LlamaServerExe() : exeText };
	QStringList models;
	for (const QFileInfo& fi : QDir(m_llamaDir->text().trimmed()).entryInfoList({ "*.gguf" }, QDir::Files, QDir::Name))
		if (!fi.fileName().startsWith("mmproj", Qt::CaseInsensitive)) models << fi.completeBaseName();
	if (exe.isEmpty() || !QFileInfo::exists(exe))
		m_llamaState->setText(I18n::T("○ llama-server.exe が見つかりません（https://github.com/ggml-org/llama.cpp/releases の Windows 版を展開してパスを指定）"));
	else if (models.isEmpty())
		m_llamaState->setText(I18n::T("○ モデルフォルダに .gguf ファイルがありません"));
	else
		m_llamaState->setText(I18n::T("● 使用可能 · モデル: ") + models.join(", "));
}

QString SettingsDialog::BackendDir() const { return m_backendDir->text().trimmed(); }
QString SettingsDialog::SharedRagDir() const { return m_sharedRagDir->text().trimmed(); }

QString SettingsDialog::LocalMcpPath() const
{
	QString p{ m_localMcp->text().trimmed() };
	if (!p.isEmpty() && QFileInfo::exists(p)) return p;
	return AppConfig::FindLocalMcpExe();
}

QString SettingsDialog::LocalMcpConfigPath()
{
	// Same file LocalFiles.Mcp reads by default: %LOCALAPPDATA%\LocalFilesMcp\local_mcp_config.json
	return QDir(qEnvironmentVariable("LOCALAPPDATA")).filePath("LocalFilesMcp/local_mcp_config.json");
}

QString SettingsDialog::OrganizationProfilePath()
{
	return QDir(qEnvironmentVariable("LOCALAPPDATA")).filePath("LocalFilesMcp/organization_profile.json");
}

QJsonObject SettingsDialog::ReadOrganizationProfile(QString* error)
{
	QFile f{ OrganizationProfilePath() };
	if (!f.exists()) return {};
	if (!f.open(QIODevice::ReadOnly)) { if (error) *error = I18n::T("整理プロファイルを開けません: ") + f.fileName(); return {}; }
	QJsonParseError pe{};
	const QJsonDocument doc{ QJsonDocument::fromJson(f.readAll(), &pe) };
	if (pe.error != QJsonParseError::NoError || !doc.isObject()) { if (error) *error = I18n::T("整理プロファイルの形式が正しくありません: ") + f.fileName(); return {}; }
	return doc.object();
}

bool SettingsDialog::SaveOrganizationProfile(QString* error)
{
	QString rerr;
	QJsonObject o{ ReadOrganizationProfile(&rerr) };   // keep keys this dialog doesn't know
	if (!rerr.isEmpty()) { *error = rerr + I18n::T("（ファイルを直してから保存してください）"); return false; }
	auto toArray = [](const QString& text)
		{
			QJsonArray a;
			for (const QString& l : text.split('\n'))
				if (!l.trimmed().isEmpty()) a.append(QDir::toNativeSeparators(l.trimmed()));
			return a;
		};
	QJsonArray dests;
	int lineNo{ 0 };
	for (const QString& l : m_profDest->toPlainText().split('\n'))
	{
		lineNo++;
		if (l.trimmed().isEmpty()) continue;
		const QStringList parts{ l.split('|') };
		if (parts.size() < 2 || parts[0].trimmed().isEmpty() || parts[1].trimmed().isEmpty())
		{
			*error = QString(I18n::T("整理先 %1 行目は「名前 | パターン | 説明」の形式で入力してください。")).arg(lineNo);
			return false;
		}
		dests.append(QJsonObject{
			{ "name", parts[0].trimmed() },
			{ "pattern", QDir::toNativeSeparators(parts[1].trimmed()) },
			{ "description", parts.size() > 2 ? parts.mid(2).join("|").trimmed() : QString() } });
	}
	QJsonObject langs;
	for (const QString& rawKv : m_profLang->text().split(',', Qt::SkipEmptyParts))
	{
		// L3: "python=Python, " (trailing comma + space) is fine; a blank key (" =Python") is not.
		const QString kv{ rawKv.trimmed() };
		if (kv.isEmpty()) continue;
		const int eq{ (int)kv.indexOf('=') };
		if (eq <= 0 || kv.left(eq).trimmed().isEmpty() || kv.mid(eq + 1).trimmed().isEmpty())
		{
			*error = I18n::T("言語フォルダは「python=Python, csharp=CSharp」の形式で入力してください: ") + kv.trimmed();
			return false;
		}
		langs.insert(kv.left(eq).trimmed().toLower(), kv.mid(eq + 1).trimmed());
	}
	o.insert("version", 1);
	o.insert("inboxFolders", toArray(m_profInbox->toPlainText()));
	o.insert("destinations", dests);
	o.insert("languageFolders", langs);
	o.insert("neverOrganize", toArray(m_profNever->toPlainText()));
	o.insert("cloudOnlyPolicy", m_profCloud->currentData().toString());
	o.insert("backupFolderPolicy", m_profBackup->currentData().toString());
	o.insert("duplicatePolicy", m_profDup->currentData().toString());
	QSaveFile out{ OrganizationProfilePath() };
	if (!out.open(QIODevice::WriteOnly) || out.write(QJsonDocument(o).toJson(QJsonDocument::Indented)) < 0 || !out.commit())
	{
		*error = I18n::T("整理プロファイルを保存できません: ") + OrganizationProfilePath();
		return false;
	}
	return true;
}

QString SettingsDialog::OrganizationProfilePrompt()
{
	const QJsonObject p{ ReadOrganizationProfile() };
	if (p.isEmpty()) return {};
	// Private folders never reach the LLM, not even by name.
	QString unreadable;
	const QStringList priv{ ReadPrivatePaths(&unreadable) };
	if (!unreadable.isEmpty()) return {};   // which folders are private is not known: none is named
	auto isPrivate = [&priv](const QString& raw) { return PathInside(raw, priv); };
	auto list = [&](const QJsonArray& a)
		{
			QStringList l;
			for (const auto& v : a) if (!isPrivate(v.toString())) l << v.toString();
			return l.isEmpty() ? QString(I18n::Pick("（なし）", "(none)")) : l.join(" / ");
		};
	QStringList dests;
	for (const auto& v : p.value("destinations").toArray())
	{
		const QJsonObject d{ v.toObject() };
		const QString pat{ d.value("pattern").toString() };
		if (isPrivate(pat)) continue; // H6: a private destination is never named to the model
		// same upgrade as the server: the untouched old "libraries" wording sent user manuals into Code\Library.
		QString desc{ d.value("description").toString() };
		if (d.value("name").toString().compare("libraries", Qt::CaseInsensitive) == 0 && desc == QString::fromUtf8("外部ライブラリ・参考資料"))
			desc = I18n::Pick("プログラミング用の外部ライブラリ・SDK・開発資料（一般の PDF・Office 文書・取扱説明書は含めない）",
				"programming libraries, SDKs and developer references only (not general PDFs, Office documents or user manuals)");
		dests << QString("  - %1: %2%3").arg(d.value("name").toString(), d.value("pattern").toString(),
			desc.isEmpty() ? QString() : " (" + desc + ")");
	}
	QStringList langs;
	const QJsonObject lf{ p.value("languageFolders").toObject() };
	for (auto it{ lf.begin() }; it != lf.end(); ++it) if (!isPrivate(it.value().toString())) langs << it.key() + "→" + it.value().toString();
	const bool en{ I18n::English() };
	const QString cloud{ p.value("cloudOnlyPolicy").toString() == "download" ? (en ? "download and process" : "ダウンロードして処理") : (en ? "skip (left out of plans)" : "スキップ（計画から除外）") };
	const QString backup{ p.value("backupFolderPolicy").toString() == "archive" ? (en ? "move to the archive destination" : "Archive 整理先へ移す") : (en ? "do not move (leave in place)" : "移動しない（その場に残す）") };
	const QString dup{ p.value("duplicatePolicy").toString() == "keep_newest" ? (en ? "keep the newest" : "新しい方を残す")
		: p.value("duplicatePolicy").toString() == "keep_all" ? (en ? "keep all" : "すべて残す") : (en ? "ask the user each time" : "毎回ユーザーに確認") };
	// U14: English template when the UI is English. Folder names and patterns are inserted as they are (never translated).
	if (en)
		return QString("\n\n[Organization profile (the user's default sorting rules; never-organize folders must always be respected)]\n"
			"- Priority: folder names and layouts the user gives in this chat (e.g. 'create code and data under Code\\Photo-App') beat the profile. "
			"Plan exactly that layout with plan_organize, one bucket per subfolder, and repeat the layout in one line before planning "
			"(e.g. Code\\Photo-App\\code ← app/ · Code\\Photo-App\\data ← *.zip, images). Do not replace it with profile defaults or argue against it.\n"
			"- If the user names a folder (e.g. 'my Documents are messy' → Documents), look at that folder first, not the inbox.\n"
			"- Inbox folders (to keep tidy): %1\n"
			"- Destinations (use these places and names; never invent a new top-level folder):\n%2\n"
			"- Language folder names for {language}: %3\n"
			"- Never-organize folders (never a source, destination or rename target; searching is fine): %4\n"
			"- Cloud-only files: %5 / *_backup_* folders: %6 / duplicates: %7\n"
			"- Files that match no destination are not moved; ask the user where they go.\n"
			"- libraries is only for programming libraries, SDKs and developer references; user manuals, general PDFs and Office documents never go there.")
			.arg(list(p.value("inboxFolders").toArray()), dests.join("\n"), langs.isEmpty() ? QString("(none)") : langs.join(", "),
				list(p.value("neverOrganize").toArray()), cloud, backup, dup);
	return QString("\n\n【整理プロファイル（ユーザーが決めた整理ルールの既定値。整理しないフォルダは必ず守る）】\n"
		"・優先順位: この会話でユーザーが指定したフォルダ名・構成（例:「Code\\Photo-App に code と data を作る」）はプロファイルより優先する。"
		"その構成どおりに、サブフォルダごとに 1 バケットの plan_organize で計画し、計画前に構成を 1 行で復唱する"
		"（例: Code\\Photo-App\\code ← app/ · Code\\Photo-App\\data ← *.zip, 画像）。プロファイルの既定値で置き換えたり、反対したりしない。\n"
		"・ユーザーが特定のフォルダ（例:「ドキュメントが散らかっている」→ Documents）を挙げたら、受信箱ではなくまずそのフォルダを調べる。\n"
		"・受信箱（整理対象）: %1\n"
		"・整理先（この場所・名前を使う。新しいトップレベルフォルダを勝手に作らない）:\n%2\n"
		"・{language} の言語フォルダ名: %3\n"
		"・整理しないフォルダ（移動元・移動先・名前変更に使わない。検索は可）: %4\n"
		"・クラウド専用ファイル: %5 / *_backup_* フォルダ: %6 / 重複ファイル: %7\n"
		"・整理先に当てはまらないファイルは移動せず、ユーザーに置き場所を確認すること。\n"
		"・libraries はプログラミング用のライブラリ・SDK・開発資料だけ。取扱説明書・一般の PDF・Office 文書は入れないこと。")
		.arg(list(p.value("inboxFolders").toArray()), dests.join("\n"), langs.isEmpty() ? QString("（なし）") : langs.join(", "),
			list(p.value("neverOrganize").toArray()), cloud, backup, dup);
}

QStringList SettingsDialog::ReadPrivatePaths(QString* error)
{
	QFile f{ LocalMcpConfigPath() };
	if (!f.exists()) return {};
	if (!f.open(QIODevice::ReadOnly)) { if (error) *error = I18n::T("設定ファイルを開けません: ") + f.fileName(); return {}; }
	QJsonParseError pe{};
	const QJsonDocument doc{ QJsonDocument::fromJson(f.readAll(), &pe) };
	if (pe.error != QJsonParseError::NoError || !doc.isObject()) { if (error) *error = I18n::T("設定ファイルの形式が正しくありません: ") + f.fileName(); return {}; }
	const QJsonObject o{ doc.object() };
	QStringList out;
	for (auto it{ o.begin() }; it != o.end(); ++it)
		if (it.key().compare("privatePaths", Qt::CaseInsensitive) == 0)
			for (const auto& v : it.value().toArray()) if (!v.toString().trimmed().isEmpty()) out << v.toString();
	return out;
}

bool SettingsDialog::WritePrivatePaths(const QStringList& paths, QString* error)
{
	const QString path{ LocalMcpConfigPath() };
	QJsonObject o;
	QFile f{ path };
	if (f.exists())
	{
		if (!f.open(QIODevice::ReadOnly)) { *error = I18n::T("設定ファイルを開けません: ") + path; return false; }
		QJsonParseError pe{};
		const QJsonDocument doc{ QJsonDocument::fromJson(f.readAll(), &pe) };
		f.close();
		// Never overwrite a config we cannot parse (LocalFiles.Mcp fails closed on it; the user must fix it).
		if (pe.error != QJsonParseError::NoError || !doc.isObject()) { *error = I18n::T("設定ファイルの形式が正しくないため保存できません: ") + path; return false; }
		o = doc.object();
		for (const QString& k : o.keys())
			if (k.compare("privatePaths", Qt::CaseInsensitive) == 0) o.remove(k);
	}
	QJsonArray arr;
	for (const QString& p : paths) arr.append(QDir::toNativeSeparators(p));
	o.insert("privatePaths", arr);
	QDir().mkpath(QFileInfo(path).absolutePath());
	QSaveFile out{ path };
	if (!out.open(QIODevice::WriteOnly) || out.write(QJsonDocument(o).toJson(QJsonDocument::Indented)) < 0 || !out.commit())
	{
		*error = I18n::T("設定ファイルを保存できません: ") + path;
		return false;
	}
	return true;
}

// ---- Optional AI tools: Install buttons (nothing is installed unless the user presses one) ------------------------------

QHBoxLayout* SettingsDialog::MakeSetupRow(SetupRow& row, const QString& installText, std::function<void()> start)
{
	auto* h{ new QHBoxLayout };
	h->setSpacing(8);
	row.install = new QPushButton(installText);
	row.install->setAutoDefault(false);
	row.install->setCursor(Qt::PointingHandCursor);
	row.cancel = new QPushButton(I18n::T("中止"));
	row.cancel->setAutoDefault(false);
	row.cancel->setVisible(false);
	row.bar = new QProgressBar;
	row.bar->setTextVisible(true);
	row.bar->setFixedWidth(160);
	row.bar->setVisible(false);
	row.state = new QLabel;
	row.state->setWordWrap(true);
	row.state->setObjectName("nasCardHint");
	connect(row.install, &QPushButton::clicked, this, [start] { start(); });
	connect(row.cancel, &QPushButton::clicked, this, [] { AiSetup::Instance().Cancel(); });
	h->addWidget(row.install);
	h->addWidget(row.cancel);
	h->addWidget(row.bar);
	h->addWidget(row.state, 1);
	// One connection set per dialog (the installs keep running when Settings is closed).
	if (&row == &m_claudeSetup)
	{
		connect(&AiSetup::Instance(), &AiSetup::Progress, this, [this](AiSetup::Tool tool, const QString& text, int pct)
			{
				SetupRow& r{ tool == AiSetup::Tool::Claude ? m_claudeSetup : tool == AiSetup::Tool::Antigravity ? m_googleSetup
					: tool == AiSetup::Tool::LlamaServer ? m_llamaSetup : m_modelSetup };
				if (!r.state) return;
				r.state->setText(text);
				r.bar->setVisible(true);
				r.bar->setRange(0, pct < 0 ? 0 : 100);   // 0..0 = busy indicator
				if (pct >= 0) r.bar->setValue(pct);
				SyncSetupRows();
			});
		connect(&AiSetup::Instance(), &AiSetup::Finished, this, [this](AiSetup::Tool tool, bool ok, const QString& msg)
			{
				SetupRow& r{ tool == AiSetup::Tool::Claude ? m_claudeSetup : tool == AiSetup::Tool::Antigravity ? m_googleSetup
					: tool == AiSetup::Tool::LlamaServer ? m_llamaSetup : m_modelSetup };
				if (r.state) { r.state->setText((ok ? QString("✓ ") : QString("✖ ")) + msg); r.bar->setVisible(false); }
				// Fill in the path that was just installed and re-check the state.
				auto installed = [](QLineEdit* e, const QString& path) { if (QFileInfo::exists(path)) e->setText(path); };   // an update can leave it where it was found before
				if (ok && tool == AiSetup::Tool::Claude && m_claudeCli) { installed(m_claudeCli, AiSetup::ClaudeExePath()); RefreshClaudeStateAsync(); }
				if (ok && tool == AiSetup::Tool::Antigravity && m_googleCli) { installed(m_googleCli, AiSetup::AntigravityExePath()); RefreshGoogleStateAsync(); }
				if (ok && tool == AiSetup::Tool::LlamaServer && m_llamaExe) { m_llamaExe->setText(QSettings().value("llamaServerExe").toString()); RefreshLlamaState(); }
				if (ok && tool == AiSetup::Tool::Model && m_llamaDir) { m_llamaDir->setText(QDir::toNativeSeparators(LlmClient::LlamaModelDir())); m_llamaDir->setProperty("shown", m_llamaDir->text()); RefreshLlamaState(); }
				SyncSetupRows();
			});
	}
	return h;
}

void SettingsDialog::SyncSetupRows()
{
	AiSetup& a{ AiSetup::Instance() };
	struct Item { SetupRow* row; AiSetup::Tool tool; bool installed; };
	const Item items[]{
		{ &m_claudeSetup, AiSetup::Tool::Claude, !LlmClient::ClaudeCli().isEmpty() },
		{ &m_googleSetup, AiSetup::Tool::Antigravity, !LlmClient::GoogleCli().isEmpty() },
		{ &m_llamaSetup, AiSetup::Tool::LlamaServer, !LlmClient::LlamaServerExe().isEmpty() },
		{ &m_modelSetup, AiSetup::Tool::Model, false },
	};
	for (const Item& it : items)
	{
		if (!it.row->install) continue;
		const bool busy{ a.IsBusy(it.tool) };
		it.row->install->setEnabled(!a.IsRunning());
		it.row->cancel->setVisible(busy);
		it.row->bar->setVisible(busy);
		if (busy && it.row->state->text().isEmpty()) it.row->state->setText(a.LastStatus(it.tool));
		if (!busy && it.row->state->text().isEmpty() && it.installed)
			it.row->state->setText(I18n::T("インストール済み（更新する場合はもう一度押してください）"));
	}
	if (m_modelPick) m_modelPick->setEnabled(!a.IsRunning());
}
