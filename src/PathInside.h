#pragma once
#include "EnvPath.h"

#include <QDir>
#include <QFileInfo>
#include <QStringList>

#include <windows.h>

// Where an existing file or folder really is: links and junctions followed (QFileInfo::canonicalFilePath leaves junctions as they are).
inline QString RealPath(const QString& path)
{
	const HANDLE h{ CreateFileW(reinterpret_cast<const wchar_t*>(QDir::toNativeSeparators(path).utf16()), 0, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
		nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, nullptr) };
	if (h == INVALID_HANDLE_VALUE) return {};
	std::wstring to(1024, L'\0');
	DWORD n{ GetFinalPathNameByHandleW(h, to.data(), (DWORD)to.size(), 0) };
	if (n > to.size()) { to.resize(n); n = GetFinalPathNameByHandleW(h, to.data(), (DWORD)to.size(), 0); }
	CloseHandle(h);
	QString s{ QString::fromWCharArray(to.data(), (qsizetype)std::min<size_t>(n, to.size())) };
	if (s.startsWith("\\\\?\\UNC\\")) s = "\\\\" + s.mid(8);
	else if (s.startsWith("\\\\?\\")) s.remove(0, 4);
	return QDir::cleanPath(QDir::fromNativeSeparators(s));
}

// A folder as it is written in the settings: variables, / or \, "..", a drive without \, and without a drive: below the user's folder.
inline QString CleanFolder(const QString& path)
{
	QString p{ QDir::cleanPath(QDir::fromNativeSeparators(ExpandEnvPath(path).trimmed())) };
	if (p.size() == 2 && p[1] == ':') p += '/';
	if (!p.isEmpty() && p != "." && !QDir::isAbsolutePath(p)) p = QDir::cleanPath(QDir::homePath() + "/" + p);
	return p == "." ? QString() : p;
}

// True when path is one of the folders or below one, also through a link (junction) on a drive of this PC.
inline bool PathInside(const QString& path, const QStringList& folders)
{
	auto forms = [](const QString& raw)
		{
			QStringList l;
			const QString p{ CleanFolder(raw) };
			if (p.isEmpty()) return l;
			l << p.toCaseFolded();
			// The nearest folder that exists shows where the path really is. Servers are not asked: they may be off.
			if (p[1] != ':') return l;
			QString have{ p };
			while (have.size() > 3 && !QFileInfo::exists(have)) have = QFileInfo(have).path();
			if (const QString real{ RealPath(have) }; !real.isEmpty()) l << QDir::cleanPath(real + "/" + p.mid(have.size())).toCaseFolded();
			return l;
		};
	auto end = [](const QString& s) { return s.endsWith('/') ? s : s + "/"; };
	const QStringList mine{ forms(path) };
	for (const QString& f : folders)
		for (const QString& theirs : forms(f))
			for (const QString& m : mine)
				if (end(m).startsWith(end(theirs))) return true;
	return false;
}
