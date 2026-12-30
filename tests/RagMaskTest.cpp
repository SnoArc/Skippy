// 墨消し: the preview (RagMask.h) must hide the same characters as the search server (RagMask.cs).
// Usage: RagMaskTest <cases.json>   (exit code 0 = all cases passed)
#include "RagMask.h"
#include <QCoreApplication>
#include <QFile>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QTextStream>

int main(int argc, char** argv)
{
	QCoreApplication app(argc, argv);
	QTextStream out(stdout);
	QFile f(app.arguments().value(1));
	if (!f.open(QIODevice::ReadOnly)) { out << "cannot open the cases\n"; return 2; }
	const QJsonArray cases{ QJsonDocument::fromJson(f.readAll()).array() };
	int bad{ 0 };
	for (const QJsonValue& v : cases)
	{
		const QJsonObject o{ v.toObject() };
		QStringList secrets;
		for (const QJsonValue& s : o.value("redactions").toArray()) secrets << s.toString();
		const QString got{ RagMask::Apply(o.value("text").toString(), secrets, o.value("piece").toBool()) };
		if (got == o.value("want").toString()) continue;
		bad++;
		out << "FAIL " << o.value("text").toString() << "\n  got  " << got << "\n  want " << o.value("want").toString() << "\n";
	}
	out << cases.size() << " cases, " << bad << " failed\n";
	return bad == 0 && !cases.isEmpty() ? 0 : 1;
}
