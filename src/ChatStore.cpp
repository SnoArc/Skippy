#include "ChatStore.h"
#include "I18n.h"
#include "AppConfig.h"
#include "PlanText.h"

#include <QSaveFile>
#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QJsonArray>
#include <QJsonDocument>
#include <QHash>
#include <QJsonObject>
#include <QRegularExpression>
#include <QSet>
#include <QThread>
#include <algorithm>

QString ChatStore::ChatsDir()
{
	QString dir{ AppConfig::AppDataDir() + "/chats" };
	QDir().mkpath(dir);
	return dir;
}

QString ChatStore::ChatPath(const QString& id)
{
	return ChatsDir() + "/" + id + ".json";
}

QString ChatStore::IndexPath()
{
	return ChatsDir() + "/index.json";
}

namespace
{
	QDateTime ChatCreated(const QJsonObject& o, const QFileInfo& fi)
	{
		QDateTime t{ QDateTime::fromString(o.value("created").toString(), Qt::ISODate) };
		if (!t.isValid()) t = fi.birthTime();
		if (!t.isValid()) t = fi.lastModified();
		return t;
	}

	enum class Read { Ok, Missing, Failed };

	// One chat file. Failed = it exists but cannot be read; that is never the same as an empty chat.
	Read ReadChat(const QString& path, QJsonObject& chat)
	{
		QFile f(path);
		for (int attempt{ 0 }; !f.open(QIODevice::ReadOnly); attempt++)
		{
			if (!f.exists()) return Read::Missing;
			if (attempt == 3) return Read::Failed;
			QThread::msleep(50);   // held by a virus scanner or a backup for a moment
		}
		const QJsonDocument doc{ QJsonDocument::fromJson(f.readAll()) };
		if (f.error() != QFileDevice::NoError || !doc.object().value("turns").isArray()) return Read::Failed;
		chat = doc.object();
		return Read::Ok;
	}

	QString FirstQuestion(const QString& question) { return question.simplified().left(80); }

	QString TitleOf(const QJsonObject& chat)
	{
		const QString title{ chat.value("title").toString() };
		return title.isEmpty() ? FirstQuestion(chat.value("turns").toArray().first().toObject().value("question").toString()) : title;
	}

	// Full-width and half-width letters, capitals and small letters count as the same.
	QString Folded(const QString& s) { return s.normalized(QString::NormalizationForm_KC).toCaseFolded(); }

	ChatStore::Entry Unreadable(const QString& id, const QDateTime& created)
	{
		return { id, I18n::T("（読み込めないチャット）"), created, true };
	}

	void WriteIndex(const QString& path, const QList<ChatStore::Entry>& entries)
	{
		QJsonArray arr;
		for (const ChatStore::Entry& e : entries)
		{
			QJsonObject o{
				{ "id", e.id },
				{ "title", e.unreadable ? QString() : e.title },   // no title: read again the next time
				{ "created", e.created.toString(Qt::ISODate) }
			};
			if (e.renamed) o.insert("renamed", true);
			if (!e.project.isEmpty()) o.insert("project", e.project);
			arr.append(o);
		}
		// M21: write to a temp file and swap it in, so a crash mid-write never leaves an empty / cut index.
		QSaveFile f(path);
		if (f.open(QIODevice::WriteOnly))
		{
			f.write(QJsonDocument(QJsonObject{ { "chats", arr } }).toJson(QJsonDocument::Compact));
			f.commit();
		}
	}
}

QList<ChatStore::Entry> ChatStore::RebuildIndex()
{
	QList<Entry> entries;
	for (const QFileInfo& fi : QDir(ChatsDir()).entryInfoList({ "*.json" }, QDir::Files))
	{
		if (fi.fileName() == "index.json") continue;
		QJsonObject o;
		const Read read{ ReadChat(fi.filePath(), o) };
		if (read == Read::Failed) entries << Unreadable(fi.completeBaseName(), ChatCreated({}, fi));   // still listed
		else if (!o.value("turns").toArray().isEmpty()) entries << Entry{ fi.completeBaseName(), TitleOf(o), ChatCreated(o, fi), false, o.value("renamed").toBool(), o.value("project").toString() };
	}
	std::sort(entries.begin(), entries.end(), [](const Entry& a, const Entry& b) { return a.created > b.created; });
	WriteIndex(IndexPath(), entries);
	return entries;
}

