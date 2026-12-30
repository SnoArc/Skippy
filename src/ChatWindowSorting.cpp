// ChatWindow: このPC without an AI: index state, filters (pipelines), rules, tags and the sorting window.
#include "ChatWindow.h"
#include "AppConfig.h"
#include "Bubble.h"
#include "ChatStore.h"
#include "I18n.h"
#include "OpLock.h"
#include "SettingsDialog.h"
#include "SortingDialog.h"

#include <QComboBox>
#include <QDate>
#include <QDateTime>
#include <QDesktopServices>
#include <QDialog>
#include <QDialogButtonBox>
#include <QElapsedTimer>
#include <QFileDialog>
#include <QFileInfo>
#include <QFormLayout>
#include <QHBoxLayout>
#include <QInputDialog>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QLabel>
#include <QLineEdit>
#include <QListWidget>
#include <QLocale>
#include <QMap>
#include <QMenu>
#include <QMessageBox>
#include <QPlainTextEdit>
#include <QPushButton>
#include <QRegularExpression>
#include <QSaveFile>
#include <QSet>
#include <QSettings>
#include <QSpinBox>
#include <QStandardPaths>
#include <QTimer>
#include <QToolButton>
#include <QUrl>
#include <algorithm>

void ChatWindow::ConfigureLocalMcpArgs()
{
	// LocalFiles.Mcp must never move / recycle / rename Skippy itself or its data.
	QStringList dirs{ QCoreApplication::applicationDirPath(), AppConfig::AppDataDir() };
	QStringList args;
	QSet<QString> seen;
	for (const QString& d : dirs)
	{
		const QString native{ QDir::toNativeSeparators(QDir::cleanPath(d)) };
		if (native.isEmpty() || seen.contains(native.toLower())) continue;
		seen.insert(native.toLower());
		args << "--protect-path" << native;
	}
	// The index is refreshed ONLY at app start and by the ↻ button (no surprise background disk sweeps).
	args << "--no-auto-scan";
	if (I18n::English()) args << "--lang" << "en";   // U14: server messages in English too
#if !defined(NDEBUG) || defined(SKIPPY_DEV_TOOLS)
	// Developer hook: own history and index files, so a test never shows up in the user's 操作履歴. Separated by |.
	if (const QString extra{ qEnvironmentVariable("SKIPPY_TEST_LOCAL_ARGS") }; !extra.isEmpty()) args << extra.split('|');
#endif
	m_localMcp.SetExtraArguments(args);
}

void ChatWindow::StopLocalBadgePolling(const QString& errorText, const QString& tooltip)
{
	if (m_localStatusTimer) m_localStatusTimer->stop();
	if (m_localRefresh) m_localRefresh->setEnabled(true);
	if (m_localBadge)
	{
		m_localBadge->setText(QString("<span style='color:#e89ca3'>%1</span>").arg(errorText.toHtmlEscaped()));
		m_localBadge->setToolTip(tooltip);
	}
}

void ChatWindow::RefreshLocalIndexBadge()
{
	if (!m_localBadge) return;
	QString exe{ AppConfig::LocalMcpExe() };
	if (exe.isEmpty())
	{
		StopLocalBadgePolling(I18n::T("⚠ ローカル PC MCP 未検出"),
			I18n::T("LocalFiles.Mcp.exe が見つかりません。「設定」からパスを確認してください。"));
		return;
	}
	QString err;
	if (!m_localMcp.EnsureStarted(exe, &err))
	{
		StopLocalBadgePolling(I18n::T("⚠ ローカル PC MCP 起動エラー"), err);
		return;
	}
	if (m_localBadge->text().isEmpty())
		m_localBadge->setText(I18n::T("インデックス確認中…"));
	m_localMcp.CallTool(RequestId::Make(Req::LocalStatus), "get_local_index_status", QJsonObject{});
}

void ChatWindow::PollLocalIndexBadge()
{
	// Respawning the server here would silently expire every open plan, so the poll only reads the
	// status of a server that is already running.
	if (!m_localMcp.IsRunning())
	{
		StopLocalBadgePolling(I18n::T("⚠ ローカル PC MCP 停止中"),
			I18n::T("ローカル PC MCP サーバーが停止しています。↻ 更新ボタンまたは次の依頼で再起動します。"));
		return;
	}
	// One status request at a time: a slow server must not accumulate queued polls.
	if (m_localMcp.HasPendingRequest(RequestId::Make(Req::LocalStatus))) return;
	m_localMcp.CallTool(RequestId::Make(Req::LocalStatus), "get_local_index_status", QJsonObject{});
}

void ChatWindow::TriggerLocalIndexRefresh()
{
	if (!m_localRefresh) return;
	QString err;
	if (!m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))
	{
		StopLocalBadgePolling(I18n::T("⚠ ローカル PC MCP 起動エラー"), err);
		QMessageBox::warning(this, I18n::T("インデックス更新エラー"), err);
		return;
	}
	m_localRefresh->setEnabled(false);
	if (m_localBadge) m_localBadge->setText(I18n::T("<span style='color:#8cb2f0'>⟳ 更新中…</span>"));
	if (m_localStatusTimer && !m_localStatusTimer->isActive()) m_localStatusTimer->start();
	m_localMcp.CallTool(RequestId::Make(Req::LocalRefresh), "refresh_local_index", QJsonObject{});
}

void ChatWindow::OnPipelineDone(int turnId, const QString& toolName, const QJsonObject& payload)
{
	if (turnId != m_activePipelineRunTurnId) return;
	m_activePipelineRunTurnId = 0;
	SetBusyUi();
	if (Turn* t{ Find(turnId) })
	{
		if (toolName != "run_pipeline") { OnToolTurnDone(*t, toolName, payload); return; }
		t->nasResults = ResultTables::FromPipeline(payload);
		CacheNasRows(t->id, t->nasResults);
		const bool en{ TurnIsEnglish(*t) };
		t->answer = en
			? QString("Pipeline **%1**: %2 files → **%3 kept** (%4 duplicates removed). The steps are in the table; use 📦 to make an output plan.")
				.arg(payload.value("preset_name").toString("custom")).arg(payload.value("source_files_total").toInteger())
				.arg(payload.value("kept_units").toInt()).arg(payload.value("dedup_skipped").toInteger())
			: QString(I18n::T("パイプライン **%1**: %2 件 → **%3 件が残りました**（重複除外 %4 件）。段階ごとの件数は表のとおりです。出力するときは 📦 ボタンを押してください。"))
				.arg(payload.value("preset_name").toString(I18n::T("カスタム"))).arg(payload.value("source_files_total").toInteger())
				.arg(payload.value("kept_units").toInt()).arg(payload.value("dedup_skipped").toInteger());
		t->info = I18n::T("ローカル PC MCP · パイプライン実行完了");
		t->sources = I18n::T("使用したローカルPCツール: ") + "run_pipeline";
		Render(*t);
		SaveChat();
		ScrollToBottom();
	}
}

