// ChatWindow: plan cards: run, stop, undo, update references, page, plans made by buttons, and the history window.
#include "ChatWindow.h"
#include "AppConfig.h"
#include "Bubble.h"
#include "ChatText.h"
#include "HistoryDialog.h"
#include "I18n.h"
#include "OpLock.h"
#include "PlanText.h"

#include <QComboBox>
#include <QDialog>
#include <QDialogButtonBox>
#include <QFileDialog>
#include <QFormLayout>
#include <QHBoxLayout>
#include <QJsonArray>
#include <QJsonObject>
#include <QLabel>
#include <QLineEdit>
#include <QMessageBox>
#include <QPushButton>
#include <QSettings>
#include <QStandardPaths>

using namespace ChatText;

// UI-triggered update_references
void ChatWindow::OnReferencesUpdated(int turnId, const QJsonObject& payload)
{
	ReleaseOpLock(turnId);
	if (Turn* t{ Find(turnId) })
	{
		t->nasRefsState = payload.value("ok").toBool() ? "done" : "error";
		QString note{ payload.value("summary").toString() };
		QStringList extra;
		for (const QJsonValue& v : payload.value("skipped").toArray())
			if (extra.size() < 3) extra << I18n::T("・") + v.toString();
		for (const QJsonValue& v : payload.value("errors").toArray())
			if (extra.size() < 6) extra << "✖ " + v.toString();
		if (!extra.isEmpty()) note += "\n" + extra.join("\n");
		t->nasOpSummary += "\n🔗 " + note;
		Render(*t);
		SaveChat();
	}
	SetBusyUi();
}

void ChatWindow::OnHistoryUndone(const QJsonObject& payload)
{
	const QString opId{ m_historyUndoOpId };
	if (payload.value("needs_permanent_copy_confirm").toBool(false))
	{
		if (QMessageBox::question(m_history ? (QWidget*)m_history : this, I18n::T("大容量コピーの元に戻す確認"),
			payload.value("summary").toString() + I18n::T("\n\n原本と一致確認済みのコピーファイルのみ完全削除して元に戻しますか？")) == QMessageBox::Yes)
		{
			if (QString err; m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))   // it can have stopped during the question
			{
				m_localMcp.UndoOperation(RequestId::Make(Req::HistoryUndo), opId, true);   // still the same Undo: keep the lock
				return;
			}
		}
		m_historyUndoOpId.clear();
		if (!m_historyUndoLock.isEmpty()) { OpLock::Release(m_historyUndoLock); m_historyUndoLock.clear(); }
		if (m_history) { m_history->SetUndoBusy(false); m_history->SetStatus(I18n::T("元に戻すのをやめました。")); }
		SetBusyUi();
		return;
	}
	m_historyUndoOpId.clear();
	if (!m_historyUndoLock.isEmpty()) { OpLock::Release(m_historyUndoLock); m_historyUndoLock.clear(); }
	m_newFiles.KnowOwnChanges();
	if (m_history) m_history->SetUndoBusy(false);
	const bool ok{ payload.value("ok").toBool(payload.value("failed").toInt() == 0 && !payload.value("cancelled").toBool()) };
	m_historyUndoFailed = !ok;
	QString summary{ payload.value("summary").toString(ok ? QString(I18n::T("元に戻しました。")) : QString(I18n::T("元に戻せませんでした。"))) + FormatOpErrors(payload) };
	if (!payload.value("references_summary").toString().isEmpty()) summary += "\n🔗 " + payload.value("references_summary").toString();
	SetBusyUi();
	RefreshLocalIndexBadge();
	CheckRules();
	if (ok)
	{
		// Keep the chat cards in step: a plan card for this operation now shows "undone".
		for (Turn& t : m_turns)
			if (!opId.isEmpty() && t.nasOpId == opId)
			{
				t.nasPlanState = "undone";
				t.nasOpSummary = summary;
				Render(t);
			}
		SaveChat();
	}
	if (m_history)
	{
		m_history->ShowResult((ok ? "✓ " : "✖ ") + summary);
		RequestHistory(m_history->Query());
	}
}

