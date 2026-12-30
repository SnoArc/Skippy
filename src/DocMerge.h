#pragma once
#include <QList>
#include <QPair>
#include <QString>

// Several attached files as one text. Every page gets a running number and keeps its file and page there:
//   === p.5 (text) — 構造図.pdf p.2 ===
// so two files that both have a "p.1" are never mixed up. One file alone stays as DocReader wrote it.
namespace DocMerge
{
	using Files = QList<QPair<QString, QString>>;   // name, text (also a text that was merged before)
	QString Merge(const Files& files);
	QString Names(const Files& files);              // "意匠図.pdf、構造図.pdf"
}
