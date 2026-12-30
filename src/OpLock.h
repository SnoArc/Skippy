#pragma once
#include "AppConfig.h"

#include <QSaveFile>
#include <QDateTime>
#include <QDir>
#include <QFile>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QLockFile>
#include <QSet>
#include <QString>
#include <QStringList>
#include <QThread>
#include <QTimer>
#include <QUuid>

#include <windows.h>

// Cross-window / cross-instance destination lock for UI-only Execute / Undo.
//
// Two このPC operations (LocalFiles.Mcp) — possibly started from two
// Skippy windows or instances — must never run at the same time on overlapping folders. Every running
// Execute / Undo registers the folders it touches (destination root, source folders, item paths) in a
// small per-user registry (AppData/active_ops.json) guarded by a QLockFile. Two operations conflict when
// one registered path equals, or is an ancestor of, a path of the other. Entries of processes that no
// longer exist (crash) or that are older than 24 h are pruned on every acquire, so a stale entry can never
// block forever.
namespace OpLock
{
	inline QString NormalizeKey(const QString& raw)
	{
		QString p{ raw.trimmed() };
		// Masked private placeholders (#P1) and empty values carry no usable location.
		if (p.isEmpty() || p.startsWith('#')) return {};
		p = QDir::cleanPath(QDir::fromNativeSeparators(p)).toLower();
		while (p.size() > 3 && p.endsWith('/')) p.chop(1);
		return p;
	}

	inline bool Overlaps(const QString& a, const QString& b)
	{
		if (a == b) return true;
		auto under = [](const QString& child, const QString& parent)
			{
				return child.startsWith(parent.endsWith('/') ? parent : parent + "/");
			};
		return under(a, b) || under(b, a);
	}

	// Collects the paths an Execute / Undo of this plan touches (both directions, so Undo is covered too).
	inline QStringList PlanPaths(const QJsonObject& plan)
	{
		QSet<QString> keys;
		auto add = [&keys](const QString& p)
			{
				const QString k{ NormalizeKey(p) };
				if (!k.isEmpty()) keys.insert(k);
			};
		add(plan.value("destination_root").toString());
		add(plan.value("destination").toString());
		add(plan.value("destination_dir").toString());
		// LocalFiles.Mcp: every source folder (complete even when items are truncated to 50).
		const QJsonObject breakdown{ plan.value("source_breakdown").toObject() };
		for (auto it{ breakdown.begin() }; it != breakdown.end(); ++it) add(it.key());
		// H16: all_items holds every row when items is cut to 50 (destinations beyond row 50 must be locked too).
		for (const char* key : { "items", "all_items" })
			for (const QJsonValue& v : plan.value(key).toArray())
			{
				const QJsonObject it{ v.toObject() };
				// F3: all_items rows use the compact keys "s" / "d".
				add(it.value("source").toString(it.value("s").toString()));
				add(it.value("destination").toString(it.value("d").toString()));
			}
		return QStringList(keys.begin(), keys.end());
	}

	// L4: process creation time (100 ns ticks), so a reused PID is not mistaken for the lock owner.
	inline qint64 ProcessCreated(HANDLE h)
	{
		FILETIME c{}, e{}, k{}, u{};
		if (!GetProcessTimes(h, &c, &e, &k, &u)) return 0;
		return (static_cast<qint64>(c.dwHighDateTime) << 32) | c.dwLowDateTime;
	}