// UI-triggered Bulk Plan (direct MCP query, zero LLM latency)
void ChatWindow::OnButtonPlan(int turnId, const QJsonObject& payload)
{
	if (turnId != m_activeBulkPlanTurnId) return; // stopped with ■ (or chat switched): drop the late result
	m_activeBulkPlanTurnId = 0;
	if (Turn* t{ Find(turnId) })
	{
		t->nasResults.insert("loading", false);
		if (const QJsonObject photos{ payload.value("photos").toObject() }; !photos.isEmpty())
		{
			t->answerIntro = PhotosSummary(photos);
			if (!payload.contains("plan_id"))   // nothing to move
			{
				t->answer = t->answerIntro;
				Render(*t);
				SaveChat();
				ScrollToBottom();
				SetBusyUi();
				return;
			}
		}
		RememberLivePlan(payload);
		// BUG-10/U12: bulk, selection and sweep plans live in their own turn; write its answer from the plan so text and card agree.
		t->answer = PlanText::ButtonAnswer(payload, TurnIsEnglish(*t) || I18n::English(), t->answerIntro, QDir::homePath());
		t->nasPlan = payload;
		t->nasPlanState = "pending";
		t->nasOpId.clear();
		t->nasOpSummary.clear();
		Render(*t);
		SaveChat();
		ScrollToBottom();
	}
	SetBusyUi();
}

// UI-triggered Pagination (direct MCP query, no AI)
void ChatWindow::OnPage(int turnId, const QJsonObject& payload)
{
	if (Turn* t{ Find(turnId) })
	{
		QJsonObject updated{ t->nasResults };
		updated.insert("loading", false);
		updated.remove("page_prev");
		updated.insert("page", payload.value("page").toInt(1));
		updated.insert("page_size", payload.value("page_size").toInt(20));
		updated.insert("page_count", payload.value("page_count").toInt(1));
		updated.insert("total_count", payload.value("total_count").toInt(updated.value("total_count").toInt()));
		updated.insert("elapsed_ms", payload.value("elapsed_ms").toInt(-1));
		updated.insert("items", payload.value("items").toArray());
		// search_local: every page has its own snapshot (page-relative row addressing).
		if (payload.contains("snapshot_id")) updated.insert("snapshot_id", payload.value("snapshot_id").toString());
		t->nasResults = updated;
		CacheNasRows(t->id, t->nasResults);
		Render(*t);
		SaveChat();
	}
}

// UI-triggered ExecutePlan
void ChatWindow::OnExecuted(int turnId, const QJsonObject& payload)
{
	ReleaseOpLock(turnId);
	m_newFiles.KnowOwnChanges();
	if (Turn* t{ Find(turnId) })
	{
		bool cancelled{ payload.value("cancelled").toBool(false) };
		int succeeded{ payload.value("succeeded").toInt() };
		int totalFiles{ payload.value("total_files").toInt() };
		bool ok{ !cancelled && payload.value("failed").toInt() == 0 && succeeded > 0 };
		// A folder copy stopped or failed part-way has succeeded == 0 but files already copied
		// (counted in total_files and recorded in the audit log): keep op_id so 「元に戻す」 stays available.
		t->nasOpId = (succeeded > 0 || totalFiles > 0) ? payload.value("op_id").toString() : QString();
		t->nasOpSummary = payload.value("summary").toString() + FormatOpErrors(payload);
		t->nasPlanState = cancelled ? "cancelled" : (ok ? "done" : "error");
		t->nasEmptied.clear();
		t->nasSwept = false;
		for (const QJsonValue& v : payload.value("emptied_folders").toArray()) t->nasEmptied << v.toString();
		Render(*t);
		SaveChat();
		if (t->mode == ChatMode::Local) RefreshLocalIndexBadge();
	}
	SetBusyUi();
}

