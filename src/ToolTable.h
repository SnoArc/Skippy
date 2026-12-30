#pragma once
#include <QHash>
#include <QString>

// Every tool of LocalFiles.Mcp, one line per tool. A new tool needs its line here, its text in Prompts.h and PromptsEn.h
// and an example result in tests/fixtures/contentblind (what a cloud AI may see of it: ContentBlind.h); ToolTableTest
// fails when one of them is missing.
namespace Tools
{
	enum class By { Ui, Ai };   // who may call it; Ui = only the program itself, never the AI
	enum class Speed { Quick, Slow, Streaming };   // how long Skippy waits: 45 s, 3 min, 3 min without any progress
	enum Flag
	{
		Plan = 1,             // makes a plan card (nothing changes until ✓ 実行する)
		Transfer = 2,         // the plan moves or copies files into a folder
		AsksDestination = 4,  // without a real destination the user picks the folder
		OneRow = 8,           // works on one path: a row number is allowed instead
		ItemRows = 16,        // its rows are sent to the AI in the short form with row numbers
		Analysis = 32,        // its result is shortened by ToolResultCompact::CompactAnalysisPayload
		BlindArgument = 64,   // the server is told when the AI may not see file text
		Writes = 128          // changes files: never cut off when a server is restarted
	};

	struct Info
	{
		const char* name;
		const char* label;      // Japanese; English through I18n
		By by;
		Speed speed;
		int flags;
		const char* rowList;    // the argument that gets the paths of the row numbers
	};

	inline constexpr Info All[]{
		{ "list_folder", "フォルダ一覧取得", By::Ai, Speed::Quick, OneRow, nullptr },
		{ "get_file_info", "ファイル確認", By::Ai, Speed::Quick, OneRow, nullptr },
		{ "list_recent_operations", "操作履歴確認", By::Ai, Speed::Quick, 0, nullptr },
		{ "plan_copy", "コピー計画作成", By::Ai, Speed::Quick, Plan | Transfer | AsksDestination, "sources" },
		{ "search_local", "このPC 検索", By::Ai, Speed::Quick, ItemRows, nullptr },
		{ "search_local_content", "このPC 本文検索", By::Ai, Speed::Quick, ItemRows, nullptr },
		{ "get_local_index_status", "インデックス確認", By::Ai, Speed::Quick, 0, nullptr },
		{ "read_text_preview", "テキストプレビュー", By::Ai, Speed::Quick, OneRow | BlindArgument, nullptr },
		{ "plan_local_results", "一括移動／コピー計画作成", By::Ai, Speed::Streaming, Plan | Transfer | AsksDestination, nullptr },
		{ "plan_move", "移動計画作成", By::Ai, Speed::Quick, Plan | Transfer | AsksDestination, "sources" },
		{ "plan_organize", "まとめて整理（計画）", By::Ai, Speed::Slow, Plan | Transfer, nullptr },
		{ "plan_create_folder", "フォルダ作成計画", By::Ai, Speed::Quick, Plan, nullptr },
		{ "plan_rename", "名前変更計画", By::Ai, Speed::Quick, Plan, nullptr },
		{ "plan_recycle", "ごみ箱移動計画", By::Ai, Speed::Quick, Plan, "targets" },
		{ "plan_archive", "ZIP 圧縮計画", By::Ai, Speed::Quick, Plan, "sources" },
		{ "plan_extract", "ZIP 展開計画", By::Ai, Speed::Quick, Plan, nullptr },
		{ "plan_rule", "整理ルールから計画", By::Ai, Speed::Quick, Plan, nullptr },
		{ "plan_pipeline_output", "", By::Ai, Speed::Quick, Plan | Transfer, nullptr },
		{ "run_pipeline", "", By::Ai, Speed::Quick, BlindArgument, nullptr },
		{ "analyze_disk_usage", "ディスク容量分析", By::Ai, Speed::Streaming, Analysis, nullptr },
		{ "find_duplicates", "重複ファイル検出", By::Ai, Speed::Streaming, Analysis, nullptr },
		{ "find_cleanup_candidates", "整理候補の検索", By::Ai, Speed::Slow, Analysis, nullptr },
		{ "find_versions", "古い版・コピーの検出", By::Ai, Speed::Slow, ItemRows, nullptr },
		{ "find_orphan_scripts", "孤立スクリプト判定", By::Ai, Speed::Quick, ItemRows, nullptr },
		{ "grep_local_files", "ファイル内容検索", By::Ai, Speed::Slow, ItemRows | BlindArgument, nullptr },
		{ "compare_folders", "フォルダ比較", By::Ai, Speed::Slow, 0, nullptr },
		{ "suggest_sorting", "受信箱の整理提案", By::Ai, Speed::Slow, ItemRows, nullptr },
		{ "tag_files", "タグ付け", By::Ai, Speed::Quick, 0, "paths" },
		{ "list_tags", "タグ一覧", By::Ai, Speed::Quick, 0, nullptr },
		{ "search_tags", "タグで検索", By::Ai, Speed::Quick, ItemRows, nullptr },
		{ "list_operations", "操作履歴の検索", By::Ai, Speed::Quick, 0, nullptr },
		{ "list_rules", "整理ルールの確認", By::Ai, Speed::Quick, 0, nullptr },

		{ "execute_plan", "", By::Ui, Speed::Streaming, Writes, nullptr },
		{ "undo_operation", "", By::Ui, Speed::Streaming, Writes, nullptr },
		{ "update_references", "", By::Ui, Speed::Slow, Writes, nullptr },
		{ "save_pipeline", "", By::Ui, Speed::Quick, 0, nullptr },
		{ "refresh_local_index", "インデックス更新", By::Ui, Speed::Streaming, 0, nullptr },
		{ "refresh_content_index", "本文インデックス更新", By::Ui, Speed::Streaming, 0, nullptr },
		{ "get_dashboard", "", By::Ui, Speed::Slow, 0, nullptr },
		{ "read_for_names", "", By::Ui, Speed::Slow, 0, nullptr },
		{ "find_similar_photos", "", By::Ui, Speed::Slow, 0, nullptr },
		{ "plan_photos", "", By::Ui, Speed::Slow, Plan | Transfer, nullptr },
	};

	inline const Info* Find(const QString& name)
	{
		static const QHash<QString, const Info*> byName{ []
			{
				QHash<QString, const Info*> h;
				for (const Info& t : All) h.insert(QString::fromLatin1(t.name), &t);
				return h;
			}() };
		return byName.value(name, nullptr);
	}

	inline bool Is(const QString& name, Flag flag) { const Info* t{ Find(name) }; return t && (t->flags & flag); }
	inline bool AiMay(const QString& name) { const Info* t{ Find(name) }; return t && t->by == By::Ai; }
	inline Speed SpeedOf(const QString& name) { const Info* t{ Find(name) }; return t ? t->speed : Speed::Quick; }
}
