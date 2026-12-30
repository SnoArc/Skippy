#pragma once
#include <QDateTime>
#include <QHash>
#include <QJsonObject>
#include <QList>
#include <QSet>
#include <QString>
#include <QStringList>

// New files in the inbox folders and in the folders of the sorting rules: which ones the user was not told about yet.
// Only names are looked at. The files of the first look at a folder count as known, so nobody is told about old ones.
class NewFiles
{
public:
	struct Alert
	{
		QString folder;
		QStringList names;
		QString rule;          // the rule that takes the most of them; empty = none
		int forRule{ 0 };
	};

	explicit NewFiles(const QString& stateFile = {});   // empty: <AppData>/newfiles.json

	// profile: the organization profile (inboxFolders, rules, neverOrganize). Most files first.
	QList<Alert> Look(const QJsonObject& profile, const QStringList& privatePaths, const QDateTime& now = QDateTime::currentDateTime());
	void Told(const Alert& a);        // answered: not mentioned again
	void BeforeOwnChanges();          // Skippy is about to move files …
	void KnowOwnChanges();            // … and has: what came in between is no news, everything else still is

	static bool On();
	static void SetOn(bool on);

private:
	void Save() const;
	static QStringList NamesIn(const QString& folder, bool* read = nullptr);

	QString m_path;
	QHash<QString, QSet<QString>> m_known;    // folder (as Key) -> names
	QHash<QString, QSet<QString>> m_before;   // what was there when Skippy began
};
