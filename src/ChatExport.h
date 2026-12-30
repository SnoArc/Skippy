#pragma once
#include "ChatTypes.h"

#include <QDateTime>
#include <QList>
#include <QString>

// A chat as a file for people: questions, answers, result lists and what was done. Not the text of attached documents.
namespace ChatExport
{
	enum class Kind { Title, Info, Head, Text, Markdown };   // Text is shown as it is, Markdown is the answer of the AI
	struct Part { Kind kind; QString text; };

	QList<Part> Parts(const QString& title, const QDateTime& created, const QList<Turn>& turns);
	QString OldRecord(const Turn& t);   // the result list and the plan of a turn as text (Turn::oldMode: nothing to press there)
	QString PlainText(const QList<Part>& parts);
	QString FileName(const QString& title);   // without the characters Windows does not allow
	bool WritePdf(const QList<Part>& parts, const QString& path);   // ChatExportPdf.cpp (needs Qt Gui)
}
