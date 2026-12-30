#include "NewFiles.h"
#include "AppConfig.h"
#include "PathInside.h"

#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QJsonArray>
#include <QJsonDocument>
#include <QRegularExpression>
#include <QSaveFile>
#include <QSettings>
#include <algorithm>

#include <windows.h>

namespace
{
	constexpr int SettleMinutes{ 5 };   // a file that is still being saved is not news yet

	QString Key(const QString& folder) { return folder.toCaseFolded(); }

	bool OnThisPc(const QString& folder)
	{
		if (folder.size() < 3 || folder[1] != ':') return false;
		const UINT t{ GetDriveTypeW(reinterpret_cast<const wchar_t*>((folder.left(2) + "\\").utf16())) };
		return t == DRIVE_FIXED || t == DRIVE_REMOVABLE;
	}

	QString Fold(const QString& s) { return s.normalized(QString::NormalizationForm_KC).toCaseFolded(); }

	// As RuleMatcher of the file server: the first bucket that takes the file.
	bool Takes(const QJsonObject& rule, const QFileInfo& fi)
	{
		for (const QJsonValue& v : rule.value("buckets").toArray())
		{
			const QJsonObject b{ v.toObject() };
			const QJsonArray exts{ b.value("extensions").toArray() };
			const bool ext{ exts.isEmpty() || std::any_of(exts.begin(), exts.end(), [&](const QJsonValue& e)
				{ QString x{ e.toString() }; if (x.startsWith('.')) x.remove(0, 1); return x.compare(fi.suffix(), Qt::CaseInsensitive) == 0; }) };
			const QString name{ b.value("nameContains").toString() };
			if (ext && (name.isEmpty() || Fold(fi.fileName()).contains(Fold(name)))) return true;
		}
		return false;
	}
}

NewFiles::NewFiles(const QString& stateFile)
	: m_path(stateFile.isEmpty() ? AppConfig::AppDataDir() + "/newfiles.json" : stateFile)
{
	QFile f(m_path);
	if (!f.open(QIODevice::ReadOnly)) return;
	const QJsonObject o{ QJsonDocument::fromJson(f.readAll()).object() };   // damaged: every folder is looked at for the first time again
	for (auto it{ o.begin() }; it != o.end(); ++it)
	{
		QSet<QString>& names{ m_known[it.key()] };
		for (const QJsonValue& v : it.value().toArray()) names << v.toString();
	}
}

void NewFiles::Save() const
{
	QJsonObject o;
	for (auto it{ m_known.begin() }; it != m_known.end(); ++it) o.insert(it.key(), QJsonArray::fromStringList(QStringList(it->begin(), it->end())));
	QSaveFile f(m_path);
	if (f.open(QIODevice::WriteOnly)) { f.write(QJsonDocument(o).toJson(QJsonDocument::Compact)); f.commit(); }
}

// Not hidden and system files, links, shortcuts, lock files and downloads that are not finished.
QStringList NewFiles::NamesIn(const QString& folder, bool* read)
{
	if (read)   // a folder that cannot be read just now is not an empty one
	{
		WIN32_FIND_DATAW d;
		const HANDLE h{ FindFirstFileW(reinterpret_cast<const wchar_t*>((QDir::toNativeSeparators(folder) + "\\*").utf16()), &d) };
		*read = h != INVALID_HANDLE_VALUE || GetLastError() == ERROR_FILE_NOT_FOUND;
		if (h != INVALID_HANDLE_VALUE) FindClose(h);
		if (!*read) return {};
	}
	static const QRegularExpression no{ R"(^~\$|^\.|\.(crdownload|part|partial|download|opdownload|tmp|lnk|url|!qB)$)", QRegularExpression::CaseInsensitiveOption };
	QStringList out;
	for (const QString& n : QDir(folder).entryList(QDir::Files | QDir::NoSymLinks, QDir::NoSort)) if (!no.match(n).hasMatch()) out << n;
	return out;
}

