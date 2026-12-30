#pragma once
#include "ChatTypes.h"

#include <QMap>

// What the AI is told about earlier turns of the chat, and which words of it a cloud AI may see. No window needed:
// ChatLogicTest. "Earlier" always means before the question being answered, also when an old one is tried again.
namespace ChatHistory
{
	int IndexOf(const QList<Turn>& turns, int id);   // position (a retried turn has a new id but keeps its place), or size

	struct Context
	{
		QList<ChatMessage> messages;   // the last 2 answered turns of the same mode
		QStringList notes;             // file operations of this chat, last search, numbered result table
	};
	Context Before(const QList<Turn>& turns, const Turn& t);
	QString SearchContext(const QList<Turn>& turns, int currentTurnId);   // knowledge base: words of the last 2 questions
	// U12: a compact factual line about a turn's plan: action, state, op id, destination and moved paths.
	QString PlanMemory(const Turn& h, int maxPaths);
	bool IsEnglish(const QList<Turn>& turns, const Turn& t);
}
