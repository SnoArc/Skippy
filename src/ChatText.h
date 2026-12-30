#pragma once
#include <QJsonObject>
#include <QString>

// Small texts of the chat: language of a request, short forms for the log, counts in answers. No window needed: ChatLogicTest.
namespace ChatText
{
	QString Clip(const QString& s, int n);
	QString ToolResultSummary(const QJsonObject& p);   // one log line
	QString FixReportedTotal(const QString& answer, int total);
	QString FormatOpErrors(const QJsonObject& payload);
	bool LooksEnglish(const QString& text);
	bool HasWordLetters(const QString& text);
}