	inline bool ProcessAlive(qint64 pid, qint64 created = 0)
	{
		if (pid <= 0) return false;
		HANDLE h{ OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, static_cast<DWORD>(pid)) };
		if (!h) return GetLastError() == ERROR_ACCESS_DENIED; // exists but not ours to query
		DWORD code{ 0 };
		bool alive{ GetExitCodeProcess(h, &code) && code == STILL_ACTIVE };
		if (alive && created != 0)
		{
			const qint64 now{ ProcessCreated(h) };
			if (now != 0 && now != created) alive = false;   // same PID, different (newer) process
		}
		CloseHandle(h);
		return alive;
	}

	inline QString RegistryPath() { return AppConfig::AppDataDir() + "/active_ops.json"; }

	// False when the list exists but cannot be read: another window's running operation could be in it.
	inline bool ReadRegistry(QJsonArray& entries)
	{
		QFile f(RegistryPath());
		for (int attempt{ 0 }; !f.open(QIODevice::ReadOnly); attempt++)
		{
			if (!f.exists()) return true;
			if (attempt == 10) return false;
			QThread::msleep(100);   // held by a virus scanner or a backup for a moment
		}
		const QJsonDocument doc{ QJsonDocument::fromJson(f.readAll()) };
		// Damaged: not known what runs. After a day nothing in it would count any more.
		if (!doc.isArray()) return QFileInfo(f).lastModified().secsTo(QDateTime::currentDateTime()) > 24 * 3600;
		entries = doc.array();
		return true;
	}

	inline bool WriteRegistry(const QJsonArray& entries)
	{
		QSaveFile f(RegistryPath());   // M21: atomic replace (the lock registry is shared between windows)
		if (!f.open(QIODevice::WriteOnly)) return false;
		if (f.write(QJsonDocument(entries).toJson(QJsonDocument::Compact)) < 0) return false;
		return f.commit();
	}

	// Registers an operation on `paths`. Returns a non-empty lock id on success; on conflict returns an
	// empty string and fills *error with a user-facing message.
	inline QString Acquire(const QStringList& rawPaths, const QString& label, QString* error)
	{
		// C12: History Undo passes raw Windows paths; normalize like PlanPaths() so Overlaps() can match them.
		QStringList paths;
		for (const QString& p : rawPaths)
		{
			const QString k{ NormalizeKey(p) };
			if (!k.isEmpty() && !paths.contains(k)) paths << k;
		}
		QLockFile guard(AppConfig::AppDataDir() + "/active_ops.lock");
		guard.setStaleLockTime(30000);
		if (!guard.tryLock(5000))
		{
			if (error) *error = "このアプリの別の操作確認が混み合っています。数秒後にもう一度お試しください。\n"
				"(Another operation check of this app is in progress. Please try again in a few seconds.)";
			return {};
		}

		const qint64 now{ QDateTime::currentMSecsSinceEpoch() };
		constexpr qint64 MaxAgeMs{ 24LL * 3600 * 1000 };
		QJsonArray running, kept;
		if (!ReadRegistry(running))
		{
			if (error) *error = "実行中の操作の一覧を読み込めないため、開始しませんでした。少し待ってからもう一度お試しください。\n"
				"(Not started: the list of running operations cannot be read. Please wait a moment and try again.)\n" + QDir::toNativeSeparators(RegistryPath());
			return {};
		}
		for (const QJsonValue& v : std::as_const(running))
		{
			const QJsonObject e{ v.toObject() };
			if (!ProcessAlive(e.value("pid").toInteger(), e.value("pid_created").toInteger()) || now - e.value("started").toInteger() > MaxAgeMs) continue;
			kept.append(e);
		}

		for (const QJsonValue& v : kept)
		{
			const QJsonObject e{ v.toObject() };
			for (const QJsonValue& pv : e.value("paths").toArray())
				for (const QString& mine : paths)
					if (Overlaps(pv.toString(), mine))
					{
						WriteRegistry(kept);
						if (error)
							*error = QString("同じフォルダを対象とする別の操作（%1）が実行中です。完了してからもう一度お試しください。\n"
								"(Another operation (%1) is running on an overlapping folder. Please try again after it finishes.)\n対象: %2")
								.arg(e.value("label").toString(), QDir::toNativeSeparators(pv.toString()));
						return {};
					}
		}

		const QString id{ QUuid::createUuid().toString(QUuid::WithoutBraces) };
		kept.append(QJsonObject{
			{ "id", id },
			{ "pid", static_cast<qint64>(GetCurrentProcessId()) },
			{ "pid_created", ProcessCreated(GetCurrentProcess()) },   // L4
			{ "started", now },
			{ "label", label },
			{ "paths", QJsonArray::fromStringList(paths) }
		});
		if (!WriteRegistry(kept))
		{
			if (error) *error = "操作ロックファイルを書き込めませんでした: " + RegistryPath();
			return {};
		}
		return id;
	}

	inline bool TryRelease(const QString& id, int waitMs)
	{
		QLockFile guard(AppConfig::AppDataDir() + "/active_ops.lock");
		guard.setStaleLockTime(30000);
		QJsonArray running, kept;
		if (!guard.tryLock(waitMs) || !ReadRegistry(running)) return false;
		for (const QJsonValue& v : std::as_const(running))
			if (v.toObject().value("id").toString() != id) kept.append(v);
		return WriteRegistry(kept);
	}

	// This program goes on running, so an entry that stays would block its own folders for a day: it is tried again.
	inline void Release(const QString& id, int triesLeft = 60)
	{
		if (id.isEmpty() || TryRelease(id, triesLeft == 60 ? 5000 : 200) || triesLeft <= 0 || !qApp) return;
		QTimer::singleShot(5000, qApp, [id, triesLeft] { Release(id, triesLeft - 1); });
	}
}
