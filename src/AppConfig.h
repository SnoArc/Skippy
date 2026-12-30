#pragma once
#include <QCoreApplication>
#include <QDateTime>
#include <QFile>
#include <QMap>
#include <QTemporaryFile>
#include <QDir>
#include <QFileInfo>
#include <QSettings>
#include <QStandardPaths>
#include <QString>

#include "I18n.h"

// Centralized configuration and path resolution for Skippy.
namespace AppConfig
{
	inline QString FindBackendDir()
	{
		QString appDir{ QCoreApplication::applicationDirPath() };
		const QStringList candidates{
			appDir + "/backend",
			QDir(appDir).filePath("../../../backend"),
			QDir::current().filePath("backend")
		};
		for (const QString& c : candidates)
			if (QFileInfo::exists(c + "/models/multilingual-e5-small/model.onnx"))
				return QDir(c).absolutePath();
		return QDir(appDir).filePath("backend");
	}

	inline QString BackendDir()
	{
		QString saved{ QSettings().value("backendDir").toString().trimmed() };
		if (!saved.isEmpty() && QFileInfo::exists(saved + "/models/multilingual-e5-small/model.onnx")) return saved;
		return FindBackendDir();
	}

	inline QString FindLocalMcpExe()
	{
		QString appDir{ QCoreApplication::applicationDirPath() };
		const QStringList candidates{
			appDir + "/local_mcp/LocalFiles.Mcp.exe",   // installer layout
			appDir + "/LocalFiles.Mcp.exe",
			QDir(appDir).filePath("../../../local_mcp/LocalFiles.Mcp/bin/x64/Release/net472/LocalFiles.Mcp.exe"),
			QDir(appDir).filePath("../../../local_mcp/LocalFiles.Mcp/bin/Release/net472/LocalFiles.Mcp.exe"),
			QDir::current().filePath("local_mcp/LocalFiles.Mcp/bin/x64/Release/net472/LocalFiles.Mcp.exe")
		};
		for (const QString& c : candidates)
			if (!c.isEmpty() && QFileInfo::exists(c)) return QDir::toNativeSeparators(QFileInfo(c).absoluteFilePath());
		return {};
	}

	inline QString LocalMcpExe()
	{
		QString saved{ QSettings().value("localMcpPath").toString().trimmed() };
		if (!saved.isEmpty() && QFileInfo::exists(saved)) return QDir::toNativeSeparators(saved);
		return FindLocalMcpExe();
	}

	inline QString FindRagServerExe()
	{
		QString appDir{ QCoreApplication::applicationDirPath() };
		const QStringList candidates{
			appDir + "/rag/RagServer.exe",   // installer layout
			appDir + "/RagServer.exe",
			QDir(appDir).filePath("../../../local_mcp/RagServer/bin/x64/Release/net472/RagServer.exe"),
			QDir(appDir).filePath("../../../local_mcp/RagServer/bin/Release/net472/RagServer.exe"),
			QDir::current().filePath("local_mcp/RagServer/bin/x64/Release/net472/RagServer.exe"),
			QDir(appDir).filePath("../../../local_mcp/RagServer/bin/x64/Debug/net472/RagServer.exe")
		};
		for (const QString& c : candidates)
			if (!c.isEmpty() && QFileInfo::exists(c)) return QDir::toNativeSeparators(QFileInfo(c).absoluteFilePath());
		return {};
	}

	inline QString RagServerExe()
	{
		return FindRagServerExe();
	}

	inline QString RagServerMissing()
	{
		return I18n::T("ナレッジベースのプログラム（RagServer.exe）が見つかりません。このアプリをインストールし直してください。");
	}

	// Why the knowledge base program did not start.
	inline QString RagStartError(const QString& exe, const QString& error)
	{
		return exe.isEmpty() ? RagServerMissing() : error + "\n" + QDir::toNativeSeparators(exe);
	}