void ChatWindow::OnRulesChecked(const QJsonObject& payload)
{
	m_rulePending.clear();
	int total{ 0 };
	QStringList tips;
	for (const QJsonValue& v : payload.value("rules").toArray())
	{
		const QJsonObject r{ v.toObject() };
		const int n{ r.value("pending").toInt() };
		m_rulePending[r.value("name").toString()] = n;
		total += n;
		if (n > 0) tips << QString(I18n::T("%1: %2 件")).arg(r.value("name").toString()).arg(n);
	}
	if (m_toolsBtn)
	{
		m_toolsBtn->setText(total > 0 ? QString(I18n::T("ツール (%1) ▾")).arg(total) : QString(I18n::T("ツール ▾")));
		m_toolsBtn->setToolTip(total > 0 ? I18n::T("整理できるファイルがあります（ツール → 整理ルール）\n") + tips.join("\n")
			: QString(I18n::T("操作履歴・タグ・保存した検索・整理ルール")));
	}
}

// Header badge: Local PC index & content index status / refresh
void ChatWindow::OnLocalStatus(const QJsonObject& payload)
{
	if (m_localBadge)
	{
		const qint64 files{ payload.value("total_files").toInteger() };
		const qint64 folders{ payload.value("total_folders").toInteger() };
		const qint64 scannedSoFar{ payload.value("scanned_so_far").toInteger() };
		const qint64 pending{ payload.value("content_pending_docs").toInteger() };
		const qint64 contentDone{ payload.value("content_processed").toInteger() };
		const qint64 contentTotal{ payload.value("content_total").toInteger() };
		QString currentFile{ payload.value("content_current_file").toString() };
		if (currentFile.size() > 40) currentFile = currentFile.left(38) + "…";
		const QString state{ payload.value("state").toString() };
		const QString contentState{ payload.value("content_state").toString() };
		const QString lastIso{ payload.value("last_updated").toString() };
		const bool isLocalMode{ m_mode && m_mode->currentData().toString() == "local" };

		QString timeStr;
		if (!lastIso.isEmpty())
		{
			QDateTime dt{ QDateTime::fromString(lastIso, Qt::ISODate).toLocalTime() };
			if (dt.isValid())
				timeStr = (dt.date() == QDate::currentDate()) ? dt.toString("HH:mm") : dt.toString("MM/dd HH:mm");
		}

		if (state == "scanning")
		{
			const qint64 cnt{ scannedSoFar > 0 ? scannedSoFar : (files + folders) };
			m_localBadge->setText(cnt > 0
				? QString(I18n::T("<span style='color:#8cb2f0'>⟳ 更新中 (%1)</span>")).arg(QLocale().toString(cnt))
				: QString(I18n::T("<span style='color:#8cb2f0'>⟳ 更新中…</span>")));
			if (m_localRefresh) m_localRefresh->setEnabled(false);
			if (isLocalMode && m_localStatusTimer && !m_localStatusTimer->isActive())
				m_localStatusTimer->start();
		}
		else if (contentState == "indexing")
		{
			m_localBadge->setText(contentTotal > 0
				? QString(I18n::T("<span style='color:#8cb2f0'>⟳ 本文更新 (%1/%2)</span>")).arg(contentDone).arg(contentTotal)
				: QString(I18n::T("<span style='color:#8cb2f0'>⟳ 本文更新中…</span>")));
			if (m_localRefresh) m_localRefresh->setEnabled(false);
			if (isLocalMode && m_localStatusTimer && !m_localStatusTimer->isActive())
				m_localStatusTimer->start();
		}
		else
		{
			if (m_localStatusTimer && m_localStatusTimer->isActive())
				m_localStatusTimer->stop();
			if (m_localRefresh) m_localRefresh->setEnabled(true);
			m_localBadge->setText(pending > 0
				? QString(I18n::T("<span style='color:#6ec49c'>● 索引済</span> · 未反映 %1")).arg(pending)
				: QString(I18n::T("<span style='color:#6ec49c'>● 索引済</span>")));
		}

		m_localBadge->setToolTip(QString(I18n::T("状態: メタデータ=%1 / 本文=%2\nファイル: %3 / フォルダ: %4 / プロジェクト: %5 / 除外: %6\n本文インデックス済み: %7 / 未反映: %8\n最終更新: %9"))
			.arg(state == "scanning" ? I18n::T("更新中") : I18n::T("完了"), contentState == "indexing" ? I18n::T("更新中") : I18n::T("完了"))
			.arg(files).arg(folders).arg(payload.value("total_projects").toInteger()).arg(payload.value("excluded_count").toInteger())
			.arg(payload.value("content_indexed_docs").toInteger()).arg(pending)
			.arg(timeStr.isEmpty() ? lastIso : timeStr));
	}
}

// ---- Pipeline runner (dev hook / chat card) & shared output plan dialog ---------------------------------

void ChatWindow::StartPipelineRun(const QString& preset, const QString& folder, const QJsonArray& stages, const QString& label, const QJsonObject& extraArgs)
{
	if (Busy())
	{
		QMessageBox::information(this, I18n::T("パイプライン"), I18n::T("別の処理を実行中です。終わってからもう一度お試しください。"));
		return;
	}
	Turn nt;
	nt.id = m_nextId++;
	nt.mode = ChatMode::Local;
	nt.provider = m_provider->currentData().toString();
	nt.model = m_model->currentData().toString();
	nt.question = QString(I18n::T("（パイプライン）%1 を %2 に実行")).arg(preset.isEmpty() ? I18n::T("カスタム条件") : label, folder);
	QJsonObject args{ { "roots", QJsonArray{ folder } } };
	for (auto it{ extraArgs.begin() }; it != extraArgs.end(); ++it)
		args.insert(it.key(), it.value());
	if (!preset.isEmpty()) args.insert("preset", preset);
	if (!stages.isEmpty()) args.insert("stages", stages);
	nt.retryArgs = args;
	m_turns.append(nt);
	AddBubbles(m_turns.last());
	UpdateTitle();
	RunPipelineTurn(m_turns.last());
	RefreshChatList();
	ScrollToBottom();
}

void ChatWindow::RunPipelineTurn(Turn& t)
{
	QString err;
	if (!m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))
	{
		t.state = TurnState::Error;
		t.error = err;
		Render(t);
		SaveChat();
		SetBusyUi();
		return;
	}
	QJsonObject args{ t.retryArgs };
	const QString tool{ args.take("_tool").toString("run_pipeline") };   // "_tool": a "/" command (StartToolTurn)
	t.state = TurnState::Done;
	t.answer = ToolTurnBusyText(tool);
	Render(t);
	// Direct user action, no AI in between: no content_blind (the user may use text rules on their own PC).
	m_activePipelineRunTurnId = t.id;
	SaveChat();
	SetBusyUi();
	m_localMcp.CallTool(RequestId::Make(Req::PipelineRun, t.id), tool, args);
}

void ChatWindow::PlanPipelineOutputFromRun(int turnId)
{
	const Turn* src{ Find(turnId) };
	if (!src) return;
	const QString runId{ src->nasResults.value("run_id").toString() };
	if (!runId.isEmpty()) OpenPipelineOutputDialog(runId, this);
}

