#pragma once
#include <QString>
#include <QTextStream>

// The small test programs: one line per check, exit code 1 when one fails.
struct Check
{
	QTextStream out{ stdout };
	int fails{ 0 };

	void operator()(bool ok, const QString& what) { out << (ok ? "ok   " : "FAIL ") << what << Qt::endl; if (!ok) fails++; }
	void Same(const QString& got, const QString& want, const QString& what) { (*this)(got == want, got == want ? what : what + "\n     got:  " + got + "\n     want: " + want); }
	int Result() { out << (fails ? QString("%1 check(s) failed").arg(fails) : QString("all passed")) << Qt::endl; return fails ? 1 : 0; }
};