	inline QString ModelsDir()
	{
		QString appDir{ QCoreApplication::applicationDirPath() };
		const QStringList candidates{
			BackendDir() + "/models",
			appDir + "/models",
			QStandardPaths::writableLocation(QStandardPaths::AppDataLocation) + "/models"
		};
		for (const QString& c : candidates)
			if (QFileInfo::exists(c + "/multilingual-e5-small/model.onnx")) return QDir::toNativeSeparators(QDir(c).absolutePath());
		return QDir::toNativeSeparators(BackendDir() + "/models");
	}

	inline QString FindLocalStartupExe()
	{
		QString appDir{ QCoreApplication::applicationDirPath() };
		QString mcpDir{ QFileInfo(LocalMcpExe()).absolutePath() };
		const QStringList candidates{
			appDir + "/LocalFiles.Startup.exe",
			mcpDir + "/LocalFiles.Startup.exe",
			QDir(appDir).filePath("../../../local_mcp/LocalFiles.Startup/bin/x64/Release/net472/LocalFiles.Startup.exe"),
			QDir(appDir).filePath("../../../local_mcp/LocalFiles.Startup/bin/Release/net472/LocalFiles.Startup.exe"),
			QDir::current().filePath("local_mcp/LocalFiles.Startup/bin/x64/Release/net472/LocalFiles.Startup.exe")
		};
		for (const QString& c : candidates)
			if (!c.isEmpty() && QFileInfo::exists(c)) return QDir::toNativeSeparators(QFileInfo(c).absoluteFilePath());
		return {};
	}

	inline QString DrawingOcrExe()
	{
		QString p{ QSettings().value("drawingOcr").toString().trimmed() };
		if (!p.isEmpty() && QFileInfo::exists(p)) return p;
		QString bundled{ QCoreApplication::applicationDirPath() + "/DrawingOcr/DrawingOcr.exe" };
		if (QFileInfo::exists(bundled)) return bundled;
		return {};
	}

	// True when files can be created in dir (Program Files is read-only for normal users). Checked once per folder.
	inline bool IsWritableDir(const QString& dir)
	{
		static QMap<QString, bool> cache;
		if (auto it{ cache.constFind(dir) }; it != cache.constEnd()) return it.value();
		bool ok{ false };
		if (QDir().mkpath(dir))
		{
			QTemporaryFile probe(QDir(dir).filePath("write_probe_XXXXXX.tmp"));
			ok = probe.open();
		}
		cache.insert(dir, ok);
		return ok;
	}

	inline QString SharedRagDir()
	{
		QString d{ QSettings().value("sharedRagDir").toString().trimmed() };
		if (!d.isEmpty()) return d;
		// Review fix 1: installed under Program Files the backend folder is read-only, so the shared knowledge base
		// goes to the user's own data folder (a developer checkout keeps backend/rag_db).
		const QString beside{ BackendDir() + "/rag_db" };
		if (QFileInfo::exists(beside) ? IsWritableDir(beside) : IsWritableDir(BackendDir())) return beside;
		return QStandardPaths::writableLocation(QStandardPaths::AppDataLocation) + "/rag_shared";
	}

	inline QString PersonalRagDir()
	{
		return QStandardPaths::writableLocation(QStandardPaths::AppDataLocation) + "/rag_personal";
	}

	inline QString AppDataDir()
	{
		QString dir{ QStandardPaths::writableLocation(QStandardPaths::AppDataLocation) };
		QDir().mkpath(dir);
		return dir;
	}

	// Appends one timestamped line to nas_debug.log. The log is rotated to nas_debug.old.log once it
	// exceeds ~1 MB, so at most ~2 MB of diagnostics are kept.
	inline void AppendNasDebugLog(const QString& tag, const QString& line)
	{
		constexpr qint64 MaxLogBytes{ 1024 * 1024 };
		const QString path{ AppDataDir() + "/nas_debug.log" };
		if (QFileInfo(path).size() > MaxLogBytes)
		{
			const QString old{ AppDataDir() + "/nas_debug.old.log" };
			QFile::remove(old);
			QFile::rename(path, old);
		}
		QFile f(path);
		if (f.open(QIODevice::Append | QIODevice::Text))
			f.write((QDateTime::currentDateTime().toString("yyyy-MM-dd HH:mm:ss.zzz") + " [" + tag + "] " + line + "\n").toUtf8());
	}
}