bool ChatWindow::OpenPipelineOutputDialog(const QString& runId, QWidget* parentOverride)
{
	QWidget* host{ parentOverride ? parentOverride : (QWidget*)this };
	if (runId.isEmpty()) return false;
	if (Busy()) { QMessageBox::information(host, I18n::T("出力計画"), I18n::T("別の処理を実行中です。終わってからもう一度お試しください。")); return false; }
	QDialog dlg(host);
	dlg.setWindowTitle(I18n::T("出力計画を作成"));
	dlg.resize(600, 260);
	auto* form{ new QFormLayout(&dlg) };
	auto* modeBox{ new QComboBox };
	modeBox->addItem(I18n::T("一覧 CSV を保存（ファイルは動かさない）"), "report_only");
	modeBox->addItem(I18n::T("フォルダに整理（種類・年別・バケットなど）"), "organize_files");
	modeBox->addItem(I18n::T("N 個のフォルダに均等に分ける"), "split_batches");
	auto* folderRow{ new QHBoxLayout };
	auto* folderEdit{ new QLineEdit(QDir::toNativeSeparators(QStandardPaths::writableLocation(QStandardPaths::DesktopLocation))) };
	auto* browse{ new QPushButton(I18n::T("📁 参照…")) };
	connect(browse, &QPushButton::clicked, &dlg, [&dlg, folderEdit]
		{
			const QString d{ QFileDialog::getExistingDirectory(&dlg, I18n::T("保存先フォルダ"), folderEdit->text()) };
			if (!d.isEmpty()) folderEdit->setText(QDir::toNativeSeparators(d));
		});
	folderRow->addWidget(folderEdit, 1);
	folderRow->addWidget(browse);
	auto* groupBox{ new QComboBox };
	groupBox->addItem(I18n::T("自動（バケットがあればバケット別、なければそのまま）"), "bucket");
	groupBox->addItem(I18n::T("ファイル種類別（PDF / XLSX …）"), "type");
	groupBox->addItem(I18n::T("更新年別（YYYY）"), "modified_year");
	groupBox->addItem(I18n::T("更新年月別（YYYY-MM）"), "modified_year_month");
	groupBox->addItem(I18n::T("作成年別（YYYY）"), "created_year");
	groupBox->addItem(I18n::T("五十音・アルファベット順"), "alpha");
	groupBox->addItem(I18n::T("サブフォルダを作らずそのまま"), "none");
	auto* nSpin{ new QSpinBox };
	nSpin->setRange(2, 20);
	nSpin->setValue(4);
	auto* opBox{ new QComboBox };
	opBox->addItem(I18n::T("コピー（元のファイルは残す）"), "copy");
	opBox->addItem(I18n::T("移動"), "move");
	auto* stemEdit{ new QLineEdit };
	stemEdit->setPlaceholderText(I18n::T("ファイル名・フォルダ名の先頭（省略時はパイプライン名）"));
	form->addRow(I18n::T("出力"), modeBox);
	form->addRow(I18n::T("保存先フォルダ"), folderRow);
	form->addRow(I18n::T("分け方"), groupBox);
	form->addRow(I18n::T("フォルダの数"), nSpin);
	form->addRow(I18n::T("操作"), opBox);
	form->addRow(I18n::T("名前"), stemEdit);
	auto sync = [&]
		{
			const QString m{ modeBox->currentData().toString() };
			groupBox->setEnabled(m == "organize_files");
			nSpin->setEnabled(m == "split_batches");
			opBox->setEnabled(m == "split_batches" || m == "organize_files");
		};
	connect(modeBox, &QComboBox::currentIndexChanged, &dlg, sync);
	sync();
	auto* note{ new QLabel(I18n::T("計画（ドライラン）を作るだけです。チャットの計画で「✓ 実行する」を押すまで何も書き込まれません。")) };
	note->setWordWrap(true);
	form->addRow(note);
	auto* buttons{ new QDialogButtonBox(QDialogButtonBox::Ok | QDialogButtonBox::Cancel) };
	buttons->button(QDialogButtonBox::Ok)->setText(I18n::T("計画を作成"));
	form->addRow(buttons);
	connect(buttons, &QDialogButtonBox::accepted, &dlg, &QDialog::accept);
	connect(buttons, &QDialogButtonBox::rejected, &dlg, &QDialog::reject);
	buttons->button(QDialogButtonBox::Ok)->setEnabled(!folderEdit->text().trimmed().isEmpty());
	connect(folderEdit, &QLineEdit::textChanged, &dlg, [buttons](const QString& s) { buttons->button(QDialogButtonBox::Ok)->setEnabled(!s.trimmed().isEmpty()); });
	if (dlg.exec() != QDialog::Accepted) return false;
	if (Busy()) { QMessageBox::information(host, I18n::T("出力計画"), I18n::T("別の処理を実行中です。終わってからもう一度お試しください。")); return false; }

	QString err;
	if (!m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))
	{
		QMessageBox::warning(host, I18n::T("出力計画"), I18n::T("このPC サーバーを起動できません: ") + err);
		return false;
	}
	const QString mode{ modeBox->currentData().toString() };
	QJsonObject args{ { "run_id", runId }, { "output_mode", mode }, { "destination_dir", folderEdit->text().trimmed() } };
	if (mode == "split_batches") { args.insert("split_batches", nSpin->value()); args.insert("operation", opBox->currentData().toString()); }
	else if (mode == "organize_files") { args.insert("group_by", groupBox->currentData().toString()); args.insert("operation", opBox->currentData().toString()); }
	if (!stemEdit->text().trimmed().isEmpty()) args.insert("output_stem", stemEdit->text().trimmed());
	const QString q{ mode == "split_batches"
		? QString(I18n::T("（パイプライン）%1 個のフォルダに分ける計画")).arg(nSpin->value())
		: mode == "organize_files"
			? I18n::T("（パイプライン）フォルダに整理する計画")
			: I18n::T("（パイプライン）一覧 CSV を保存する計画") };
	RequestPipelineOutputPlan(args, q);
	return true;
}

void ChatWindow::RequestPipelineOutputPlan(const QJsonObject& args, const QString& question)
{
	Turn nt;
	nt.id = m_nextId++;
	nt.mode = ChatMode::Local;
	nt.provider = m_provider->currentData().toString();
	nt.model = m_model->currentData().toString();
	nt.state = TurnState::Done;
	nt.question = question;
	nt.answer = I18n::T("出力計画を作成しています…");
	m_turns.append(nt);
	AddBubbles(m_turns.last());
	Render(m_turns.last());
	UpdateTitle();
	SaveChat();
	RefreshChatList();
	ScrollToBottom();
	m_activeBulkPlanTurnId = m_turns.last().id;
	SetBusyUi();
	m_localMcp.CallTool(RequestId::Make(Req::Plan, m_turns.last().id), "plan_pipeline_output", args);
}

// "💾 Save as pipeline" on the funnel card. UI only: the model has no tool for this, and the
// server accepts save_pipeline only with the confirm secret this client holds.
void ChatWindow::SavePipelineFromRun(int turnId)
{
	const Turn* t{ Find(turnId) };
	if (!t) return;
	const QString runId{ t->nasResults.value("run_id").toString() };
	if (runId.isEmpty()) return;
	bool ok{ false };
	const QString name{ QInputDialog::getText(this, I18n::T("パイプラインとして保存"),
		I18n::T("名前（英数字と _ 推奨。次から「保存済みパイプライン」として選べます）:"), QLineEdit::Normal, QString(), &ok).trimmed() };
	if (!ok || name.isEmpty()) return;
	QString err;
	if (!m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))
	{
		QMessageBox::warning(this, I18n::T("パイプラインとして保存"), I18n::T("このPC サーバーを起動できません: ") + err);
		return;
	}
	m_localMcp.SavePipeline(RequestId::Make(Req::PipelineSave), runId, name);
}

// ---- U7 saved rules ---------------------------------------------------------------------------------

