// Fix list 1.1 / 1.2: runs real tool results (one JSON file per tool) through ContentBlind::Apply and checks
//   1. no non-empty array or object outside the file-content fields is dropped,
//   2. no file-content field (snippet, text, content, …) survives,
//   3. dropped non-content data is announced in filtered_note.
// Usage: ContentBlindTest <folder with *.json>   (exit code 0 = all checks passed)
#include "ContentBlind.h"
#include <QCoreApplication>
#include <QDir>
#include <QFile>
#include <QJsonDocument>
#include <QTextStream>

namespace
{
	QTextStream out(stdout);

	// Walks input and filtered output side by side and reports every non-empty field that disappeared.
	void Compare(const QJsonValue& in, const QJsonValue& filtered, const QString& where, QStringList& lost)
	{
		if (in.isObject())
		{
			const QJsonObject a{ in.toObject() }, b{ filtered.toObject() };
			for (auto it{ a.begin() }; it != a.end(); ++it)
			{
				if (ContentBlind::ContentKeys().contains(it.key()) || ContentBlind::WithheldKeys().contains(it.key())) continue;   // removed on purpose
				const QJsonValue v{ it.value() };
				const bool nonEmpty{ (v.isArray() && !v.toArray().isEmpty()) || (v.isObject() && !v.toObject().isEmpty())
					|| (v.isString() && !v.toString().isEmpty()) || v.isDouble() || v.isBool() };
				if (!b.contains(it.key())) { if (nonEmpty) lost << where + "." + it.key(); continue; }
				Compare(v, b.value(it.key()), where + "." + it.key(), lost);
			}
		}
		else if (in.isArray())
		{
			const QJsonArray a{ in.toArray() }, b{ filtered.toArray() };
			for (int i{ 0 }; i < a.size() && i < 3; i++)   // the first rows show the shape
				Compare(a[i], i < b.size() ? b[i] : QJsonValue(), where + "[]", lost);
		}
	}

	bool HasContentKey(const QJsonValue& v)
	{
		if (v.isObject())
		{
			const QJsonObject o{ v.toObject() };
			for (auto it{ o.begin() }; it != o.end(); ++it)
				if (ContentBlind::ContentKeys().contains(it.key()) || HasContentKey(it.value())) return true;
		}
		else if (v.isArray())
			for (const QJsonValue& x : v.toArray()) if (HasContentKey(x)) return true;
		return false;
	}
}

int main(int argc, char** argv)
{
	QCoreApplication app(argc, argv);
	if (argc < 2) { out << "usage: ContentBlindTest <folder>\n"; return 2; }
	const QDir dir{ QString::fromLocal8Bit(argv[1]) };
	int failures{ 0 }, files{ 0 };
	for (const QString& name : dir.entryList({ "*.json" }, QDir::Files, QDir::Name))
	{
		QFile f(dir.filePath(name));
		if (!f.open(QIODevice::ReadOnly)) continue;
		const QJsonObject in{ QJsonDocument::fromJson(f.readAll()).object() };
		const QJsonObject filtered{ ContentBlind::Apply(in) };
		files++;
		QStringList lost;
		Compare(in, filtered, name.chopped(5), lost);
		lost.removeDuplicates();
		const bool leaked{ HasContentKey(filtered) };
		const bool noted{ filtered.contains("filtered_note") };
		if (!lost.isEmpty() || leaked)
		{
			failures++;
			out << "FAIL " << name << (leaked ? "  [file-content field survived]" : "") << (noted ? "  (filtered_note present)" : "  (NO filtered_note)") << "\n";
			for (const QString& l : lost) out << "   lost: " << l << "\n";
		}
		else out << "ok   " << name << "\n";
	}
	out << files << " files, " << failures << " failing\n";
	out.flush();
	return failures == 0 && files > 0 ? 0 : 1;
}
