// Model lists: reading what the AIs report, following a family to its newest version, and the effort choice.
#include "ModelCatalog.h"
#include <QTextStream>

int main()
{
	QTextStream out(stdout);
	int fails{ 0 };
	auto check = [&](bool ok, const QString& what) { out << (ok ? "ok   " : "FAIL ") << what << "\n"; if (!ok) fails++; };
	using namespace ModelCatalog;

	const QList<Info> g{ ParseGoogle("Fetching available models...\r\n"
		"gemini-5-neon-high\tGemini Neon (High)\r\ngemini-5-neon-low\tGemini Neon (Low)\r\ngemini-5-neon-xhigh\tGemini Neon (XHigh)\r\n"
		"gemini-4-carbon-high\tGemini Carbon (High)\ngemini-4-carbon-medium\tGemini Carbon (Medium)\n"
		"gemini-pro-orchestrator\tOrchestrator (Carbon)\ngemini-flat\tGemini Flat\nclaude-opus-5-5-low\tClaude Opus 5.5 (Low)\n") };
	check(g.size() == 4, QString("Google: 4 models, no orchestrator, no status line (%1)").arg(g.size()));
	check(g[0].id == "gemini-5-neon" && g[0].name == "Gemini Neon" && g[0].efforts == QStringList({ "low", "high", "xhigh" }), "Google: efforts of one model are joined and sorted");
	check(g[2].id == "gemini-flat" && g[2].efforts.isEmpty(), "Google: a model without effort");
	check(Resolve("google", "gemini-4-neon", g).id == "gemini-5-neon", "Google: a removed version moves to the newest of its family");
	check(Resolve("google", "gemini-4-neon-high", g).id == "gemini-5-neon", "Google: an old id with effort too");
	check(Resolve("google", "gemini-4-hydrogen", g).id == "gemini-5-neon", "Google: unknown family -> first in the list");
	check(Resolve("google", "claude-opus-5-1", g).id == "claude-opus-5-5" && Family("google", "claude-sonnet-5-5") == "sonnet", "Google: Claude models keep their family");
	check(EffortFor(g[1], "xhigh") == "high" && EffortFor(g[1], "low") == "medium" && EffortFor(g[1], "") == "high" && EffortFor(g[2], "high").isEmpty(), "effort: nearest lower, else lowest, none when the model has none");
	check(ParseGoogle("Error: not signed in\n").isEmpty(), "Google: an error text gives no list");

	auto m = [](const char* v, const char* n) { return QJsonObject{ { "value", v }, { "displayName", n }, { "description", "d" }, { "supportedEffortLevels", QJsonArray{ "low", "high" } } }; };
	const QList<Info> c{ ParseClaude(QJsonArray{ m("default", "Default"), m("opus", "Opus 6"), m("sonnet", "Sonnet 6"), m("sonnet[1m]", "Sonnet 1M"), m("claude-opus-5-5", "Opus 5.5") }) };
	check(c.size() == 2 && c[0].id == "opus" && c[0].name == "Opus 6", "Claude: only the newest of each family");
	check(Resolve("claude", "claude-opus-5-5", c).id == "opus", "Claude: a saved version id moves to its family");
	check(Resolve("claude", "", c).id == "sonnet" && Resolve("claude", "claude-haiku-5-5", c).id == "sonnet", "Claude: default is Sonnet");
	check(ParseClaude(QJsonArray{ m("default", "Default"), m("claude-x-7", "X 7") }).size() == 1, "Claude: without aliases every model is listed");

	check(ClaudeUpdateDue("2.1.326 (Claude Code)\r\n", "2.1.356\n", 23), "Claude update: an old version is told");
	check(!ClaudeUpdateDue("2.1.326 (Claude Code)", "2.1.356", 13) && !ClaudeUpdateDue("2.1.356 (Claude Code)", "2.1.356", 90)
		&& !ClaudeUpdateDue("2.1.356 (Claude Code)", "2.1.99", 90), "Claude update: not for a recent, the newest or a newer version");
	check(!ClaudeUpdateDue("", "2.1.356", 90) && !ClaudeUpdateDue("2.1.326", "<html>403</html>", 90) && !ClaudeUpdateDue("2.1.326", "", 90),
		"Claude update: nothing without two real version numbers");

	for (const char* prov : { "claude", "google" })
		check(Resolve(prov, "", Builtin(prov)).id == (QString(prov) == "claude" ? "sonnet" : "gemini-4-hydrogen"), QString("built-in default of %1").arg(prov));

	out.flush();
	return fails == 0 ? 0 : 1;
}