// Turns an executed このPC plan into a rule: the most common source folder, and one bucket per destination
// folder with the extensions that went there. The user can edit everything before saving.
void ChatWindow::SaveRuleFromPlan(int turnId)
{
	const Turn* t{ Find(turnId) };
	if (!t) return;
	QMap<QString, int> srcCount;
	QMap<QString, QSet<QString>> destExts;
	QStringList destOrder;
	// all_items (whole plan, short keys) while the chat is open; items (first 50) after a reload.
	const bool full{ t->nasPlan.value("all_items").isArray() };
	for (const QJsonValue& v : t->nasPlan.value(full ? "all_items" : "items").toArray())
	{
		const QJsonObject it{ v.toObject() };
		const QString st{ it.value(full ? "st" : "status").toString() };
		if (st != "ok" || it.value(full ? "dir" : "is_folder").toBool()) continue;
		const QString src{ it.value(full ? "s" : "source").toString() }, dst{ it.value(full ? "d" : "destination").toString() };
		const QString ext{ QFileInfo(src).suffix().toLower() };
		if (src.isEmpty() || dst.isEmpty() || ext.isEmpty()) continue;
		srcCount[QFileInfo(src).absolutePath()]++;
		const QString destDir{ QDir::toNativeSeparators(QFileInfo(dst).absolutePath()) };
		if (!destExts.contains(destDir)) destOrder << destDir;
		destExts[destDir].insert(ext);
	}
	if (destOrder.isEmpty())
	{
		QMessageBox::information(this, I18n::T("ルールとして保存"), I18n::T("ファイルの移動・コピーを含む計画だけをルールにできます（フォルダのみの計画は対象外です）。"));
		return;
	}
	QString source;
	int best{ 0 };
	for (auto it{ srcCount.begin() }; it != srcCount.end(); ++it)
		if (it.value() > best) { best = it.value(); source = QDir::toNativeSeparators(it.key()); }
	QStringList lines;
	for (const QString& d : destOrder)
	{
		QStringList exts{ destExts[d].values() };
		exts.sort();
		lines << exts.join(", ") + " → " + d;
	}

	QDialog dlg(this);
	dlg.setWindowTitle(I18n::T("ルールとして保存"));
	dlg.resize(640, 360);
	auto* form{ new QFormLayout(&dlg) };
	auto* nameEdit{ new QLineEdit(QFileInfo(source).fileName() + I18n::T(" の整理")) };
	auto* srcEdit{ new QLineEdit(source) };
	auto* ageSpin{ new QSpinBox };
	ageSpin->setRange(0, 7 * 24 * 60);
	ageSpin->setValue(60);
	ageSpin->setSuffix(I18n::T(" 分以上前に更新されたファイルだけ"));
	auto* bucketsEdit{ new QPlainTextEdit(lines.join("\n")) };
	bucketsEdit->setToolTip(I18n::T("1 行に 1 つ: 拡張子（カンマ区切り）→ 移動先フォルダ。移動先に {year} を入れると更新年ごとのフォルダになります。"));
	auto* opBox{ new QComboBox };
	opBox->addItem(I18n::T("移動"), "move");
	opBox->addItem(I18n::T("コピー"), "copy");
	opBox->setCurrentIndex(t->nasPlan.value("action").toString(t->nasPlan.value("operation_type").toString()) == "copy" ? 1 : 0);
	form->addRow(I18n::T("ルール名"), nameEdit);
	form->addRow(I18n::T("対象フォルダ（直下のファイルのみ）"), srcEdit);
	form->addRow(I18n::T("操作"), opBox);
	form->addRow(I18n::T("条件"), ageSpin);
	form->addRow(I18n::T("振り分け（拡張子 → 移動先）"), bucketsEdit);
	auto* note{ new QLabel(I18n::T("実行するときは毎回、計画（ドライラン）を表示してから「✓ 実行する」で確定します。")) };
	note->setWordWrap(true);
	form->addRow(note);
	auto* bb{ new QDialogButtonBox(QDialogButtonBox::Save | QDialogButtonBox::Cancel) };
	// M12: Qt's own button labels are not translated in this app: set them in the UI language.
	bb->button(QDialogButtonBox::Save)->setText(I18n::T("保存"));
	bb->button(QDialogButtonBox::Cancel)->setText(I18n::T("キャンセル"));
	form->addRow(bb);
	connect(bb, &QDialogButtonBox::accepted, &dlg, &QDialog::accept);
	connect(bb, &QDialogButtonBox::rejected, &dlg, &QDialog::reject);
	if (dlg.exec() != QDialog::Accepted) return;

	const QString name{ nameEdit->text().trimmed() };
	QJsonArray buckets;
	for (const QString& line : bucketsEdit->toPlainText().split('\n', Qt::SkipEmptyParts))
	{
		const int arrow{ (int)line.indexOf("→") };
		if (arrow < 0) continue;
		QJsonArray exts;
		for (QString e : line.left(arrow).split(',', Qt::SkipEmptyParts))
			if (!(e = e.trimmed().remove('.')).isEmpty()) exts.append(e.toLower());
		const QString dest{ line.mid(arrow + 1).trimmed() };
		if (dest.isEmpty()) continue;
		buckets.append(QJsonObject{ { "name", QFileInfo(dest).fileName().isEmpty() ? dest : QFileInfo(dest).fileName() },
			{ "extensions", exts }, { "destination", dest } });
	}
	if (name.isEmpty() || srcEdit->text().trimmed().isEmpty() || buckets.isEmpty())
	{
		QMessageBox::warning(this, I18n::T("ルールとして保存"), I18n::T("ルール名・対象フォルダ・振り分け（「拡張子 → 移動先」の行）を入力してください。"));
		return;
	}
	QString rerr;
	QJsonObject prof{ SettingsDialog::ReadOrganizationProfile(&rerr) };
	// Never write a profile we could not read: it would replace the never-organize list, destinations etc.
	if (!rerr.isEmpty() || prof.isEmpty() || !prof.contains("destinations"))
	{
		QMessageBox::warning(this, I18n::T("ルールとして保存"), I18n::T("整理プロファイルを読み込めないため、ルールを保存しませんでした。\n")
			+ (rerr.isEmpty() ? QString(I18n::T("設定 → 整理プロファイルを一度開いて保存してから、もう一度お試しください。")) : rerr));
		return;
	}
	QJsonArray rules;
	for (const QJsonValue& v : prof.value("rules").toArray())
		if (v.toObject().value("name").toString().compare(name, Qt::CaseInsensitive) != 0) rules.append(v);
	rules.append(QJsonObject{ { "name", name }, { "source", srcEdit->text().trimmed() }, { "operation", opBox->currentData().toString() },
		{ "minAgeMinutes", ageSpin->value() }, { "buckets", buckets } });
	prof.insert("rules", rules);
	QSaveFile out{ SettingsDialog::OrganizationProfilePath() };
	if (!out.open(QIODevice::WriteOnly) || out.write(QJsonDocument(prof).toJson(QJsonDocument::Indented)) < 0 || !out.commit())
	{
		QMessageBox::warning(this, I18n::T("ルールとして保存"), I18n::T("整理プロファイルを保存できません: ") + SettingsDialog::OrganizationProfilePath());
		return;
	}
	QMessageBox::information(this, I18n::T("ルールとして保存"), QString(I18n::T("ルール「%1」を保存しました。ヘッダーの「⚙ ルール」から実行できます。")).arg(name));
	CheckRules();
}

