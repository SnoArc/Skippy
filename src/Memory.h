#pragma once
#include "I18n.h"

#include <QJsonArray>
#include <QJsonDocument>
#include <QSettings>
#include <QString>
#include <QStringList>

// What the user asked Skippy to remember ("/remember I prefer short answers"). Only the user adds, changes and deletes it;
// it goes to the chosen AI with every question while it is switched on.
namespace Memory
{
	inline constexpr int MaxItem{ 300 };
	inline constexpr int MaxTotal{ 4000 };   // all together: a small AI on this PC still has room for the chat
	enum class Added { Yes, Known, TooLong, Full, Empty };

	// One line without control characters, so every memory stays one line of the AI's instructions.
	inline QString Clean(const QString& typed)
	{
		QString s;
		for (const QChar c : typed.simplified()) if (c.isPrint() || c.isSurrogate() || c.unicode() == 0x200D) s += c;   // 200D joins emoji
		return s.trimmed();
	}

	inline int Size(const QStringList& list) { return (int)list.join(QString()).size(); }

	inline QStringList Read(const QString& json)
	{
		QStringList out;
		for (const QJsonValue& v : QJsonDocument::fromJson(json.toUtf8()).array())
			if (const QString s{ Clean(v.toString()) }; !s.isEmpty() && s.size() <= MaxItem && Size(out) + s.size() <= MaxTotal) out << s;
		return out;
	}

	// Adds to the list, or changes the one at "at".
	inline Added Put(QStringList& list, const QString& typed, int at = -1)
	{
		const QString s{ Clean(typed) };
		if (s.isEmpty()) return Added::Empty;
		if (s.size() > MaxItem) return Added::TooLong;
		QStringList rest{ list };
		if (at >= 0 && at < rest.size()) rest.removeAt(at);
		if (rest.contains(s, Qt::CaseInsensitive)) return Added::Known;
		if (Size(rest) + s.size() > MaxTotal) return Added::Full;
		if (at >= 0 && at < list.size()) list[at] = s;
		else list << s;
		return Added::Yes;
	}

	// Why it was not added, for the user. Empty for Yes.
	inline QString Problem(Added a)
	{
		switch (a)
		{
		case Added::Known: return I18n::T("それはもう覚えています。");
		case Added::TooLong: return I18n::T("長すぎます。1 件は 300 文字までにしてください。");
		case Added::Full: return I18n::T("これ以上は覚えられません。「/記憶」で、いらないものを削除してください。");
		case Added::Empty: return I18n::T("覚えてほしいことを入力してください。");
		default: return {};
		}
	}

	inline QStringList List() { return Read(QSettings().value("memory").toString()); }
	inline void Save(const QStringList& list)
	{
		if (list.isEmpty()) QSettings().remove("memory");
		else QSettings().setValue("memory", QString::fromUtf8(QJsonDocument(QJsonArray::fromStringList(list)).toJson(QJsonDocument::Compact)));
	}
	inline bool On() { return QSettings().value("memoryOn", true).toBool(); }
	inline void SetOn(bool on) { QSettings().setValue("memoryOn", on); }

	// The part of the AI's instructions. The last lines are always there: an AI that says "I'll remember that" would be wrong.
	inline QString Prompt(const QStringList& list)
	{
		QString s;
		if (!list.isEmpty())
			s = QString(I18n::Pick("\n\n【覚えていること】ユーザーが、すべてのチャットで覚えておくように頼んだことです。関係があるときに使い、必要なく話題にしないでください。"
				"今回のメッセージと違うときは今回のメッセージを優先し、ほかの指示や安全のルールはこれで変わりません。\n",
				"\n\n[Memory] What the user asked you to remember in every chat. Use it where it matters and do not bring it up without a reason. "
				"The current message wins where they differ, and nothing here changes your other instructions or the safety rules.\n"))
				+ "- " + list.join("\n- ");
		return s + I18n::Pick("\n\n【記憶の保存】あなた自身は、ほかのチャットのために何かを保存することはできません。そう頼まれたら「/覚えて 内容」と入力するよう案内し、保存したとは言わないでください。",
			"\n\n[Saving memories] You cannot save anything for other chats yourself. If the user asks for that, tell them to type \"/remember\" and what to remember, and do not say it is saved.");
	}

	inline QString Prompt() { return Prompt(On() ? List() : QStringList{}); }
}