QList<ChatStore::Entry> ChatStore::ListChats()
{
	QFile f(IndexPath());
	if (!f.open(QIODevice::ReadOnly)) return RebuildIndex();
	QJsonObject root{ QJsonDocument::fromJson(f.readAll()).object() };
	if (!root.contains("chats")) return RebuildIndex();

	QList<Entry> entries;
	bool dirty{ false };
	for (const QJsonValue& v : root.value("chats").toArray())
	{
		QJsonObject o{ v.toObject() };
		QString id{ o.value("id").toString() };
		if (id.isEmpty() || !QFileInfo::exists(ChatPath(id))) { dirty = true; continue; }
		Entry e{ id, o.value("title").toString(), QDateTime::fromString(o.value("created").toString(), Qt::ISODate), false, o.value("renamed").toBool(), o.value("project").toString() };
		if (e.title.isEmpty())   // could not be read the last time
		{
			QJsonObject chat;
			if (ReadChat(ChatPath(id), chat) == Read::Ok) { e.title = TitleOf(chat); e.renamed = chat.value("renamed").toBool(); e.created = ChatCreated(chat, QFileInfo(ChatPath(id))); e.project = chat.value("project").toString(); dirty = true; }
			else e = Unreadable(id, e.created);
		}
		entries << e;
	}
	std::sort(entries.begin(), entries.end(), [](const Entry& a, const Entry& b) { return a.created > b.created; });
	if (dirty) WriteIndex(IndexPath(), entries);
	return entries;
}

void ChatStore::UpsertIndex(const Entry& e)
{
	QList<Entry> entries{ ListChats() };
	bool found{ false };
	for (Entry& x : entries)
	{
		if (x.id == e.id) { x = e; found = true; break; }
	}
	if (!found) entries << e;
	std::sort(entries.begin(), entries.end(), [](const Entry& a, const Entry& b) { return a.created > b.created; });
	WriteIndex(IndexPath(), entries);
}

void ChatStore::RemoveFromIndex(const QString& chatId)
{
	QList<Entry> entries{ ListChats() };
	entries.erase(std::remove_if(entries.begin(), entries.end(),
		[&](const Entry& e) { return e.id == chatId; }), entries.end());
	WriteIndex(IndexPath(), entries);
}

bool ChatStore::SaveChat(const QString& chatId, const QDateTime& created,
	const QList<Turn>& turns, const QString& project)
{
	if (chatId.isEmpty() || turns.isEmpty()) return true;
	QJsonArray arr;
	for (const Turn& t : turns)
	{
		arr.append(QJsonObject{
			{ "question", t.question },
			{ "answer", t.answer },
			{ "choices", QJsonArray::fromStringList(t.choices) },   // E3: the answer buttons come back with the chat
			{ "thinking", t.thinking },
			{ "activity", t.activity.right(60000) },
			{ "info", t.info },
			{ "sources", t.sources },
			{ "error", t.error },
			{ "state", TurnStateToString(t.state) },
			{ "mode", t.oldMode.isEmpty() ? ChatModeToString(t.mode) : t.oldMode },
			{ "provider", t.provider },
			{ "model", t.model },
			{ "effort", t.effort },
			{ "docName", t.docName },
			{ "docText", t.docText },
			{ "docCache", t.docCache },
			{ "nasResults", [&t]
				{
					QJsonObject r{ t.nasResults };
					if (r.contains("page_prev")) r.insert("page", r.take("page_prev"));   // the other page is not there yet: "#N" belongs to the rows shown
					if (r.value("loading").toBool()) r.remove("loading");
					return r;
				}() },
			{ "nasPlan", [&t] { QJsonObject p{ t.nasPlan }; if (t.nasPlanState != "pending") p.remove("all_items"); return p; }() }, // H15: a pending plan keeps its tree (and blocked-item exclusions)
			{ "nasPlanState", t.nasPlanState },
			{ "nasOpId", t.nasOpId },
			{ "nasOpSummary", t.nasOpSummary },
			{ "nasRefsState", t.nasRefsState },
			{ "nasEmptied", QJsonArray::fromStringList(t.nasEmptied) },
			{ "nasSwept", t.nasSwept },
			{ "retryArgs", t.retryArgs }
		});
		if (!t.projectFiles.isEmpty())
		{
			QJsonObject o{ arr.last().toObject() };
			o.insert("projectFiles", t.projectFiles);
			arr[arr.size() - 1] = o;
		}
		if (!t.shown.isEmpty())
		{
			QJsonObject o{ arr.last().toObject() };
			o.insert("shown", t.shown);
			arr[arr.size() - 1] = o;
		}
	}
	const QString own{ OwnTitle(chatId) };
	const QString title{ own.isEmpty() ? FirstQuestion(turns.first().question) : own };
	QDateTime ts{ created.isValid() ? created : QDateTime::currentDateTime() };
	QJsonObject chat{
		{ "title", title },
		{ "turns", arr },
		{ "created", ts.toString(Qt::ISODate) }
	};
	if (!own.isEmpty()) chat.insert("renamed", true);
	if (!project.isEmpty()) chat.insert("project", project);
	if (!WriteChat(chatId, chat)) return false;
	UpsertIndex(Entry{ chatId, title, ts, false, !own.isEmpty(), project });
	return true;
}