void ChatWindow::RebuildRulesMenu()
{
	QMenu* menu{ m_rulesMenu };
	if (!menu) return;
	menu->clear();
	const QJsonArray rules{ SettingsDialog::ReadOrganizationProfile().value("rules").toArray() };
	for (const QJsonValue& v : rules)
	{
		const QString name{ v.toObject().value("name").toString() };
		if (name.isEmpty()) continue;
		const int n{ m_rulePending.value(name, -1) };
		QAction* a{ menu->addAction("▶ " + name + (n > 0 ? QString(I18n::T("（%1 件）")).arg(n) : n == 0 ? QString(I18n::T("（対象なし）")) : QString())) };
		connect(a, &QAction::triggered, this, [this, name] { RunRule(name); });
	}
	if (rules.isEmpty())
		menu->addAction(I18n::T("（ルールはまだありません。実行済みの計画の「📌 ルールとして保存」から作れます）"))->setEnabled(false);
	menu->addSeparator();
	connect(menu->addAction(I18n::T("↻ 件数を確認")), &QAction::triggered, this, &ChatWindow::CheckRules);
	connect(menu->addAction(I18n::T("ルールのファイルを開く（JSON）…")), &QAction::triggered, this,
		[] { QDesktopServices::openUrl(QUrl::fromLocalFile(SettingsDialog::OrganizationProfilePath())); });
}

void ChatWindow::CheckRules()
{
	if (SettingsDialog::ReadOrganizationProfile().value("rules").toArray().isEmpty())
	{
		m_rulePending.clear();
		if (m_toolsBtn) m_toolsBtn->setText(I18n::T("ツール ▾"));
		return;
	}
	QString err;
	if (!m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err) || m_localMcp.HasPendingRequest(RequestId::Make(Req::RulesCheck))) return;
	m_localMcp.CallTool(RequestId::Make(Req::RulesCheck), "list_rules", QJsonObject{});
}

void ChatWindow::RunRule(const QString& name)
{
	if (Busy())
	{
		QMessageBox::information(this, I18n::T("ルール"), I18n::T("別の処理を実行中です。終わってからもう一度お試しください。"));
		return;
	}
	QString err;
	if (!m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))
	{
		QMessageBox::warning(this, I18n::T("ルール"), err);
		return;
	}
	Turn nt;
	nt.id = m_nextId++;
	nt.mode = ChatMode::Local;
	nt.provider = m_provider->currentData().toString();
	nt.model = m_model->currentData().toString();
	nt.state = TurnState::Done;
	nt.question = QString(I18n::T("（ルール）「%1」を実行する計画")).arg(name);
	nt.answer = QString(I18n::T("ルール「%1」から計画を作成しています…")).arg(name);
	m_turns.append(nt);
	AddBubbles(m_turns.last());
	Render(m_turns.last());
	UpdateTitle();
	SaveChat();
	RefreshChatList();
	ScrollToBottom();
	m_activeBulkPlanTurnId = m_turns.last().id;
	SetBusyUi();
	m_localMcp.CallTool(RequestId::Make(Req::Plan, m_turns.last().id), "plan_rule", QJsonObject{ { "name", name } });
}

// ---- U8 tags & saved searches ------------------------------------------------------------------------

namespace
{
	const char* SavedSearchesKey{ "savedSearches" };
	QJsonArray ReadSavedSearches() { return QJsonDocument::fromJson(QSettings().value(SavedSearchesKey).toByteArray()).array(); }
	void WriteSavedSearches(const QJsonArray& a) { QSettings().setValue(SavedSearchesKey, QJsonDocument(a).toJson(QJsonDocument::Compact)); }
}

void ChatWindow::RebuildTagsMenu()
{
	QMenu* menu{ m_tagsMenu };
	if (!menu) return;
	menu->clear();
	// Tags come from the server; the menu shows the last list and asks for a fresh one.
	QString err;
	static qint64 lastFetchMs{ 0 };
	const qint64 now{ QDateTime::currentMSecsSinceEpoch() };
	if (now - lastFetchMs > 1500 && m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err) && !m_localMcp.HasPendingRequest(RequestId::Make(Req::TagsList)))
	{
		lastFetchMs = now;
		m_localMcp.CallTool(RequestId::Make(Req::TagsList), "list_tags", QJsonObject{});
	}
	menu->addSection(I18n::T("タグ（このPC）"));
	if (m_tagsCache.isEmpty())
		menu->addAction(I18n::T("（タグはまだありません。チャットで「#1〜#5 に『旅行』タグを付けて」のように頼めます）"))->setEnabled(false);
	for (const QJsonValue& v : m_tagsCache)
	{
		const QString tag{ v.toObject().value("tag").toString() };
		const int n{ v.toObject().value("count").toInt() };
		connect(menu->addAction(QString("🏷 %1（%2）").arg(I18n::Label(tag)).arg(n)), &QAction::triggered, this, [this, tag]
			{ OpenResultsTurn("search_tags", QJsonObject{ { "tags", QJsonArray{ tag } } }, I18n::T("タグ: ") + tag, QString(I18n::T("（タグ）「%1」のファイル")).arg(tag)); });
	}
	menu->addSection(I18n::T("保存した検索"));
	const QJsonArray saved{ ReadSavedSearches() };
	for (const QJsonValue& v : saved)
	{
		const QJsonObject o{ v.toObject() };
		const QString name{ o.value("name").toString() };
		if (o.value("mode").toString() != "local") continue;   // a search of the old NAS mode: can only be deleted
		connect(menu->addAction("⭐ " + I18n::Label(name)), &QAction::triggered, this, [this, o, name]
			{ OpenResultsTurn(o.value("tool").toString(), o.value("args").toObject(), "⭐ " + name, QString(I18n::T("（保存した検索）%1")).arg(name)); });
	}
	connect(menu->addAction(I18n::T("⭐ 直前の検索結果を保存…")), &QAction::triggered, this, &ChatWindow::SaveCurrentSearch);
	if (!saved.isEmpty())
	{
		QMenu* del{ menu->addMenu(I18n::T("保存した検索を削除")) };
		for (int i{ 0 }; i < saved.size(); i++)
		{
			const QString name{ saved[i].toObject().value("name").toString() };
			connect(del->addAction(I18n::Label(name)), &QAction::triggered, this, [name]
				{
					QJsonArray a{ ReadSavedSearches() }, keep;
					for (const QJsonValue& x : a) if (x.toObject().value("name").toString() != name) keep.append(x);
					WriteSavedSearches(keep);
				});
		}
	}
}

// A saved search is the query of the newest search table in this chat, re-run later as a fresh turn.
void ChatWindow::SaveCurrentSearch()
{
	const Turn* src{ nullptr };
	for (int i{ (int)m_turns.size() - 1 }; i >= 0 && !src; i--)
		if (m_turns[i].oldMode.isEmpty() && !m_turns[i].nasResults.value("query_tool").toString().isEmpty()) src = &m_turns[i];
	if (!src)
	{
		QMessageBox::information(this, I18n::T("検索を保存"), I18n::T("このチャットに保存できる検索結果がありません（複数の検索をまとめた表は保存できません）。"));
		return;
	}
	// F15: copy everything needed BEFORE the modal input: m_turns can reallocate while it is open.
	const QString tool{ src->nasResults.value("query_tool").toString() };
	const QJsonObject srcResults{ src->nasResults };
	const QString srcQuestion{ src->question };
	src = nullptr;
	bool ok{ false };
	const QString name{ QInputDialog::getText(this, I18n::T("検索を保存"), QString(I18n::T("名前（%1 件・%2）")).arg(srcResults.value("total_count").toInt())
		.arg(srcResults.value("title").toString()), QLineEdit::Normal, srcQuestion.left(30), &ok).trimmed() };
	if (!ok || name.isEmpty()) return;
	QJsonObject args{ srcResults.value("query_args").toObject() };
	args.remove("page");
	args.remove("snapshot_id");
	QJsonArray a{ ReadSavedSearches() }, keep;
	for (const QJsonValue& x : a) if (x.toObject().value("name").toString() != name) keep.append(x);
	keep.append(QJsonObject{ { "name", name }, { "mode", "local" }, { "tool", tool }, { "args", args } });
	WriteSavedSearches(keep);
	QMessageBox::information(this, I18n::T("検索を保存"), QString(I18n::T("「%1」を保存しました。ヘッダーの「🏷 タグ」から開けます。")).arg(name));
}

