#pragma once
#include <QDateTime>
#include <QList>
#include <QString>

// Chats that belong together, with instructions and files the AI gets in each of them. One file per project,
// <AppData>/projects/<id>.json, with the text of its files (a copy from when they were added). A chat names its project
// (ChatStore); the id of a deleted project means none.
namespace Projects
{
	inline constexpr int MaxName{ 80 };
	inline constexpr int MaxInstructions{ 4000 };
	inline constexpr int MaxFileText{ 100000 };   // all files together: they go to the AI with every question

	struct File
	{
		QString name, path, text;
		QDateTime modified;            // of the original when it was read
		bool Changed() const;          // the original is newer or older now; false when it cannot be looked at
	};

	struct Project
	{
		QString id;                    // empty: no project
		QString name, instructions;
		QList<File> files;
		bool unreadable{ false };      // the file is there but cannot be read: never saved over

		int TextSize() const;
		QString FileNames() const;
	};

	QString Dir();
	QList<Project> List();             // by name
	Project Get(const QString& id);    // id empty = not there
	bool Save(Project& p);             // gives a new one its id. false: nothing was changed
	bool Remove(const QString& id);

	// For the AI's instructions. withheld: the files exist, but the user's setting keeps their text on this PC.
	QString Prompt(const Project& p, bool withheld);
	// In front of the question. maxTokens (0 = no limit): each file is shortened in proportion; cut tells that it happened.
	QString FilesBlock(const Project& p, int maxTokens = 0, bool* cut = nullptr);
}