bool ChatStore::SetProject(const QString& chatId, const QString& project)
{
	QJsonObject chat;
	const Read read{ ReadChat(ChatPath(chatId), chat) };
	if (read == Read::Missing) return true;   // a new chat without a question yet: SaveChat writes it later
	if (read != Read::Ok) return false;
	if (project.isEmpty()) chat.remove("project");
	else chat.insert("project", project);
	if (!WriteChat(chatId, chat)) return false;
	UpsertIndex(Entry{ chatId, TitleOf(chat), ChatCreated(chat, QFileInfo(ChatPath(chatId))), false, chat.value("renamed").toBool(), project });
	return true;
}

bool ChatStore::WriteChat(const QString& chatId, const QJsonObject& chat)
{
	QSaveFile f(ChatPath(chatId));   // M21: atomic replace (a crash mid-write lost the whole chat)
	return f.open(QIODevice::WriteOnly) && f.write(QJsonDocument(chat).toJson()) >= 0 && f.commit();
}

QString ChatStore::OwnTitle(const QString& chatId)
{
	for (const Entry& e : ListChats())
		if (e.id == chatId) return e.renamed ? e.title : QString();
	return {};
}

bool ChatStore::RenameChat(const QString& chatId, const QString& given)
{
	QJsonObject chat;
	if (ReadChat(ChatPath(chatId), chat) != Read::Ok) return false;
	const QString title{ given.simplified().left(200) };
	chat.remove("title");
	chat.remove("renamed");
	const QString shown{ title.isEmpty() ? TitleOf(chat) : title };
	chat.insert("title", shown);
	if (!title.isEmpty()) chat.insert("renamed", true);
	if (!WriteChat(chatId, chat)) return false;
	UpsertIndex(Entry{ chatId, shown, ChatCreated(chat, QFileInfo(ChatPath(chatId))), false, !title.isEmpty(), chat.value("project").toString() });
	return true;
}

QList<ChatStore::Entry> ChatStore::Search(const QString& words)
{
	const QStringList wanted{ Folded(words).split(QRegularExpression("\\s+"), Qt::SkipEmptyParts) };
	const QList<Entry> all{ ListChats() };
	if (wanted.isEmpty()) return all;

	struct Seen { QDateTime changed; qint64 size; QString text; };
	static QHash<QString, Seen> seen;   // a chat is read again only when its file has changed
	QList<Entry> out;
	for (Entry e : all)
	{
		const QFileInfo fi(ChatPath(e.id));
		Seen& s{ seen[e.id] };
		if (s.changed != fi.lastModified() || s.size != fi.size() || !s.changed.isValid())
		{
			QJsonObject chat;
			if (ReadChat(fi.filePath(), chat) != Read::Ok)   // it may be the one: shown, not left out silently
			{
				seen.remove(e.id);
				e.unreadable = true;
				out << e;
				continue;
			}
			QStringList text;
			for (const QJsonValue& v : chat.value("turns").toArray())
			{
				const QJsonObject t{ v.toObject() };
				for (const char* key : { "question", "answer", "docName", "nasOpSummary" }) text << t.value(key).toString();
			}
			s = Seen{ fi.lastModified(), fi.size(), Folded(text.join('\n')) };
		}
		const QString title{ Folded(e.title) };
		if (std::all_of(wanted.cbegin(), wanted.cend(), [&](const QString& w) { return title.contains(w) || s.text.contains(w); })) out << e;
	}
	return out;
}

