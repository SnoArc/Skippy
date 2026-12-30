#pragma once
#include <QRegularExpression>
#include <QString>

// %USERPROFILE% … as the organization profile may contain them. Every variable is replaced once, and what was put in is not
// looked at again: a % in a value cannot start another variable. A variable that does not exist stays as it is.
inline QString ExpandEnvPath(const QString& path)
{
	static const QRegularExpression var{ "%([^%\\\\/]+)%" };
	QString out;
	qsizetype at{ 0 };   // everything before it is in out
	for (auto m{ var.match(path) }; m.hasMatch(); m = var.match(path, at))
	{
		const QString v{ qEnvironmentVariable(m.captured(1).toUtf8().constData()) };
		const qsizetype to{ v.isEmpty() ? m.capturedEnd() - 1 : m.capturedEnd() };   // the closing % can open the next one
		out += path.mid(at, m.capturedStart() - at) + (v.isEmpty() ? path.mid(m.capturedStart(), to - m.capturedStart()) : v);
		at = to;
	}
	return out + path.mid(at);
}
