// ChatWindow: "/names": better names for files from what is in them (NamesDialog.h).
#include "ChatWindow.h"
#include "AppConfig.h"
#include "Bubble.h"
#include "I18n.h"
#include "NamesDialog.h"

#include <QComboBox>
#include <QDir>
#include <QFileInfo>
#include <QMessageBox>

namespace { constexpr int AskId{ -77 }; }   // minus the run of the window; no turn has a number below 0

QStringList ChatWindow::FilesToName(const QString& folder)
{
	static const QStringList kinds{ "*.pdf", "*.docx", "*.docm", "*.xlsx", "*.xlsm", "*.xls", "*.txt", "*.md", "*.csv", "*.rtf", "*.htm", "*.html", "*.eml",
		"*.jpg", "*.jpeg", "*.png", "*.heic", "*.webp", "*.tif", "*.tiff", "*.bmp" };
	QStringList out;
	for (const QFileInfo& f : QDir(folder).entryInfoList(kinds, QDir::Files | QDir::NoSymLinks, QDir::Time))
		if (!f.fileName().startsWith("~$") && !f.fileName().startsWith('.')) out << f.filePath();
	return out;
}

void ChatWindow::OpenNames(const QStringList& paths)
{
	QStringList files;
	for (const QString& p : paths) if (QFileInfo(p).isFile()) files << p;
	if (files.isEmpty()) { QMessageBox::information(this, I18n::T("中身から名前を付ける"), I18n::T("名前を付けられるファイル（PDF・Word・Excel・テキスト・画像）がありません。")); return; }
	if (Busy()) { QMessageBox::information(this, I18n::T("中身から名前を付ける"), I18n::T("別の処理を実行中です。終わってからもう一度お試しください。")); return; }
	const QString provider{ m_provider->currentData().toString() };
	const bool local{ provider == "llama" };
	NamesDialog dlg(files, m_provider->currentText() + " · " + m_model->currentText(), local,
		local || ContentSendAllowed() ? QString() : I18n::T("ファイルの本文を AI に送る機能はオフになっています。入力欄の横の 🔒 から変更するか、この PC で動く AI を選んでください。"), this);
	m_names = &dlg;
	connect(&dlg, &NamesDialog::readRequested, this, [this, &dlg](int run, const QStringList& some, const QJsonArray& recognized)
		{
			QString err;
			if (!m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err)) { dlg.SetProblem(I18n::T("このPC サーバーを起動できません: ") + err); return; }
			m_localMcp.CallTool(RequestId::Make(Req::NamesRead, run), "read_for_names", { { "paths", QJsonArray::fromStringList(some) }, { "recognized", recognized } });
		});
	connect(&dlg, &NamesDialog::askRequested, this, [this](int run, const QString& system, const QString& question)
		{
			LlmRequest r;
			r.provider = m_provider->currentData().toString();
			r.model = m_model->currentData().toString();
			r.effort = m_effort->currentData().toString();
			r.system = system;
			r.messages.append(ChatMessage{ "user", question });
			r.purpose = I18n::T("名前の提案");
			m_llm.Send(AskId - run, r);
		});
	connect(&dlg, &NamesDialog::stopRequested, this, [this](int run)
		{
			m_llm.Cancel(AskId - run);
			if (const int read{ RequestId::Make(Req::NamesRead, run) }; m_localMcp.HasPendingRequest(read)) m_localMcp.CancelRequest(read);
		});
	connect(&m_llm, &LlmClient::Finished, &dlg, [&dlg](int id, const QString& answer) { if (id == AskId - dlg.Run()) dlg.SetAnswer(answer); });
	connect(&m_llm, &LlmClient::Failed, &dlg, [&dlg](int id, const QString& error) { if (id == AskId - dlg.Run()) dlg.SetProblem(error); });
	const bool plan{ dlg.exec() == QDialog::Accepted };
	m_names = nullptr;
	if (!plan) return;
	QJsonArray renames;
	for (const auto& [path, name] : dlg.Renames()) renames.append(QJsonObject{ { "source", path }, { "new_name", name } });
	StartPlanTurn(QString(I18n::T("（名前を付ける）%1 件の名前を変更する計画")).arg(renames.size()), I18n::T("名前を変更する計画を作成しています…"),
		"plan_rename", { { "renames", renames }, { "preserve_extension", true } });
}

// A plan made by a window: its own message in the chat, with the plan card. Nothing changes before "Execute".
void ChatWindow::StartPlanTurn(const QString& question, const QString& answer, const QString& tool, const QJsonObject& args)
{
	if (Busy()) return;
	QString err;
	if (!m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err)) { QMessageBox::warning(this, I18n::T("計画作成エラー"), err); return; }
	Turn nt;
	nt.id = m_nextId++;
	nt.mode = ChatMode::Local;
	nt.provider = m_provider->currentData().toString();
	nt.model = m_model->currentData().toString();
	nt.state = TurnState::Done;
	nt.question = question;
	nt.answer = answer;
	m_turns.append(nt);
	AddBubbles(m_turns.last());
	Render(m_turns.last());
	UpdateTitle();
	SaveChat();
	RefreshChatList();
	ScrollToBottom();
	m_activeBulkPlanTurnId = m_turns.last().id;
	SetBusyUi();
	m_localMcp.CallTool(RequestId::Make(Req::Plan, m_turns.last().id), tool, args);
}
