#pragma once
#include "I18n.h"

#include <QSettings>
#include <QString>

// The name or nickname the user gave (Settings, first-time setup). Empty = none: nothing is greeted and nothing is sent.
namespace UserName
{
	inline constexpr int MaxLength{ 40 };

	// One line without quotes or control characters, so it stays a name inside the AI's instructions.
	inline QString Clean(const QString& typed)
	{
		QString s;
		for (const QChar c : typed.simplified())
			if ((c.isPrint() || c.isSurrogate()) && c != '"') s += c;
		s = s.trimmed().left(MaxLength);
		if (!s.isEmpty() && s.back().isHighSurrogate()) s.chop(1);   // never half an emoji
		return s.trimmed();
	}

	inline QString Get() { return Clean(QSettings().value("userName").toString()); }

	inline void Set(const QString& typed)
	{
		if (const QString name{ Clean(typed) }; name.isEmpty()) QSettings().remove("userName");
		else QSettings().setValue("userName", name);
	}

	// The part of the AI's instructions that says who it is talking to.
	inline QString Prompt(const QString& name)
	{
		if (name.isEmpty()) return {};
		return QString(I18n::Pick("\n\n【ユーザーの呼び名】ユーザーの名前またはニックネームは \"%1\" です（本人が Skippy の設定で入力）。あいさつなど自然な場面でこの名前で呼んでください。"
			"毎回の回答で呼ぶ必要はありません。名前を聞かれたら、この名前を答えてください。",
			"\n\n[User's name] The user's name or nickname is \"%1\" (they entered it in Skippy). Call them by it where it is natural, such as in a greeting, "
			"not in every reply. If they ask for their name, this is it.")).arg(name);
	}
}