// UI-triggered UndoOperation
void ChatWindow::OnUndone(int turnId, const QJsonObject& payload)
{
	const bool asks{ payload.value("needs_permanent_copy_confirm").toBool(false) };
	if (!asks) m_newFiles.KnowOwnChanges();
	if (!Find(turnId)) ReleaseOpLock(turnId);
	if (Turn* t{ Find(turnId) })
	{
		if (asks && t->mode == ChatMode::Local)
		{
			const int tid{ t->id };
			const QString opId{ t->nasOpId };
			const bool yes{ QMessageBox::question(this, I18n::T("大容量コピーの元に戻す確認"),
				payload.value("summary").toString() + I18n::T("\n\n原本と一致確認済みのコピーファイルのみ完全削除して元に戻しますか？")) == QMessageBox::Yes };
			QString err;
			if (yes && Find(tid) && m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))   // it can have stopped during the question
			{
				// Still the same Undo: the op lock stays held.
				m_localMcp.UndoOperation(RequestId::Make(Req::Undo, tid), opId, true);
				return;
			}
			ReleaseOpLock(tid);
			t = Find(tid); // C14: re-resolve after the modal question
			if (!t) { SetBusyUi(); return; }
			// M20: declined: back to the state before the Undo ("cancelled" / "error" stay as they were).
			t->nasPlanState = t->nasStateBeforeUndo.isEmpty() ? QString("done") : t->nasStateBeforeUndo;
			if (!err.isEmpty()) t->nasOpSummary = err;
			Render(*t);
			SetBusyUi();
			return;
		}
		const bool cancelled{ payload.value("cancelled").toBool(false) };
		// Not only the counts: an Undo refused as a whole, or links in other files that could not be put back, can be tried again.
		const bool ok{ payload.value("ok").toBool(true) && payload.value("failed").toInt() == 0 };
		t->nasOpSummary = payload.value("summary").toString() + FormatOpErrors(payload);
		if (payload.value("references_restored").toInt() > 0 || !payload.value("references_summary").toString().isEmpty())
			t->nasOpSummary += "\n🔗 " + payload.value("references_summary").toString();
		// Stopped part-way: the remaining items stay in the audit log, so keep 「元に戻す」 available.
		t->nasPlanState = cancelled ? "cancelled" : ok ? "undone" : "error";
		ReleaseOpLock(t->id);
		Render(*t);
		SaveChat();
		if (t->mode == ChatMode::Local) RefreshLocalIndexBadge();
	}
	SetBusyUi();
}

void ChatWindow::ExecuteNasPlan(int turnId)
{
	Turn* t{ Find(turnId) };
	if (!t || t->nasPlanState != "pending" || Busy()) return;
	QString planId{ t->nasPlan.value("plan_id").toString() };
	if (planId.isEmpty()) return;

	QString err;
	NasMcpClient& mcp{ m_localMcp };
	if (!mcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))
	{
		t->nasPlanState = "error";
		t->nasOpSummary = err;
		Render(*t);
		SaveChat();
		return;
	}
	if (m_livePlans.value(planId, -1) != m_localMcp.Generation())
	{
		// The MCP server was restarted since this plan was made: it no longer knows the plan_id.
		t->nasPlanState = "expired";
		t->nasOpSummary = I18n::T("MCP サーバーが再起動されたため、この計画は期限切れになりました。もう一度計画を作成してください。");
		Render(*t);
		SaveChat();
		return;
	}

	// Never run concurrently with another このPC operation (any window / instance) on overlapping folders.
	if (!AcquireOpLock(*t, I18n::T("実行"))) return;
	t = Find(turnId); // re-resolve after the modal message box path
	if (!t) { ReleaseOpLock(turnId); return; }

	t->nasPlanState = "running";
	Render(*t);
	SetBusyUi();
	// U4: unchecked (and blocked) items of the checkbox tree are left out; the server re-checks them.
	const QList<int> excluded{ (t->mode == ChatMode::Local && t->bot) ? t->bot->PlanExcludedIndices() : QList<int>{} };
	m_newFiles.BeforeOwnChanges();
	mcp.ExecutePlan(RequestId::Make(Req::Execute, turnId), planId, excluded);
}

void ChatWindow::CancelNasPlan(int turnId)
{
	Turn* t{ Find(turnId) };
	if (!t || t->nasPlanState != "pending") return;
	t->nasPlanState = "cancelled";
	t->nasOpId.clear();
	t->nasOpSummary.clear();
	Render(*t);
	SaveChat();
}

void ChatWindow::StopNasOp(int turnId)
{
	Turn* t{ Find(turnId) };
	if (!t || t->nasPlanState != "running") return;
	// The card's ■ 中止 is shown for both Execute and Undo; only one of them is in flight.
	NasMcpClient& mcp{ m_localMcp };
	mcp.CancelRequest(RequestId::Make(Req::Execute, turnId));
	mcp.CancelRequest(RequestId::Make(Req::Undo, turnId));
}

