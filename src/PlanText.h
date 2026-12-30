#pragma once
#include <QJsonObject>
#include <QString>

// The answer under a plan card, written by the app from the plan itself (never by the AI). No window: ChatLogicTest.
namespace PlanText
{
	// L2: like the card's button: blocked rows are unchecked automatically, so the plan can still run when only rows
	// (not the plan itself) are blocked.
	bool CanRun(const QJsonObject& plan);
	QString Name(const QJsonObject& plan);   // 移動計画, コピー計画 …

	// A plan the AI asked for. listing: the folder table the user saw last, to say what the plan leaves there (or null).
	// M12: english = the request or the UI is English; the two languages are never mixed.
	QString ChatAnswer(const QJsonObject& plan, bool english, const QJsonObject* listing, const QString& home);
	// BUG-10 / U12: a plan made by a button lives in its own turn; the text says the same as the card.
	QString ButtonAnswer(const QJsonObject& plan, bool en, const QString& intro, const QString& home);
}
