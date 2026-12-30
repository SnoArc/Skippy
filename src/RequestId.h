#pragma once

// What a tool call was made for. The number that travels with the call (reqId) holds this and the turn it belongs to,
// so a result is told apart in one place: switch (RequestId::Of(reqId).kind).
enum class Req : int
{
	// belong to a turn
	Chat,            // a step of the AI's tool loop (the number is the turn id itself)
	Execute, Undo, References,
	Page,            // another page of the result table
	Plan,            // a plan made by a button
	LooseSort,       // "/sort loose files"
	PipelineRun,
	// belong to the window
	LocalStatus, LocalRefresh, LocalContentRefresh,
	HistoryList, HistoryUndo,
	RulesCheck, TagsList, Dashboard, PipelineSave,
	SortingList, SortingPipeList, SortingPipeRun, SortingPipeSave,
	NamesRead
};

struct RequestId
{
	Req kind{ Req::Chat };
	int turn{ 0 };

	static constexpr int TurnBits{ 24 };   // 16 million turns in one session

	static constexpr int Make(Req kind, int turn = 0) { return ((int)kind << TurnBits) | (turn & ((1 << TurnBits) - 1)); }
	static constexpr RequestId Of(int reqId) { return { (Req)(reqId >> TurnBits), reqId & ((1 << TurnBits) - 1) }; }
};