// Opens a new turn with a results table filled straight from the server (no LLM round trip); paging works as usual.
void ChatWindow::OpenResultsTurn(const QString& tool, QJsonObject args, const QString& title, const QString& question)
{
	if (tool.isEmpty()) return;
	if (Busy()) { QMessageBox::information(this, title, I18n::T("別の処理を実行中です。終わってからもう一度お試しください。")); return; }
	QString err;
	if (!m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))
	{
		QMessageBox::warning(this, title, err);
		return;
	}
	args.remove("page");
	Turn nt;
	nt.id = m_nextId++;
	nt.mode = ChatMode::Local;
	nt.provider = m_provider->currentData().toString();
	nt.model = m_model->currentData().toString();
	nt.state = TurnState::Done;
	nt.question = question;
	nt.answer = title;
	nt.nasResults = QJsonObject{
		{ "kind", tool.contains("content") ? QString("content") : QString("files") },
		{ "title", title },
		{ "query_tool", tool },
		{ "query_args", args },
		{ "loading", true },
		{ "page", 1 },
		{ "page_size", args.value("limit").toInt(50) },
		{ "page_count", 1 },
		{ "total_count", 0 },
		{ "items", QJsonArray{} },
	};
	m_turns.append(nt);
	AddBubbles(m_turns.last());
	Render(m_turns.last());
	UpdateTitle();
	SaveChat();
	RefreshChatList();
	ScrollToBottom();
	args.insert("page", 1);
	if (!args.contains("limit")) args.insert("limit", 50);
	m_localMcp.CallTool(RequestId::Make(Req::Page, m_turns.last().id), tool, args);
}

// ---- U5 sorting screen ------------------------------------------------------------------------------

void ChatWindow::OpenSorting(bool shallowTab, const QString& folder)
{
	if (!m_sorting)
	{
		m_sorting = new SortingDialog(this);
		m_sorting->setAttribute(Qt::WA_DeleteOnClose);
		// B3: a scan nobody waits for any more is stopped, so it does not hold up the next request.
		connect(m_sorting, &QDialog::finished, this, [this]
			{
				if (m_localMcp.HasPendingRequest(RequestId::Make(Req::SortingList))) { m_sortingStopped = true; m_localMcp.CancelRequest(RequestId::Make(Req::SortingList)); }
				if (m_localMcp.HasPendingRequest(RequestId::Make(Req::Dashboard))) { m_dashboardStopped = true; m_localMcp.CancelRequest(RequestId::Make(Req::Dashboard)); }
				if (m_localMcp.HasPendingRequest(RequestId::Make(Req::SortingPipeRun))) { m_sortingPipeStopped = true; m_localMcp.CancelRequest(RequestId::Make(Req::SortingPipeRun)); }
			});
		connect(m_sorting, &SortingDialog::pipelineStopRequested, this, [this]
			{
				if (m_localMcp.HasPendingRequest(RequestId::Make(Req::SortingPipeRun))) m_localMcp.CancelRequest(RequestId::Make(Req::SortingPipeRun));
				else if (m_sorting) m_sorting->SetPipelineBusy(false);
			});
		connect(m_sorting, &SortingDialog::reloadRequested, this, &ChatWindow::RequestSorting);
		// U9 dashboard: each count leads to its next step (a prepared chat request, a menu or a window).
		connect(m_sorting, &SortingDialog::dashboardAction, this, [this](const QString& key)
			{
				auto ask{ [this](const char* jp)
					{
						m_mode->setCurrentIndex(m_mode->findData("local"));
						m_input->setPlainText(I18n::T(jp));
						m_input->setFocus();
						raise();
						activateWindow();
					} };
				if (key == "versions") ask("受信箱フォルダの古い版・コピーを探して");
				else if (key == "empty") ask("受信箱フォルダの空フォルダをごみ箱へ移す計画を作って");
				else if (key == "rules" && m_toolsBtn) { raise(); activateWindow(); m_toolsBtn->showMenu(); }   // never behind the sort window
				else if (key == "content") TriggerLocalIndexRefresh();
				else if (key == "history") OpenHistory();
			});
		connect(m_sorting, &SortingDialog::planRequested, this, [this](const QList<QPair<QString, QString>>& moves)
			{
				SubmitSortingOrganizePlan("move", moves);
			});
		// Tab 2 (Deep Filter / Pipeline) inside the same SortingDialog
		connect(m_sorting, &SortingDialog::pipelinePresetsRequested, this, [this]
			{
				QString err;
				if (!m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))
				{
					if (m_sorting) m_sorting->SetPipelineError(I18n::T("このPC サーバーを起動できません: ") + err);
					return;
				}
				if (!m_localMcp.HasPendingRequest(RequestId::Make(Req::SortingPipeList)))
					m_localMcp.CallTool(RequestId::Make(Req::SortingPipeList), "run_pipeline", QJsonObject{ { "action", "list" } });
			});
		connect(m_sorting, &SortingDialog::pipelineRunRequested, this, [this](const QJsonObject& args)
			{
				QString err;
				if (!m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))
				{
					if (m_sorting) m_sorting->SetPipelineError(I18n::T("このPC サーバーを起動できません: ") + err);
					return;
				}
				if (m_localMcp.HasPendingRequest(RequestId::Make(Req::SortingPipeRun)))
				{
					if (m_sorting) m_sorting->SetPipelineError(I18n::T("前の絞り込みを実行中です。終わってからもう一度お試しください。"));
					return;
				}
				// Direct user action in UI: no content_blind (local PC only).
				m_localMcp.CallTool(RequestId::Make(Req::SortingPipeRun), "run_pipeline", args);
			});
		connect(m_sorting, &SortingDialog::pipelineSaveRequested, this, [this](const QString& runId, const QString& name)
			{
				QString err;
				if (!m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))
				{
					QMessageBox::warning(m_sorting, I18n::T("パイプラインとして保存"), I18n::T("このPC サーバーを起動できません: ") + err);
					return;
				}
				m_localMcp.SavePipeline(RequestId::Make(Req::SortingPipeSave), runId, name);
			});
		connect(m_sorting, &SortingDialog::pipelineExportAllRequested, this, [this](const QString& runId)
			{
				if (OpenPipelineOutputDialog(runId, m_sorting))
				{
					if (m_sorting) m_sorting->close();
					raise();
					activateWindow();
				}
			});
		connect(m_sorting, &SortingDialog::pipelinePlanRequested, this, [this](const QString& operation, const QList<QPair<QString, QString>>& items)
			{
				SubmitSortingOrganizePlan(operation, items);
			});
		connect(m_sorting, &SortingDialog::pipelineBuildWithAiRequested, this, [this](const QString& folder, const QString& want)
			{
				if (Busy())
				{
					if (m_sorting) m_sorting->SetPipelineError(I18n::T("別の処理を実行中です。終わってからもう一度お試しください。"));
					return;
				}
				const QString cleanFolder{ QDir::fromNativeSeparators(folder) };
				const QString prompt{ cleanFolder.isEmpty()
					? (I18n::English()
						? QString("Run run_pipeline across the whole PC (roots: []) with these requirements:\n%1").arg(want)
						: QString("PC 全体（roots: []）に対して run_pipeline を使って、次の条件で絞り込んでください:\n%1").arg(want))
					: (I18n::English()
						? QString("Run run_pipeline on \"%1\" with these requirements:\n%2").arg(cleanFolder, want)
						: QString("「%1」フォルダに対して run_pipeline を使って、次の条件で絞り込んでください:\n%2").arg(cleanFolder, want)) };
				if (m_sorting) m_sorting->close();
				const int localIdx{ m_mode->findData("local") };
				if (localIdx >= 0) m_mode->setCurrentIndex(localIdx);
				raise();
				activateWindow();
				SendPrompt(prompt);
			});
	}
	if (shallowTab) m_sorting->SwitchToQuickSortTab();
	else m_sorting->SwitchToFilterTab();
	if (!folder.isEmpty()) m_sorting->SetFolder(folder, false);
	m_sorting->show();
	m_sorting->raise();
	m_sorting->activateWindow();
	// Load pipeline presets for the default Deep Filter tab AND inbox list for the Quick Sort tab.
	QString err;
	if (m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err) && !m_localMcp.HasPendingRequest(RequestId::Make(Req::SortingPipeList)))
		m_localMcp.CallTool(RequestId::Make(Req::SortingPipeList), "run_pipeline", QJsonObject{ { "action", "list" } });
	RequestSorting();
}

