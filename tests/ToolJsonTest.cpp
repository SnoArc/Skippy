// CloseMissingBrackets repairs a tool call that only lacks closing brackets, and nothing else.
#include "ToolJson.h"
#include <QJsonDocument>
#include <QTextStream>

int main()
{
	QTextStream out(stdout);
	int fails{ 0 };
	auto check = [&](bool ok, const QString& what) { out << (ok ? "ok   " : "FAIL ") << what << "\n"; if (!ok) fails++; };
	auto parses = [](const QString& s) { QJsonParseError e{}; QJsonDocument::fromJson(s.toUtf8(), &e); return e.error == QJsonParseError::NoError; };

	// Real llama output from 7.1 P3: the last "}" is missing.
	const QString p3{ R"({"tool_calls": [{"name": "grep_local_files", "arguments": {"pattern": "import cv2|import torch", "roots": ["~/Documents/Code/Python/Image-processing"], "types": ["PY"], "regex": false, "group_by_project": true}}])" };
	check(!parses(p3), "P3 sample does not parse as it is");
	check(parses(ToolJson::CloseMissingBrackets(p3)), "P3 sample parses after adding the missing brackets");
	// Real llama output from 7.1 P2: brackets in the wrong order ("}]}]}" instead of "}}]}"): must NOT be "repaired".
	const QString p2{ R"({"tool_calls": [{"name": "plan_local_results", "arguments": {"operation": "move", "types": ["PDF"], "to_date": "2026-12-16"}]}]})" };
	check(ToolJson::CloseMissingBrackets(p2).isEmpty(), "P2 sample (wrong bracket) is left alone");
	// Cut off inside a string: left alone.
	check(ToolJson::CloseMissingBrackets(R"({"tool_calls": [{"name": "list_fol)").isEmpty(), "cut inside a string is left alone");
	// Brackets and escaped quotes inside strings do not count.
	const QString inStr{ R"({"a": "x}]\"y", "b": [1, 2)" };
	check(parses(ToolJson::CloseMissingBrackets(inStr)), "brackets and \\\" inside strings are ignored");
	// Already complete: nothing to do.
	check(ToolJson::CloseMissingBrackets(R"({"a": 1})").isEmpty(), "complete JSON returns empty (nothing to repair)");
	out.flush();
	return fails == 0 ? 0 : 1;
}
