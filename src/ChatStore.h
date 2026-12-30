#pragma once
#include "ChatTypes.h"

#include <QDateTime>
#include <QJsonObject>
#include <QList>
#include <QString>

// Persists chats under <AppData>/chats/*.json and maintains a lightweight index.json
// so the sidebar list never parses full chat/OCR files on every refresh.
class ChatStore
{
public:
	struct Entry
	{
		QString id;
		QString title;
		QDateTime created;
		bool unreadable{ false };   // the file is there, but cannot be read (in use, no permission, damaged)
		bool renamed{ false };      // the user's own title: saving the chat keeps it
		QString project;            // Projects.h; empty = none
	};

	struct LoadedChat
	{
		QString error;   // set when the chat could not be read: do not show it as an empty chat, do not save over it
		QString id;
		QDateTime created;
		QString project;
		QList<Turn> turns;
	};

	static QString ChatsDir();
	static QString ChatPath(const QString& id);

	static QList<Entry> ListChats();
	static bool SaveChat(const QString& chatId, const QDateTime& created,   // false: could not be written
		const QList<Turn>& turns, const QString& project = {});
	static bool SetProject(const QString& chatId, const QString& project);   // empty = none. false: the file is in use
	static LoadedChat LoadChat(const QString& chatId, int& nextTurnId);
	static QString ReadTitle(const QString& chatId);
	static QString OwnTitle(const QString& chatId);   // the title the user gave it, or empty
	static bool RenameChat(const QString& chatId, const QString& title);   // empty: the first question again. false: the file is in use
	// Chats with all these words in the title, questions, answers or names of attached files. Unreadable chats stay in the list.
	static QList<Entry> Search(const QString& words);
	static bool DeleteChat(const QString& chatId);   // false: the file is in use and still there
	static void CleanDocCache(const QString& activeAttachCache);

private:
	static QString IndexPath();
	static void UpsertIndex(const Entry& e);
	static void RemoveFromIndex(const QString& chatId);
	static QList<Entry> RebuildIndex();
	static bool WriteChat(const QString& chatId, const QJsonObject& chat);
};