QList<NewFiles::Alert> NewFiles::Look(const QJsonObject& profile, const QStringList& privatePaths, const QDateTime& now)
{
	QStringList folders;
	QHash<QString, QList<QJsonObject>> rules;
	QStringList keepOut{ privatePaths };
	for (const QJsonValue& v : profile.value("neverOrganize").toArray()) keepOut << v.toString();
	auto add = [&](const QString& raw)
		{
			const QString f{ CleanFolder(raw) };
			if (raw.trimmed().isEmpty() || !OnThisPc(f) || PathInside(f, keepOut) || !QFileInfo(f).isDir()) return QString();
			if (!folders.contains(f, Qt::CaseInsensitive)) folders << f;
			return f;
		};
	for (const QJsonValue& v : profile.value("inboxFolders").toArray()) add(v.toString());
	for (const QJsonValue& v : profile.value("rules").toArray())
		if (const QString f{ add(v.toObject().value("source").toString()) }; !f.isEmpty()) rules[Key(f)] << v.toObject();

	QList<Alert> out;
	bool changed{ false };
	for (const QString& folder : folders)
	{
		const QString key{ Key(folder) };
		bool read{ false };
		const QStringList names{ NamesIn(folder, &read) };
		if (!read) continue;
		const QSet<QString> there(names.begin(), names.end());
		if (!m_known.contains(key)) { m_known[key] = there; changed = true; continue; }
		QSet<QString>& known{ m_known[key] };
		const qsizetype before{ known.size() };
		known.intersect(there);   // one that is gone and comes back is new again
		changed = changed || known.size() != before;

		Alert a{ folder, {}, {}, 0 };
		QHash<QString, int> taken;
		for (const QString& n : names)
		{
			if (known.contains(n)) continue;
			const QFileInfo fi(folder + "/" + n);
			const DWORD attrs{ GetFileAttributesW(reinterpret_cast<const wchar_t*>(QDir::toNativeSeparators(fi.filePath()).utf16())) };
			if (attrs == INVALID_FILE_ATTRIBUTES || PathInside(fi.filePath(), privatePaths)) continue;
			if (attrs & (FILE_ATTRIBUTE_OFFLINE | FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS | FILE_ATTRIBUTE_RECALL_ON_OPEN)) continue;   // only in the cloud: the plans leave it alone too
			int wait{ SettleMinutes };
			QStringList by;
			for (const QJsonObject& r : rules.value(key))
				if (Takes(r, fi)) { by << r.value("name").toString(); wait = std::max(wait, r.value("minAgeMinutes").toInt(60)); }
			if (std::max(fi.lastModified(), fi.birthTime()).secsTo(now) < SettleMinutes * 60 || fi.lastModified().secsTo(now) < wait * 60) continue;
			a.names << n;
			for (const QString& r : by) taken[r]++;
		}
		for (auto it{ taken.begin() }; it != taken.end(); ++it) if (*it > a.forRule) { a.forRule = *it; a.rule = it.key(); }
		if (!a.names.isEmpty()) out << a;
	}
	if (changed) Save();
	std::stable_sort(out.begin(), out.end(), [](const Alert& x, const Alert& y) { return x.names.size() > y.names.size(); });
	return out;
}

void NewFiles::Told(const Alert& a)
{
	for (const QString& n : a.names) m_known[Key(a.folder)] << n;
	Save();
}

void NewFiles::BeforeOwnChanges()
{
	m_before.clear();
	for (auto it{ m_known.cbegin() }; it != m_known.cend(); ++it)   // also right after the start, before the first look
	{
		bool read{ false };
		const QStringList names{ NamesIn(it.key(), &read) };
		if (read) m_before[it.key()] = QSet<QString>(names.begin(), names.end());
	}
}

void NewFiles::KnowOwnChanges()
{
	for (auto it{ m_before.cbegin() }; it != m_before.cend(); ++it)
		for (const QString& n : NamesIn(it.key())) if (!it->contains(n)) m_known[it.key()] << n;
	if (!m_before.isEmpty()) Save();
	m_before.clear();
}

bool NewFiles::On() { return QSettings().value("newFileAlerts", true).toBool(); }
void NewFiles::SetOn(bool on) { QSettings().setValue("newFileAlerts", on); }
