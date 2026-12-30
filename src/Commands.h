#pragma once
#include "I18n.h"

#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QList>
#include <QSettings>
#include <QStringList>

// The commands of the message box: "/find invoice", and the ones the user made ("/jp <text>"). Only what a command is
// and what was typed; ChatWindowCommands.cpp runs them. "/" and the full-width "／" mean the same.
namespace Commands
{
	enum class Id { None, Find, Dupes, Clean, Space, Sort, Tidy, Names, Photos, Similar, Undo, Ask, Remember, Memory, Project, New, Model, Help, Custom };
	enum class Words { None, Optional, Required };   // what may follow the name

	struct Command
	{
		Id id{ Id::None };
		QStringList names;   // without "/": English, Japanese, then other spellings
		QString about;       // one line for the menu
		Words words{ Words::None };
		QString text;        // Custom: the message it stands for

		// The name to show: the one that goes on from what was typed, else the one in the language of the app.
		QString Shown(const QString& typed = {}) const
		{
			const QString own{ names.value(I18n::English() || names.size() < 2 ? 0 : 1) };
			if (own.startsWith(typed, Qt::CaseInsensitive)) return own;
			for (const QString& n : names) if (n.startsWith(typed, Qt::CaseInsensitive)) return n;
			return own;
		}
		bool Is(const QString& name) const { return names.contains(name, Qt::CaseInsensitive); }
	};

	struct Typed
	{
		Command command;     // Id::None = not a command
		QString token, rest; // "/find", "invoice 2026"
		int start{ 0 };      // of the token in the text
	};

	inline constexpr int MaxNameLength{ 24 };
	inline constexpr int MaxTextLength{ 4000 };
	inline const QString Placeholder{ "{text}" };

	inline QList<Command> BuiltIn()
	{
		return {
			{ Id::Find, { "find", "検索" }, I18n::T("ファイルを探す（AI を使いません）: /検索 請求書 2026"), Words::Required, {} },
			{ Id::Dupes, { "dupes", "重複" }, I18n::T("同じ内容のファイルを探す（フォルダ名も指定できます）"), Words::Optional, {} },
			{ Id::Clean, { "clean", "掃除" }, I18n::T("古いインストーラー・一時ファイル・空フォルダを一覧にする"), Words::Optional, {} },
			{ Id::Space, { "space", "容量" }, I18n::T("容量を使っているフォルダとファイルを見る"), Words::Optional, {} },
			{ Id::Sort, { "sort", "整理" }, I18n::T("サブフォルダも含めて探して整理する計画を作る"), Words::Optional, {} },
			{ Id::Tidy, { "tidy", "片付け", "sort-shallow", "整理-直下" }, I18n::T("散らばったファイルだけを片付ける計画を作る"), Words::Optional, {} },
			{ Id::Names, { "names", "名前" }, I18n::T("ファイルの中身から分かりやすい名前を付ける: /名前 ダウンロード"), Words::Optional, {} },
			{ Id::Photos, { "photos", "写真" }, I18n::T("写真を撮影した年と月のフォルダに整理する"), Words::Optional, {} },
			{ Id::Similar, { "similar", "似た写真" }, I18n::T("よく似た写真（連写など）を探す: /似た写真 ピクチャ"), Words::Optional, {} },
			{ Id::Undo, { "undo", "元に戻す" }, I18n::T("最近のファイル操作を開いて元に戻す"), Words::None, {} },
			{ Id::Ask, { "ask", "資料" }, I18n::T("ナレッジベースの資料に質問する"), Words::Required, {} },
			{ Id::Remember, { "remember", "覚えて" }, I18n::T("すべてのチャットで覚えておく: /覚えて 回答は短めが好き"), Words::Required, {} },
			{ Id::Memory, { "memory", "記憶" }, I18n::T("覚えていることを見る・変更する・忘れる"), Words::None, {} },
			{ Id::Project, { "project", "プロジェクト" }, I18n::T("プロジェクトの中で新しいチャットを始める: /プロジェクト 京都旅行"), Words::Optional, {} },
			{ Id::New, { "new", "新規" }, I18n::T("新しいチャットを始める"), Words::None, {} },
			{ Id::Model, { "model", "モデル" }, I18n::T("AI やモデルを切り替える: /モデル google"), Words::Optional, {} },
			{ Id::Help, { "help", "ヘルプ" }, I18n::T("コマンドの一覧と、自分のコマンドの作成"), Words::None, {} },
		};
	}