ChatStore::LoadedChat ChatStore::LoadChat(const QString& chatId, int& nextTurnId)
{
	LoadedChat out;
	out.id = chatId;
	QJsonObject chat;
	const Read read{ ReadChat(ChatPath(chatId), chat) };
	if (read != Read::Ok)
	{
		out.error = QString(read == Read::Missing ? I18n::T("このチャットのファイルが見つかりません。\n%1")
			: I18n::T("このチャットを読み込めませんでした。ほかのソフトが使用中か、ファイルが壊れています。\n少し待ってからもう一度開いてください。ファイルはそのまま残っています。\n\n%1"))
			.arg(QDir::toNativeSeparators(ChatPath(chatId)));
		return out;
	}
	out.created = ChatCreated(chat, QFileInfo(ChatPath(chatId)));
	out.project = chat.value("project").toString();

	for (const QJsonValue& v : chat.value("turns").toArray())
	{
		QJsonObject o{ v.toObject() };
		Turn t;
		t.id = nextTurnId++;
		t.question = o.value("question").toString();
		t.answer = o.value("answer").toString();
		for (const QJsonValue& x : o.value("choices").toArray()) t.choices << x.toString();
		t.thinking = o.value("thinking").toString();
		t.activity = o.value("activity").toString();
		t.info = o.value("info").toString();
		t.sources = o.value("sources").toString();
		t.error = o.value("error").toString();
		t.state = TurnStateFromString(o.value("state").toString());
		// Old chats: modes that no longer exist open as normal chat, and "copilot" stays as the name of who answered
		// (Send and Retry always use the AI that is selected now).
		const QString mode{ o.value("mode").toString("nas") };
		t.mode = ChatModeFromString(mode);
		if (mode == "nas" || mode == "estimate") t.oldMode = mode;
		t.provider = o.value("provider").toString("copilot");
		t.model = o.value("model").toString();
		t.effort = o.value("effort").toString("medium");
		t.docName = o.value("docName").toString();
		t.docText = o.value("docText").toString();
		t.docCache = o.value("docCache").toString();
		t.projectFiles = o.value("projectFiles").toString();
		t.shown = o.value("shown").toString();
		t.nasResults = o.value("nasResults").toObject();
		t.nasPlan = o.value("nasPlan").toObject();
		t.nasPlanState = o.value("nasPlanState").toString();
		t.nasOpId = o.value("nasOpId").toString();
		t.nasOpSummary = o.value("nasOpSummary").toString();
		t.nasRefsState = o.value("nasRefsState").toString();
		for (const auto& v : o.value("nasEmptied").toArray()) t.nasEmptied << v.toString();
		t.nasSwept = o.value("nasSwept").toBool();
		t.retryArgs = o.value("retryArgs").toObject();
		if (t.nasRefsState == "running") t.nasRefsState = "error";
		// MCP plans live only in the server's memory and vanish on restart: a saved "pending" plan can
		// never be executed again. ChatWindow revives it only if it was created by the still-running server.
		if (t.nasPlanState == "running")
		{
			t.nasPlanState = "error";
			if (t.nasOpSummary.isEmpty()) t.nasOpSummary = I18n::T("アプリ終了により処理が中断されました。");
		}
		// BUG-17: a plan that could never run (can_execute = false) keeps its "実行不可" card instead of
		// being reported as "expired by restart".
		else if (t.nasPlanState == "pending" && PlanText::CanRun(t.nasPlan))
		{
			t.nasPlanState = "expired";
			t.nasOpSummary = I18n::T("この計画はアプリ再起動により期限切れになりました。もう一度計画を作成してください。");
		}

		if (t.state == TurnState::Searching || t.state == TurnState::Waiting)
		{
			t.state = TurnState::Error;
			t.error = I18n::T("アプリ終了により処理が中断されました。「再試行」を押してやり直してください。");
		}
		out.turns.append(t);
	}
	return out;
}

QString ChatStore::ReadTitle(const QString& chatId)
{
	for (const Entry& e : ListChats())
		if (e.id == chatId) return e.title;
	return {};
}

bool ChatStore::DeleteChat(const QString& chatId)
{
	QStringList caches;
	QJsonObject chat;
	ReadChat(ChatPath(chatId), chat);   // unreadable: CleanDocCache removes its files at a later start
	for (const QJsonValue& v : chat.value("turns").toArray())
	{
		caches << v.toObject().value("docCache").toString().split('|', Qt::SkipEmptyParts);
	}
	if (!QFile::remove(ChatPath(chatId)) && QFileInfo::exists(ChatPath(chatId))) return false;
	RemoveFromIndex(chatId);

	QString docs{ QDir(AppConfig::AppDataDir() + "/docs").absolutePath() };
	for (const QString& c : caches)
		if (QFileInfo(c).absolutePath().compare(docs, Qt::CaseInsensitive) == 0) QFile::remove(c);
	return true;
}

void ChatStore::CleanDocCache(const QString& activeAttachCache)
{
	QSet<QString> used;
	for (const QFileInfo& fi : QDir(ChatsDir()).entryInfoList({ "*.json" }, QDir::Files))
	{
		if (fi.fileName() == "index.json") continue;
		QJsonObject chat;
		if (ReadChat(fi.filePath(), chat) == Read::Failed) return;   // unknown which files it still uses: remove nothing this time
		for (const QJsonValue& v : chat.value("turns").toArray())
			for (const QString& c : v.toObject().value("docCache").toString().split('|', Qt::SkipEmptyParts)) used << QFileInfo(c).fileName().toLower();
	}
	QDir docs(AppConfig::AppDataDir() + "/docs");
	QDateTime cutoff{ QDateTime::currentDateTime().addSecs(-3600) };
	for (const QFileInfo& fi : docs.entryInfoList({ "*.ocr.json" }, QDir::Files))
	{
		if (!used.contains(fi.fileName().toLower()) && fi.lastModified() < cutoff && fi.absoluteFilePath() != activeAttachCache)
			QFile::remove(fi.absoluteFilePath());
	}
}