bool ChatWindow::IsLooseFilesRequest(const QString& rest)
{
	static const QRegularExpression loose{ R"(\bloose\b|\bmessy\b|\bunorgani[sz]ed\b|\bunsorted\b|\btidy\b|\bcategori[sz]e\b|\bcategoris|未整理|散らか|ばらばら|バラバラ|整頓|仕分け)",
		QRegularExpression::CaseInsensitiveOption };
	// A named folder, file type or topic keeps the AI path (it narrows or changes the request).
	static const QRegularExpression named{ R"([A-Za-z]:[\\/]|\bdesktop\b|\bdownloads?\b|\bdocuments?\b|\bfolder\b|デスクトップ|ダウンロード|ドキュメント|フォルダ|\.(pdf|xlsx?|docx?|csv|jpg|png|dwg|dxf)\b)",
		QRegularExpression::CaseInsensitiveOption };
	// Fix D: short, generic "organize this PC" requests (no topic, type or folder) take the same fixed path.
	static const QRegularExpression generic{ R"(^\s*(please\s+)?(help\s+me\s+)?(to\s+)?(organi[sz]e|tidy(\s+up)?|clean\s+up|sort(\s+out)?)\s+(this|my|the)\s+(pc|computer|laptop|files)\s*(please)?\s*[.!?]*\s*$)",
		QRegularExpression::CaseInsensitiveOption };
	static const QRegularExpression genericJp{ R"(^\s*(この|私の)?(PC|ＰＣ|パソコン)(の中|全体)?(を)?(整理|片付け|整頓)(して|してください|したい)?[。！!]?\s*$)",
		QRegularExpression::CaseInsensitiveOption };
	if (generic.match(rest).hasMatch() || genericJp.match(rest).hasMatch()) return true;
	return loose.match(rest).hasMatch() && !named.match(rest).hasMatch();
}

void ChatWindow::StartLooseSort(const QString& question)
{
	QString err;
	if (!m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))
	{
		QMessageBox::warning(this, I18n::T("計画作成エラー"), err);
		return;
	}
	Turn nt;
	nt.id = m_nextId++;
	nt.mode = ChatMode::Local;
	nt.provider = m_provider->currentData().toString();
	nt.model = m_model->currentData().toString();
	nt.question = question;
	m_turns.append(nt);
	AddBubbles(m_turns.last());
	UpdateTitle();
	RunLooseSort(m_turns.last());
	RefreshChatList();
	ScrollToBottom();
}

void ChatWindow::RunLooseSort(Turn& t)
{
	QString err;
	if (!m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))
	{
		t.state = TurnState::Error;
		t.error = err;
		Render(t);
		SaveChat();
		SetBusyUi();
		return;
	}
	t.state = TurnState::Done;
	t.answer = I18n::T("未整理ファイル（どのプロジェクトにも属さないファイル）を探しています…");
	Render(t);
	SaveChat();
	m_activeBulkPlanTurnId = t.id;
	SetBusyUi();
	m_localMcp.CallTool(RequestId::Make(Req::LooseSort, t.id), "suggest_sorting", QJsonObject{ { "whole_pc", true }, { "limit", 2000 } });
}

