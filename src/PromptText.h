#pragma once
#include <QRegularExpression>
#include <QString>

// Text from files, tools and earlier messages goes to the AI between marks such as <document> … </document>.
namespace PromptText
{
	// The same marks inside that text would end it early and make the rest look like an instruction of the app.
	inline QString Inside(QString text)
	{
		static const QRegularExpression mark{ R"(<(?=\s*/?\s*(?:document|project_files|tool_results|doc_excerpts|source|conversation_memory)\b))", QRegularExpression::CaseInsensitiveOption };
		return text.replace(mark, "&lt;");
	}

	// "=== user ===" at the start of a line separates the messages when a conversation goes out as one text.
	inline QString OneMessage(QString text)
	{
		static const QRegularExpression head{ QString::fromUtf8(R"(^===(?=[ \t]*(?:user|assistant|system|instructions?|システム指示|指示)))"),
			QRegularExpression::MultilineOption | QRegularExpression::CaseInsensitiveOption };
		return text.replace(head, "= ==");
	}
}