void ChatWindow::UndoNasOp(int turnId)
{
	Turn* t{ Find(turnId) };
	if (!t || (t->nasPlanState != "done" && t->nasPlanState != "cancelled" && t->nasPlanState != "error")
		|| t->nasOpId.isEmpty() || Busy()) return;

	if (QMessageBox::question(this, I18n::T("元に戻す確認"),
		I18n::T("このローカルPC操作を元に戻しますか？\n（移動・名前変更は元へ戻し、未編集のコピーはごみ箱へ移動します）")) != QMessageBox::Yes)
		return;
	t = Find(turnId); // C14: m_turns may have reallocated during the modal dialog
	// F15: and re-check the state: the plan may have been undone / restarted while the question was open.
	if (!t || (t->nasPlanState != "done" && t->nasPlanState != "cancelled" && t->nasPlanState != "error") || t->nasOpId.isEmpty() || Busy()) return;

	QString err;
	NasMcpClient& mcp{ m_localMcp };
	if (!mcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))
	{
		QMessageBox::warning(this, I18n::T("元に戻すエラー"), err);
		return;
	}

	t = Find(turnId); // re-resolve after the modal question
	if (!t) return;
	if (!AcquireOpLock(*t, I18n::T("元に戻す"))) return;
	t = Find(turnId);
	if (!t) { ReleaseOpLock(turnId); return; }

	t->nasStateBeforeUndo = t->nasPlanState;   // M20
	t->nasPlanState = "running";
	Render(*t);
	SetBusyUi();
	m_newFiles.BeforeOwnChanges();
	mcp.UndoOperation(RequestId::Make(Req::Undo, turnId), t->nasOpId);
}

// U9: 操作履歴 window (all chats). Read-only list from the server; Undo goes through the same UI-only token path.
void ChatWindow::OpenHistory()
{
	if (!m_history)
	{
		m_history = new HistoryDialog(this);
		m_history->setAttribute(Qt::WA_DeleteOnClose);
		m_history->SetUndoBusy(!m_historyUndoOpId.isEmpty());   // closed and opened again while an Undo runs
		connect(m_history, &HistoryDialog::searchRequested, this, &ChatWindow::RequestHistory);
		connect(m_history, &HistoryDialog::cancelUndoRequested, this, &ChatWindow::CancelCurrent);
		connect(m_history, &HistoryDialog::undoRequested, this, [this](const QString& opId, const QString& label, const QStringList& paths)
			{
				if (Busy())
				{
					m_history->SetStatus(I18n::T("別の処理を実行中です。終わってからもう一度お試しください。"));
					return;
				}
				if (QMessageBox::question(m_history, I18n::T("操作を元に戻す"),
					QString(I18n::T("次の操作を元に戻しますか？\n\n%1\n\nファイルは元の場所へ戻ります（コピーで作られたファイルはごみ箱へ）。")).arg(label))
					!= QMessageBox::Yes)
					return;
				// H16: the history window may have been closed during the question, and the server may have stopped.
				if (!m_history) return;
				if (Busy())   // something else began during the question
				{
					m_history->SetStatus(I18n::T("別の処理を実行中です。終わってからもう一度お試しください。"));
					return;
				}
				QString startErr;
				if (!m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &startErr))
				{
					m_history->SetStatus(I18n::T("このPC サーバーを起動できません: ") + startErr);
					return;
				}
				// Same cross-window lock as the chat cards, so two windows never work on the same folders at once.
				QString lockErr;
				m_historyUndoLock = OpLock::Acquire(paths, I18n::T("このPC 履歴から元に戻す"), &lockErr);
				if (m_historyUndoLock.isEmpty())
				{
					QMessageBox::warning(m_history, I18n::T("操作の競合 / Operation conflict"), lockErr);
					return;
				}
				if (!m_history) { OpLock::Release(m_historyUndoLock); m_historyUndoLock.clear(); return; }
				m_historyUndoOpId = opId;
				m_historyUndoFailed = false;
				m_history->SetUndoBusy(true);
				m_history->SetStatus(I18n::T("元に戻しています…"));
				SetBusyUi();
				m_newFiles.BeforeOwnChanges();
				m_localMcp.UndoOperation(RequestId::Make(Req::HistoryUndo), opId, false);
			});
	}
	m_history->show();
	m_history->raise();
	m_history->activateWindow();
	RequestHistory(m_history->Query());
}

void ChatWindow::RequestHistory(const QString& query)
{
	if (!m_history) return;
	m_historyQuery = query;
	// First: its "cancelled" is not the answer to the new search.
	if (m_localMcp.HasPendingRequest(RequestId::Make(Req::HistoryList))) m_localMcp.CancelRequest(RequestId::Make(Req::HistoryList));
	if (!m_history) return;
	m_history->StartLoading(query);
	QString err;
	if (!m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err)) { if (m_history) m_history->SetProblem(err); return; }
	m_localMcp.CallTool(RequestId::Make(Req::HistoryList), "list_operations", QJsonObject{ { "query", query }, { "limit", 100 }, { "include_lock_paths", true } });
}

