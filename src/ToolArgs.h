#pragma once
#include "ResultTables.h"

// The arguments of a tool call as the server needs them: the AI gives row numbers, the app puts in the exact files
// (the AI never copies a path). No window needed: ChatLogicTest.
namespace ToolArgs
{
	struct Rows
	{
		const QList<Turn>& turns;
		int last;                                   // position of the question being answered
		const ResultTables::RowCache& cache;
		ChatMode mode;
		int generation;                             // このPC server process running now

		bool Find(int number, ResultTables::RowRef* out) const { return ResultTables::Resolve(turns, last, cache, mode, number, out); }
	};

	// Replaces row numbers by files. Returns the text for the AI when a number stands for no file (then nothing is run).
	QString FillRows(const QString& tool, QJsonObject& args, const Rows& rows);

	// A plan without a real destination ("", "<folder>", 保存先): the user has to pick the folder.
	bool NeedsDestination(const QString& tool, const QJsonObject& args);
	// "Documents/X", "デスクトップ\\X" in a destination -> the real folder of this PC.
	struct StandardFolders { QString documents, desktop, downloads, pictures; };
	void FillStandardFolders(QJsonObject& args, const StandardFolders& folders);
}
