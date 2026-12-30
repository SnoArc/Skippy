#pragma once
#include "ChatTypes.h"

#include <QJsonArray>
#include <QList>
#include <QPair>

// Reads what a model wrote: its tool calls and the tags at the end of an answer. No window needed: ChatLogicTest.
namespace ToolCalls
{
	using List = QList<QPair<QString, QJsonObject>>;   // tool name, arguments

	// The tool calls of an answer. Tools that the AI may not use go to rejected.
	List Read(const QString& answer, QStringList* rejected = nullptr);
	// The answer without its ```json {"tool_calls": …} blocks.
	QString WithoutBlocks(QString answer);
	// "Plan created" written in the text (plans exist only through a plan tool).
	bool ClaimsPlan(const QString& answer);
	// The user asked for files to be moved, copied or put somewhere.
	bool AsksTransfer(const QString& question);

	struct Tags
	{
		QJsonArray bestRows;    // [[rows: 4, 1, 6]]: table rows the answer is about, best first
		QStringList choices;    // [[choices: A | B | @browse]]: answer buttons
	};
	// Takes the tags out of the text.
	Tags TakeTags(QString& text);
	// Answer buttons for an answer that asks where to save but has no [[choices: …]] line. Empty = it does not ask that.
	QStringList FolderChoices(const QString& answer, bool english);
}