// U9 after-move sweep: a new turn holding a Recycle Bin plan for the folders a move left empty.
void ChatWindow::SweepEmptiedFolders(int turnId)
{
	Turn* src{ Find(turnId) };
	if (!src || src->mode != ChatMode::Local || src->nasEmptied.isEmpty() || src->nasSwept || Busy()) return;
	QString err;
	if (!m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))
	{
		QMessageBox::warning(this, I18n::T("空フォルダの整理"), err);
		return;
	}
	src = Find(turnId);
	if (!src) return;
	const QStringList folders{ src->nasEmptied };
	src->nasSwept = true;
	Render(*src);

	Turn t;
	t.id = m_nextId++;
	t.question = QString(I18n::T("（自動提案）移動で空になったフォルダ %1 件をごみ箱へ")).arg(folders.size());
	t.state = TurnState::Done;
	t.mode = ChatMode::Local;
	t.provider = src->provider;
	t.model = src->model;
	t.answer = QString(I18n::T("移動で空になったフォルダ **%1 件**をごみ箱へ移す計画を作成しています。中身が空のフォルダだけが対象です。")).arg(folders.size());
	m_turns.append(t);
	AddBubbles(m_turns.last());
	Render(m_turns.last());
	SaveChat();
	ScrollToBottom();

	QJsonArray targets;
	for (const QString& f : folders) targets.append(f);
	m_activeBulkPlanTurnId = t.id;
	SetBusyUi();
	m_localMcp.CallTool(RequestId::Make(Req::Plan, t.id), "plan_recycle", QJsonObject{ { "empty_folders_only", true }, { "targets", targets } });
}

void ChatWindow::UpdateNasRefs(int turnId)
{
	Turn* t{ Find(turnId) };
	if (!t || t->mode != ChatMode::Local || t->nasPlanState != "done" || t->nasOpId.isEmpty()
		|| t->nasRefsState == "running" || t->nasRefsState == "done" || Busy()) return;

	if (QMessageBox::question(this, I18n::T("参照の更新"),
		I18n::T("移動前のパスを参照しているファイル・ショートカット・設定を、新しいパスに書き換えますか？\n\n"
		"・書き換える前に、それぞれのバックアップを取ります。\n"
		"・「元に戻す」を押すと、移動と一緒に参照も元に戻ります（その後に編集されたものは戻しません）。\n"
		"・Python の venv は書き換えできないため、作り直しが必要です。")) != QMessageBox::Yes)
		return;
	t = Find(turnId); // C14: m_turns may have reallocated during the modal dialog
	if (!t || t->nasPlanState != "done" || t->nasRefsState == "running" || t->nasRefsState == "done" || Busy()) return;   // F15

	QString err;
	NasMcpClient& mcp{ m_localMcp };
	if (!mcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))
	{
		QMessageBox::warning(this, I18n::T("参照の更新エラー"), err);
		return;
	}
	t = Find(turnId); // re-resolve after the modal question
	if (!t) return;
	if (!AcquireOpLock(*t, I18n::T("参照の更新"))) return;
	t = Find(turnId);
	if (!t) { ReleaseOpLock(turnId); return; }

	t->nasRefsState = "running";
	Render(*t);
	SetBusyUi();
	mcp.UpdateReferences(RequestId::Make(Req::References, turnId), t->nasOpId);
}

void ChatWindow::ChangeNasPage(int turnId, int newPage)
{
	Turn* t{ Find(turnId) };
	if (!t || newPage < 1) return;
	QString tool{ t->nasResults.value("query_tool").toString() };
	if (tool.isEmpty()) return;

	QString err;
	NasMcpClient& mcp{ m_localMcp };
	if (!mcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))
	{
		QMessageBox::warning(this, I18n::T("ページ切替エラー"), err);
		return;
	}

	QJsonObject args{ t->nasResults.value("query_args").toObject() };
	args.insert("page", newPage);
	if (!args.contains("limit")) args.insert("limit", t->nasResults.value("page_size").toInt(20));

	t->nasResults.insert("loading", true);
	// M10: remember the shown page; a failed request puts it back so "#N" keeps matching the rows on screen.
	t->nasResults.insert("page_prev", t->nasResults.value("page").toInt(1));
	t->nasResults.insert("page", newPage);
	Render(*t);
	mcp.CallTool(RequestId::Make(Req::Page, turnId), tool, args);
}

