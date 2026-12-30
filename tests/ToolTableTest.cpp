// Checklist C2: a new tool needs one line in ToolTable.h, and this test names everything that is still missing for it.
// Usage: ToolTableTest <repository folder>
#include "Check.h"
#include "ToolTable.h"

#include <QCoreApplication>
#include <QDir>
#include <QFile>
#include <QRegularExpression>
#include <QSet>

int main(int argc, char** argv)
{
	QCoreApplication app(argc, argv);
	Check check;
	const QString root{ argc > 1 ? QString::fromLocal8Bit(argv[1]) : QString("../../..") };
	auto read = [&](const QString& rel)
		{
			QFile f(root + "/" + rel);
			const QString s{ f.open(QIODevice::ReadOnly) ? QString::fromUtf8(f.readAll()) : QString() };
			check(!s.isEmpty(), "read " + rel);
			return s;
		};
	const QString jp{ read("src/Prompts.h") }, en{ read("src/PromptsEn.h") }, english{ read("src/i18n_en.inc") };
	const QString local{ read("local_mcp/LocalFiles.Mcp/LocalMcpServer.cs") };
	const QStringList fixtures{ QDir(root + "/tests/fixtures/contentblind").entryList({ "*.json" }) };

	QSet<QString> seen;
	for (const Tools::Info& t : Tools::All)
	{
		const QString name{ t.name }, label{ QString::fromUtf8(t.label) };
		const QRegularExpression word{ "\\b" + name + "\\b" };
		QStringList missing;
		if (seen.contains(name)) missing << "listed twice";
		seen.insert(name);
		if (!label.isEmpty() && !english.contains("{ \"" + label + "\",")) missing << "English label";
		if (t.by == Tools::By::Ai)
		{
			if (!jp.contains(word)) missing << "text in Prompts.h";
			if (!en.contains(word)) missing << "text in PromptsEn.h";
			bool fixture{ false };
			for (const QString& f : fixtures) fixture = fixture || f.contains(name);
			if (!fixture && !(t.flags & Tools::Plan)) missing << "example in tests/fixtures/contentblind";
		}
		if (!local.contains("\"" + name + "\"")) missing << "the server does not have it";
		if (t.rowList && t.by != Tools::By::Ai) missing << "only the AI gives row numbers";
		if ((t.flags & Tools::Writes) && t.by == Tools::By::Ai) missing << "a tool that changes files must never be open to the AI";
		if ((t.flags & Tools::AsksDestination) && !(t.flags & Tools::Plan)) missing << "asks for a folder but makes no plan";
		check(missing.isEmpty(), name + (missing.isEmpty() ? QString() : ": " + missing.join(", ")));
	}
	for (const char* never : { "execute_plan", "undo_operation", "update_references", "save_pipeline" })
		check(!Tools::AiMay(never), QString("only a button may use ") + never);
	check(Tools::AiMay("plan_move") && !Tools::Find("no_such_tool") && !Tools::AiMay("no_such_tool"), "an unknown tool is refused");
	return check.Result();
}
