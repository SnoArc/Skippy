#pragma once
#include "ChatTypes.h"

#include <QHash>
#include <QMap>

// What the user sees as a table and what the AI gets for the same rows, made from the answer of a tool (no window
// needed: ChatLogicTest). A row keeps one number in the table, for the AI and in the plans made from it.
namespace ResultTables
{
	// One row: its verbatim path plus, for search_local rows, the server snapshot that can address it (snapshot_id +
	// page-relative 1-based index) without round-tripping the display path.
	struct RowRef
	{
		QString path;
		QString snapshotId;
		int snapshotIndex{ 0 };
		int generation{ -1 };   // LocalFiles.Mcp generation that owns snapshotId (-1 = unknown / reloaded chat)
		int turn{ -1 };         // position of the question whose table it is in (set by Resolve)
	};
	using RowMap = QHash<int, RowRef>;      // row number (1-based) -> row
	using RowCache = QHash<int, RowMap>;    // turn id -> its rows

	// Row numbers are never used twice within one turn: the first row's base of the current table, its query (without
	// the page; a later page keeps the base) and the highest number the model has seen.
	struct Numbering
	{
		int rows{ 0 };       // BUG-14: rows already in this turn's (merged) table
		QString kind;        // "files" / "content" / "folder" / a tool name
		int base{ 0 };
		QJsonObject query;
		int maxRow{ 0 };
	};

	// One finished tool call of the AI's loop.
	struct Step
	{
		QString tool;
		QJsonObject args, payload;
		int generation{ -1 };                   // server process that answered
	};

	struct Shown
	{
		QJsonArray aiItems;       // rows of this search for the AI ("_row" = number in a merged table)
		bool nameRows{ false };   // 0 hits in file text: rows found by name instead
		int listBase{ -1 };       // BUG-14: row-number base of this list_folder inside the merged table
		QJsonArray listRows;
	};

	// Puts the rows of this step into results (Turn::nasResults); a tool without rows changes nothing.
	Shown Show(const Step& step, QJsonObject& results, Numbering& n, RowMap& map);
	// The same answer in the short form for the AI, with the row numbers of the table.
	QJsonObject ForAi(const Step& step, const Shown& shown, const QJsonObject& results, const QString& home);

	// Shows results as this step's table: numbers it after every earlier table of the turn and caches its rows.
	void Place(QJsonObject& results, Numbering& n, RowMap& map, int generation, const QString& kind);
	void CacheRows(RowMap& map, int generation, const QJsonObject& results, int indexBase = -1);
	// A row number, using only tables of turns in this mode: the ones of turns[last], else those of the last question
	// before it that has any. Never older ones, whose numbers the user no longer means.
	bool Resolve(const QList<Turn>& turns, int last, const RowCache& cache, ChatMode mode, int number, RowRef* out);

	QJsonObject FromPipeline(const QJsonObject& payload);
	QString Bytes(qint64 bytes);
}