bool ChatWindow::AcquireOpLock(Turn& t, const QString& what)
{
	ReleaseOpLock(t.id);
	QString err;
	const QString label{ I18n::T("このPC ") + what };
	const QString id{ OpLock::Acquire(OpLock::PlanPaths(t.nasPlan), label, &err) };
	if (id.isEmpty())
	{
		QMessageBox::warning(this, I18n::T("操作の競合 / Operation conflict"), err);
		return false;
	}
	m_opLocks.insert(t.id, id);
	return true;
}

void ChatWindow::ReleaseOpLock(int turnId)
{
	const QString id{ m_opLocks.take(turnId) };
	if (!id.isEmpty()) OpLock::Release(id);
}

void ChatWindow::RememberLivePlan(const QJsonObject& plan)
{
	const QString planId{ plan.value("plan_id").toString() };
	if (!planId.isEmpty())
		m_livePlans.insert(planId, m_localMcp.Generation());
}

void ChatWindow::CopyAllNasResults(int turnId)
{
	Turn* t{ Find(turnId) };
	if (!t || Busy()) return;
	if (t->nasResults.value("query_tool").toString() != "search_local") return;
	int total{ t->nasResults.value("total_count").toInt() };
	if (total <= 0) return;

	QDialog dlg(this);
	dlg.setWindowTitle(I18n::T("一致した項目を一括移動／コピー（計画作成）"));
	dlg.resize(560, 240);
	auto* form{ new QFormLayout(&dlg) };
	form->setVerticalSpacing(10);

	auto* info{ new QLabel(QString(I18n::T("現在の検索・絞り込み条件に一致する全 %1 件の実行計画（ドライラン）を作成します。\n"
		"実際のファイル変更は計画テーブルの「✓ 実行する」ボタンを押すまで行われません。")).arg(total)) };
	info->setWordWrap(true);
	form->addRow(info);

	auto* opBox{ new QComboBox };
	opBox->addItem(I18n::T("移動 (Move — 元の場所から整理先へ移動)"), "move");
	opBox->addItem(I18n::T("コピー (Copy — 元のファイルを残して複製)"), "copy");
	form->addRow(I18n::T("操作種別"), opBox);

	QSettings st;
	// U12: no silent Documents\Data default (it once moved a code project there); the user picks.
	auto* destEdit{ new QLineEdit(QDir::toNativeSeparators(st.value(BulkDirKey()).toString())) };
	destEdit->setPlaceholderText(I18n::T("保存先フォルダを入力するか「参照…」で選択してください"));
	auto* browseBtn{ new QPushButton(I18n::T("参照…")) };
	browseBtn->setAutoDefault(false);
	connect(browseBtn, &QPushButton::clicked, &dlg, [&]
		{
			QString d{ QFileDialog::getExistingDirectory(&dlg, I18n::T("保存先フォルダを選択"), destEdit->text()) };
			if (!d.isEmpty()) destEdit->setText(QDir::toNativeSeparators(d));
		});
	auto* destRow{ new QHBoxLayout };
	destRow->addWidget(destEdit, 1);
	destRow->addWidget(browseBtn);
	form->addRow(I18n::T("保存先フォルダ"), destRow);

	auto* groupBox{ new QComboBox };
	groupBox->addItem(I18n::T("振り分けなし（1つのフォルダに保存）"), "none");
	groupBox->addItem(I18n::T("アルファベット／五十音順（A-Z, あ行〜わ行）"), "alpha");
	groupBox->addItem(I18n::T("作成年ごと（2024, 2025…）"), "created_year");
	groupBox->addItem(I18n::T("作成年月ごと（2025-01…）"), "created_year_month");
	groupBox->addItem(I18n::T("更新年ごと（2024, 2025…）"), "modified_year");
	groupBox->addItem(I18n::T("更新年月ごと（2025-01…）"), "modified_year_month");
	groupBox->addItem(I18n::T("ファイル種別ごと（PDF, XLSX…）"), "type");
	groupBox->addItem(I18n::T("年 × 種別ごと（2025/PDF…）"), "year_type");
	groupBox->addItem(I18n::T("プロジェクト種別ごと（Unity, CSharp, Python…）"), "project_type");
	const QString qKind{ t->nasResults.value("query_args").toObject().value("kind").toString() };
	const QString defaultGroup{ qKind == "projects"
		? QString("project_type")
		: st.value("lastBulkGroupBy", "none").toString() };
	int savedGroupIdx{ groupBox->findData(defaultGroup) };
	if (savedGroupIdx >= 0) groupBox->setCurrentIndex(savedGroupIdx);
	form->addRow(I18n::T("フォルダ振り分け"), groupBox);

	auto* conflictBox{ new QComboBox };
	conflictBox->addItem(I18n::T("同名ファイルは自動で連番リネーム（推奨）"), "rename");
	conflictBox->addItem(I18n::T("元のフォルダ構造を保持"), "preserve_folders");
	conflictBox->addItem(I18n::T("内容一致 (SHA-256) の完全重複をスキップ"), "skip_duplicates");
	int savedIdx{ conflictBox->findData(st.value("lastBulkConflictMode", "rename").toString()) };
	if (savedIdx >= 0) conflictBox->setCurrentIndex(savedIdx);
	form->addRow(I18n::T("同名・重複ファイル"), conflictBox);

	auto* btns{ new QDialogButtonBox };
	auto* okBtn{ btns->addButton(I18n::T("計画を作成"), QDialogButtonBox::AcceptRole) };
	okBtn->setDefault(true);
	btns->addButton(I18n::T("キャンセル"), QDialogButtonBox::RejectRole);
	connect(btns, &QDialogButtonBox::accepted, &dlg, &QDialog::accept);
	connect(btns, &QDialogButtonBox::rejected, &dlg, &QDialog::reject);
	form->addRow(btns);

	if (dlg.exec() != QDialog::Accepted) return;
	QString dest{ destEdit->text().trimmed() };
	if (dest.isEmpty()) return;
	QString conflictMode{ conflictBox->currentData().toString() };
	QString groupBy{ groupBox->currentData().toString() };
	QString op{ opBox->currentData().toString() };
	st.setValue(BulkDirKey(), dest);
	st.setValue("lastBulkConflictMode", conflictMode);
	if (qKind != "projects") st.setValue("lastBulkGroupBy", groupBy);
	t = Find(turnId); // C14: m_turns may have reallocated during the modal dialog
	if (!t || Busy()) return;   // F15: something else may have started while the dialog was open

	QString err;
	NasMcpClient& mcp{ m_localMcp };
	if (!mcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))
	{
		QMessageBox::warning(this, I18n::T("一括計画エラー"), err);
		return;
	}

	t = Find(turnId); // re-resolve after the modal dialog
	if (!t || Busy()) return;
	QJsonObject args{ t->nasResults.value("query_args").toObject() };
	args.remove("page");
	args.remove("limit");
	args.insert("conflict_mode", conflictMode);
	args.insert("group_by", groupBy);

	args.insert("operation", op);
	args.insert("destination_dir", dest);
	const QString snapId{ t->nasResults.value("snapshot_id").toString() };
	if (!snapId.isEmpty()) args.insert("snapshot_id", snapId);

	// U12: the plan goes into a NEW turn, so it never overwrites a plan card already shown on the search turn
	// (and the chat history records what the button did).
	Turn nt;
	nt.id = m_nextId++;
	nt.mode = t->mode;
	nt.provider = t->provider;
	nt.model = t->model;
	nt.state = TurnState::Done;
	const QString opJp{ op == "move" ? QString(I18n::T("移動")) : QString(I18n::T("コピー")) };
	nt.question = QString(I18n::T("（ボタン操作）検索結果 %1 件を %2 へ一括%3する計画")).arg(total).arg(QDir::toNativeSeparators(dest), opJp);
	nt.answer = QString(I18n::T("検索結果 **%1 件**の一括%2計画を作成しています…")).arg(total).arg(opJp);
	m_turns.append(nt);
	AddBubbles(m_turns.last());
	Render(m_turns.last());
	SaveChat();
	ScrollToBottom();
	Turn& bt{ m_turns.last() };
	if (bt.bot) bt.bot->SetStatus(I18n::T("対象をスキャンして計画を作成中…（■ ボタンで中止可）"));
	m_activeBulkPlanTurnId = bt.id;
	SetBusyUi();
	mcp.CallTool(RequestId::Make(Req::Plan, bt.id), "plan_local_results", args);
}

