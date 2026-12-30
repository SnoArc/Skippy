#pragma once
#include <QString>

namespace ToolJson
{
	// 8.13: a tool call whose only fault is missing closing brackets at the end (an answer cut off, or a small
	// model forgetting the last "}") gets them added. Anything else (a wrong bracket, an open string) is left alone.
	inline QString CloseMissingBrackets(const QString& s)
	{
		QString stack;
		bool inString{ false }, escaped{ false };
		for (const QChar c : s)
		{
			if (inString)
			{
				if (escaped) escaped = false;
				else if (c == '\\') escaped = true;
				else if (c == '"') inString = false;
				continue;
			}
			if (c == '"') inString = true;
			else if (c == '{' || c == '[') stack.append(c);
			else if (c == '}' || c == ']')
			{
				if (stack.isEmpty() || stack.back() != (c == '}' ? QChar('{') : QChar('['))) return {};   // wrong bracket
				stack.chop(1);
			}
		}
		if (inString || stack.isEmpty()) return {};
		QString out{ s.trimmed() };
		for (qsizetype i{ stack.size() - 1 }; i >= 0; i--) out += stack[i] == '{' ? '}' : ']';
		return out;
	}
}
