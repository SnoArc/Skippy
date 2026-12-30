#pragma once
#include <QJsonObject>
#include <QString>
#include <QStringList>
#include <QJsonArray>
#include <algorithm>

class Bubble;

enum class TurnState
{
	Searching,
	Waiting,
	Done,
	NoRag,
	Error,
	Cancelled
};

enum class ChatMode
{
	Local,
	Rag,
	Normal
};

struct ChatMessage
{
	QString role;   // "user" | "assistant"
	QString text;
};

inline QString TurnStateToString(TurnState s)
{
	switch (s)
	{
	case TurnState::Searching: return "searching";
	case TurnState::Waiting:   return "waiting";
	case TurnState::Done:      return "done";
	case TurnState::NoRag:     return "norag";
	case TurnState::Error:     return "error";
	case TurnState::Cancelled: return "cancelled";
	}
	return "error";
}

inline TurnState TurnStateFromString(const QString& s)
{
	if (s == "searching") return TurnState::Searching;
	if (s == "waiting")   return TurnState::Waiting;
	if (s == "done")      return TurnState::Done;
	if (s == "norag")     return TurnState::NoRag;
	if (s == "cancelled") return TurnState::Cancelled;
	return TurnState::Error;
}

inline QString ChatModeToString(ChatMode m)
{
	switch (m)
	{
	case ChatMode::Local:  return "local";
	case ChatMode::Normal: return "normal";
	case ChatMode::Rag:    return "rag";
	}
	return "normal";
}

inline ChatMode ChatModeFromString(const QString& s)
{
	if (s == "local")  return ChatMode::Local;
	if (s == "rag")    return ChatMode::Rag;
	return ChatMode::Normal;
}

// Rows in front of the first shown row of a result table: "#N" = ResultRowOffset + position (1-based).
// row_base: when one answer used several result tables, each later table continues the numbering, so a number the
// AI saw always means one file.
inline int ResultRowOffset(const QJsonObject& results)
{
	const int page{ std::max(1, results.value("page").toInt(1)) };
	const int pageSize{ std::max(1, results.value("page_size").toInt((int)results.value("items").toArray().size())) };
	return results.value("row_base").toInt() + (page - 1) * pageSize;
}

struct Turn
{
	int id{ 0 };
	QString question, answer, thinking, info, sources, error;
	QString answerIntro;   // fix D: one line written before an app-made plan answer (what was searched / found / picked)
	QStringList choices;   // answer buttons from the AI's [[choices: …]] tag (where to save / folder name); "@browse", "@type" are special
	TurnState state{ TurnState::Searching };
	ChatMode mode{ ChatMode::Normal };
	QString oldMode;               // "nas" | "estimate": a turn of a mode that no longer exists. Read-only: its table and plan are shown as text
	QString provider{ "claude" };  // "claude" (Claude Code CLI) | "google" (Antigravity CLI / Gemini) | "llama" (this PC); old chats: also "copilot"
	QString model;                 // Google: model id; Claude: family alias (newest version); llama: file name
	QString effort{ "medium" };    // Google: "low" | "medium" | "high" | "xhigh"; Claude: "low".."max"
	QString docName, docText, docCache;   // 添付資料: several files are one text (DocMerge); docCache: their paths with "|" between
	QString projectFiles;          // names of the project's files whose text went to the AI with this question
	QString shown;                 // old chats only: the text shown in place of answer (which holds JSON there)

	// このPC (MCP) の検索結果テーブル・計画・承認・Undo 状態。The names "nas…" are kept: saved chats use them.
	QJsonObject nasResults;        // search_local / list_folder … の構造化結果（テーブル表示用）
	QJsonObject nasPlan;           // plan_copy / plan_move / plan_create_folder の結果
	QString nasPlanState;          // "" | "pending" | "running" | "done" | "cancelled" | "undone" | "error"
	QString nasOpId;               // execute_plan が返した op_id (元に戻す用)
	QString nasOpSummary;          // 完了／取消メッセージ
	QString nasStateBeforeUndo;    // M20: "done" / "cancelled" / "error" before an Undo started (restored if it fails)
	QString nasRefsState;          // 参照の更新: "" | "running" | "done" | "error"
	QStringList nasEmptied;        // after-move sweep: source folders the run left empty
	bool nasSwept{ false };
	QJsonObject retryArgs;         // pipeline turn or "/" command (no AI): the arguments ("_tool": another tool than run_pipeline), so 再試行 repeats the run
	int nasStep{ 0 };              // ツールループ回数 (1..6)
	QString activity;              // 思考・動作ログ: steps, tool calls/results, retries (saved)
	QString liveThinking, liveText; // current LLM step while streaming (not saved)

	const QString& AnswerText() const { return shown.isEmpty() ? answer : shown; }

	Bubble* user{ nullptr };
	Bubble* bot{ nullptr };
};