void ChatWindow::ActSelectedNasResults(int turnId, const QString& action, QStringList paths)
{
	if (Busy() || paths.isEmpty()) return;
	if (action == "names") { OpenNames(paths); return; }
	const int cnt{ (int)paths.size() };
	Turn* t{ Find(turnId) };
	if (!t) return;
	if (action == "plan_selected")
	{
		if (t->bot) t->bot->ClearSelectedResults();
		QStringList lines;
		for (QString p : paths)
		{
			p.replace('\\', '/');
			lines << ("- " + p);
		}
		const QString prompt{ QString(I18n::T(
			"上の提案と整理プロファイルに沿って、選択した次の %1 件だけを対象にした移動・整理計画を作成してください（未選択の項目は含めないでください。確認の質問はせず、直接 plan_organize または plan_move で計画を作成してください）:\n%2"))
			.arg(cnt).arg(lines.join("\n")) };
		const int localIdx{ m_mode->findData("local") };
		if (localIdx >= 0 && m_mode->currentIndex() != localIdx) m_mode->setCurrentIndex(localIdx);
		SendPrompt(prompt);
		return;
	}

	QString dest;
	if (action == "move" || action == "copy")
	{
		QSettings st;
		QString startDir{ st.value(BulkDirKey()).toString() };
		if (startDir.isEmpty()) startDir = QStandardPaths::writableLocation(QStandardPaths::DocumentsLocation);
		const QString title{ action == "move" ? I18n::T("移動先フォルダを選択") : I18n::T("コピー先フォルダを選択") };
		dest = QFileDialog::getExistingDirectory(this, title, startDir);
		if (dest.isEmpty()) return; // keep the user's checkmarks intact on cancel
		st.setValue(BulkDirKey(), dest);
		t = Find(turnId); // re-resolve after modal dialog
		if (!t || Busy()) return;
	}

	QString err;
	NasMcpClient& mcp{ m_localMcp };
	if (!mcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))
	{
		QMessageBox::warning(this, I18n::T("計画作成エラー"), err);
		return;
	}
	t = Find(turnId);
	if (!t || Busy()) return;

	QString toolName;
	QJsonObject args;
	QJsonArray jsonPaths;
	for (const QString& p : paths) jsonPaths.append(p);

	if (action == "recycle_dups")
	{
		// Grouped duplicate view: the ticked copies, each verified by SHA-256 against a kept original before it moves.
		toolName = "plan_recycle";
		QJsonArray keeps;
		for (const QString& k : m_pendingDupKeeps) keeps.append(k);
		args = QJsonObject{ { "targets", jsonPaths }, { "keep_paths", keeps } };
		m_pendingDupKeeps.clear();
	}
	else if (action == "recycle")
	{
		toolName = "plan_recycle";
		args = QJsonObject{
			{ "targets", jsonPaths },
			{ "allow_build_outputs", true } // explicit user selection in the UI (still Recycle Bin + all safety guards)
		};
	}
	else
	{
		toolName = (action == "move") ? "plan_move" : "plan_copy";
		args = QJsonObject{
			{ "sources", jsonPaths },
			{ "destination_dir", dest },
			{ "group_by", "none" },
			{ "conflict_mode", "rename" }
		};
	}

	if (t->bot) t->bot->ClearSelectedResults();

	Turn nt;
	nt.id = m_nextId++;
	nt.mode = t->mode;
	nt.provider = t->provider;
	nt.model = t->model;
	nt.state = TurnState::Done;
	if (action == "recycle_dups")
	{
		nt.question = QString(I18n::T("（重複）コピー %1 件をごみ箱へ移動する計画")).arg(cnt);
		nt.answer = QString(I18n::T("選択した重複コピー **%1 件**のごみ箱計画を作成しています（原本と同じ内容か再確認します）…")).arg(cnt);
	}
	else if (action == "recycle")
	{
		nt.question = QString(I18n::T("（選択操作）%1 件をごみ箱へ移動する計画")).arg(cnt);
		nt.answer = QString(I18n::T("選択した **%1 件**のごみ箱へ移動する計画を作成しています…")).arg(cnt);
	}
	else
	{
		const QString opJp{ action == "move" ? QString(I18n::T("移動")) : QString(I18n::T("コピー")) };
		nt.question = QString(I18n::T("（選択操作）%1 件を %2 へ%3する計画")).arg(cnt).arg(QDir::toNativeSeparators(dest), opJp);
		nt.answer = QString(I18n::T("選択した **%1 件**の%2計画を作成しています…")).arg(cnt).arg(opJp);
	}
	m_turns.append(nt);
	AddBubbles(m_turns.last());
	Render(m_turns.last());
	SaveChat();
	ScrollToBottom();
	Turn& bt{ m_turns.last() };
	if (bt.bot) bt.bot->SetStatus(I18n::T("選択した項目を確認して計画を作成中…（■ ボタンで中止可）"));
	m_activeBulkPlanTurnId = bt.id;
	SetBusyUi();
	mcp.CallTool(RequestId::Make(Req::Plan, bt.id), toolName, args);
}