	// "/JP  " -> "JP"; empty when it cannot be a name (a space, "/" or "\" inside: that would be a path).
	inline QString CleanName(const QString& typed)
	{
		QString s{ typed.trimmed() };
		while (s.startsWith('/') || s.startsWith(QChar(0xFF0F))) s.remove(0, 1);
		if (s.size() > MaxNameLength) return {};
		for (const QChar c : s)
			if (!c.isLetterOrNumber() && c != '-' && c != '_' && !c.isMark()) return {};
		return s;
	}

	inline Command MakeCustom(const QString& name, const QString& text)
	{
		return { Id::Custom, { name }, text.simplified().left(90), text.contains(Placeholder) ? Words::Required : Words::Optional, text };
	}

	inline QList<Command> ParseCustom(const QString& json)
	{
		QList<Command> out;
		const QList<Command> builtIn{ BuiltIn() };
		auto taken = [](const QList<Command>& in, const QString& n) { for (const Command& c : in) if (c.Is(n)) return true; return false; };
		for (const QJsonValue& v : QJsonDocument::fromJson(json.toUtf8()).array())
		{
			const QString name{ CleanName(v.toObject().value("name").toString()) };
			const QString text{ v.toObject().value("text").toString().trimmed().left(MaxTextLength) };
			if (!name.isEmpty() && !text.isEmpty() && !taken(builtIn, name) && !taken(out, name)) out << MakeCustom(name, text);
		}
		return out;
	}

	inline QString ToJson(const QList<Command>& custom)
	{
		QJsonArray a;
		for (const Command& c : custom) a.append(QJsonObject{ { "name", c.names.value(0) }, { "text", c.text } });
		return QString::fromUtf8(QJsonDocument(a).toJson(QJsonDocument::Compact));
	}

	inline QList<Command> Custom() { return ParseCustom(QSettings().value("commands").toString()); }
	inline void SaveCustom(const QList<Command>& custom) { QSettings().setValue("commands", ToJson(custom)); }
	inline QList<Command> All() { return BuiltIn() + Custom(); }

	// "/find invoice" -> the token "/find" and the rest. False when the text does not start with "/".
	inline bool Split(const QString& raw, Typed& out)
	{
		int i{ 0 };
		while (i < raw.size() && raw[i].isSpace()) i++;
		if (i >= raw.size() || (raw[i] != '/' && raw[i] != QChar(0xFF0F))) return false;
		int end{ i };
		while (end < raw.size() && !raw[end].isSpace()) end++;
		out.start = i;
		out.token = raw.mid(i, end - i);
		out.rest = raw.mid(end).trimmed();
		return true;
	}

	inline Typed Parse(const QString& raw, const QList<Command>& all)
	{
		Typed t;
		if (!Split(raw, t)) return t;
		for (const Command& c : all) if (c.Is(t.token.mid(1))) { t.command = c; break; }
		return t;
	}

	// The menu while the name is being typed: "/" = all, "/d" = the ones that start with d. Nothing after the first space.
	inline QList<Command> Matches(const QString& raw, const QList<Command>& all)
	{
		Typed t;
		QList<Command> out;
		if (!Split(raw, t) || raw.size() > t.start + t.token.size()) return out;
		const QString typed{ t.token.mid(1) };
		for (const Command& c : all)
			for (const QString& n : c.names)
				if (n.startsWith(typed, Qt::CaseInsensitive)) { out << c; break; }
		return out;
	}

	// "/sort {text}" is a short form of /sort; "{text}" alone is a message, also when the words begin with "/new".
	inline bool StandsForCommand(const Command& c) { return c.text.startsWith('/') || c.text.startsWith(QChar(0xFF0F)); }

	// The message of the user's own command: the words go where {text} is, else after it.
	inline QString Expand(const Command& c, const QString& rest)
	{
		QString s{ c.text };
		if (s.contains(Placeholder)) return s.replace(Placeholder, rest);
		if (rest.isEmpty()) return s;
		return s + (s.startsWith('/') || s.startsWith(QChar(0xFF0F)) ? " " : "\n\n") + rest;
	}
}