void ChatWindow::HandleLooseSortResult(int turnId, const QJsonObject& payload)
{
	if (turnId != m_activeBulkPlanTurnId) return;   // stopped with ■ or the chat changed
	Turn* t{ Find(turnId) };
	if (!t) { m_activeBulkPlanTurnId = 0; SetBusyUi(); return; }
	const bool en{ TurnIsEnglish(*t) || I18n::English() };
	QMap<QString, QJsonArray> byDest;
	QStringList undecided;
	int loose{ 0 };
	for (const QJsonValue& v : payload.value("items").toArray())
	{
		const QJsonObject o{ v.toObject() };
		if (o.value("is_folder").toBool()) continue;
		loose++;
		const QString dest{ o.value("destination").toString() };
		if (dest.isEmpty()) { if (undecided.size() < 10) undecided << o.value("name").toString(); continue; }
		byDest[dest].append(o.value("path").toString());
	}
	// At most 20 destinations per plan (plan_organize limit): the 20 with the most files.
	QList<QPair<QString, QJsonArray>> dests;
	for (auto it{ byDest.begin() }; it != byDest.end(); ++it) dests.append({ it.key(), it.value() });
	std::sort(dests.begin(), dests.end(), [](const auto& a, const auto& b) { return a.second.size() > b.second.size(); });
	int left{ 0 };
	while (dests.size() > 20) { left += dests.last().second.size(); dests.removeLast(); }
	int planned{ 0 };
	for (const auto& d : dests) planned += d.second.size();
	const int total{ payload.value("total").toInt(loose) };
	t->sources = en
		? QString("Loose = orphan files (not in a project, app, AI model or script folder, not already organized): %1 found, %2 with a clear destination%3.")
			.arg(total).arg(planned).arg(left > 0 ? QString(", %1 more in a next round").arg(left) : QString())
		: QString(I18n::T("未整理 = どのプロジェクト・アプリ・AI モデル・スクリプトフォルダにも属さず、整理済みでもないファイル: %1 件、移動先が明確なもの %2 件%3。"))
			.arg(total).arg(planned).arg(left > 0 ? QString(I18n::T("（ほか %1 件は次回）")).arg(left) : QString());
	// Fix D: one plain line on top of the plan answer: what was searched, found and picked.
	const int filed{ payload.value("skipped_in_own_folder").toInt() };
	t->answerIntro = en
		? QString("I looked for loose files across this PC: files sitting directly in Desktop, Downloads, Documents and your other landing folders "
			"(files inside folders you made, projects and apps are left alone%1). %2 are loose; %3 have a clear destination by file type and are in this move plan. "
			"Nothing moves until you press ✓ Execute.").arg(filed > 0 ? QString(", %1 files skipped").arg(filed) : QString()).arg(total).arg(planned)
		: QString(I18n::T("このPC の未整理ファイル（デスクトップ・ダウンロード・ドキュメントなどの直下にあるファイル）を探しました"
			"（自分で作ったフォルダの中・プロジェクト・アプリは対象外%1）。未整理 %2 件のうち、種類から移動先が明確な %3 件をこの移動計画に入れました。"
			"「✓ 実行する」を押すまで何も移動しません。"))
			.arg(filed > 0 ? QString(I18n::T("、%1 件はスキップ")).arg(filed) : QString()).arg(total).arg(planned);
	if (dests.isEmpty())
	{
		m_activeBulkPlanTurnId = 0;
		QStringList lines;
		lines << t->answerIntro.section(en ? ". " : "。", 0, 0) + (en ? "." : "。");   // fix D: what was searched (first sentence)
		lines << (en ? QString("%1 loose files found; none has a clear destination by file type, so there is no plan.").arg(total)
					 : QString(I18n::T("未整理ファイルは %1 件ありましたが、種類から移動先が明確なものがないため、計画は作成していません。")).arg(total));
		if (!undecided.isEmpty())
			lines << (en ? QString("Needs your decision: ") : QString(I18n::T("判断が必要: "))) + undecided.join(", ");
		t->answer = lines.join("\n");
		Render(*t);
		SaveChat();
		SetBusyUi();
		return;
	}
	QJsonArray buckets;
	for (const auto& d : dests)
		buckets.append(QJsonObject{ { "name", QDir(d.first).dirName().isEmpty() ? d.first : QDir(d.first).dirName() },
			{ "destination_dir", d.first }, { "sources", d.second } });
	t->answer = en ? QString("Building the plan for %1 loose files…").arg(planned) : QString(I18n::T("未整理ファイル %1 件の計画を作成しています…")).arg(planned);
	Render(*t);
	// The plan result comes back on the bulk-plan path, which writes the answer and the what-goes-where summary.
	m_localMcp.CallTool(RequestId::Make(Req::Plan, turnId), "plan_organize", QJsonObject{ { "operation", "move" }, { "buckets", buckets } });
}

void ChatWindow::SubmitSortingOrganizePlan(const QString& operation, const QList<QPair<QString, QString>>& items)
{
	const bool isCopy{ operation == "copy" };
	auto reportErr = [this](const QString& msg)
		{
			if (!m_sorting) return;
			m_sorting->SetStatus(msg);
			m_sorting->SetPipelineBusy(m_localMcp.HasPendingRequest(RequestId::Make(Req::SortingPipeRun)) && !m_sortingPipeStopped, "✖ " + msg);   // a running filter keeps its 停止
		};
	if (Busy())
	{
		reportErr(I18n::T("別の処理を実行中です。終わってからもう一度お試しください。"));
		return;
	}
	// F16: the server may have stopped since the window opened.
	QString startErr;
	if (!m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &startErr))
	{
		reportErr(I18n::T("このPC サーバーを起動できません: ") + startErr);
		return;
	}
	// One bucket per destination folder -> one plan_organize plan, reviewed and executed in the chat.
	QMap<QString, QJsonArray> byDest;
	QStringList order;
	QHash<QString, QString> spelling;   // "D:\\A" and "d:\\a\\" are one folder
	for (const auto& m : items)
	{
		const QString folder{ QDir::toNativeSeparators(QDir::cleanPath(QDir::fromNativeSeparators(SortingDialog::ExpandEnv(m.second)))) };
		QString& dest{ spelling[folder.toLower()] };
		if (dest.isEmpty()) { dest = folder; order << folder; }
		byDest[dest].append(m.first);
	}
	if (order.size() > 20)
	{
		reportErr(QString(I18n::T("✖ 保存先が %1 か所あります。1 つの計画は 20 か所までです。チェックを減らして、何回かに分けてください。")).arg(order.size()));
		return;
	}
	QJsonArray buckets;
	for (const QString& d : order)
		buckets.append(QJsonObject{ { "name", QDir(d).dirName().isEmpty() ? d : QDir(d).dirName() },
			{ "destination_dir", d }, { "sources", byDest[d] } });
	Turn nt;
	nt.id = m_nextId++;
	nt.mode = ChatMode::Local;
	nt.provider = m_provider->currentData().toString();
	nt.model = m_model->currentData().toString();
	nt.state = TurnState::Done;
	nt.question = isCopy
		? QString(I18n::T("（整理画面）%1 件を %2 か所へコピーする計画")).arg(items.size()).arg(order.size())
		: QString(I18n::T("（整理画面）%1 件を %2 か所へ整理する計画")).arg(items.size()).arg(order.size());
	nt.answer = isCopy
		? QString(I18n::T("整理画面で選んだ **%1 件**のコピー計画を作成しています…")).arg(items.size())
		: QString(I18n::T("整理画面で選んだ **%1 件**の移動計画を作成しています…")).arg(items.size());
	m_turns.append(nt);
	AddBubbles(m_turns.last());
	Render(m_turns.last());
	UpdateTitle();
	SaveChat();
	RefreshChatList();
	ScrollToBottom();
	m_activeBulkPlanTurnId = m_turns.last().id;
	SetBusyUi();
	m_localMcp.CallTool(RequestId::Make(Req::Plan, m_turns.last().id), "plan_organize",
		QJsonObject{ { "operation", isCopy ? "copy" : "move" }, { "buckets", buckets } });
	if (m_sorting) m_sorting->close();
	raise();
	activateWindow();
}

void ChatWindow::RequestSorting()
{
	QString err;
	if (!m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))
	{
		if (m_sorting) m_sorting->SetStatus(I18n::T("このPC サーバーを起動できません: ") + err);
		return;
	}
	if (m_localMcp.HasPendingRequest(RequestId::Make(Req::SortingList))) return;   // the reply handler reloads if the choice changed
	// 6.1: the folder chosen in the window (none = the profile's inbox folders) and the subfolder option.
	QJsonObject args;
	if (m_sorting)
	{
		m_sortingReqKey = m_sorting->RequestKey();
		const bool wholePc{ m_sorting->IsWholePc() };
		const QStringList folders{ m_sorting->Folders() };
		if (wholePc) args["whole_pc"] = true;
		else if (!folders.isEmpty()) args["folders"] = QJsonArray::fromStringList(folders);
		if (m_sorting->IncludeSubfolders()) args["include_subfolders"] = true;
		m_sorting->SetStatus(wholePc ? I18n::T("PC 全体の未整理ファイルを読み込み中…")
			: folders.isEmpty() ? I18n::T("受信箱フォルダを読み込み中…") : I18n::T("フォルダを読み込み中…"));
	}
	m_localMcp.CallTool(RequestId::Make(Req::SortingList), "suggest_sorting", args);
	if (!m_localMcp.HasPendingRequest(RequestId::Make(Req::Dashboard))) m_localMcp.CallTool(RequestId::Make(Req::Dashboard), "get_dashboard", QJsonObject{});
}
