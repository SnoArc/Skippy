#pragma once
#include <QString>

// The two commands that become a request for the AI: /sort & /整理 (deep filter default), /tidy & /片付け (shallow top-level;
// also under the older names /sort-shallow & /整理-直下). All commands: Commands.h.
// Accepts both half-width '/' and Japanese IME full-width '／'.
enum class SlashKind { None, DeepSort, ShallowSort };
struct SlashCommand
{
	SlashKind kind{ SlashKind::None };
	QString token;
	QString rest;
	int tokenStart{ 0 };
	int tokenLen{ 0 };
};

inline SlashCommand ParseSlashCommand(const QString& raw)
{
	SlashCommand out;
	int i{ 0 };
	while (i < raw.size() && raw[i].isSpace()) i++;
	if (i >= raw.size() || (raw[i] != QLatin1Char('/') && raw[i] != QChar(0xFF0F))) return out;
	const QString tail{ raw.mid(i) };
	auto tryCmd = [&](const QString& name, SlashKind kind) -> bool
		{
			const int n{ (int)name.size() };
			if (tail.size() < 1 + n) return false;
			if (tail.mid(1, n).compare(name, Qt::CaseInsensitive) != 0) return false;
			if (tail.size() > 1 + n && !tail[1 + n].isSpace()) return false;
			out.kind = kind;
			out.token = tail.left(1 + n);
			out.rest = tail.mid(1 + n).trimmed();
			out.tokenStart = i;
			out.tokenLen = 1 + n;
			return true;
		};
	// Check longer -shallow / -直下 commands BEFORE /sort / /整理
	if (tryCmd(QStringLiteral("sort-shallow"), SlashKind::ShallowSort)) return out;
	if (tryCmd(QStringLiteral("整理-直下"), SlashKind::ShallowSort)) return out;
	if (tryCmd(QStringLiteral("tidy"), SlashKind::ShallowSort)) return out;
	if (tryCmd(QStringLiteral("片付け"), SlashKind::ShallowSort)) return out;
	if (tryCmd(QStringLiteral("sort"), SlashKind::DeepSort)) return out;
	if (tryCmd(QStringLiteral("整理"), SlashKind::DeepSort)) return out;
	return out;
}

// The request the AI gets for "/sort <text>" and "/sort-shallow <text>".
inline QString SlashRequest(const SlashCommand& sc)
{
	if (sc.kind == SlashKind::DeepSort)
		return QString(
			"[Slash command /sort — Whole-PC Smart Sort & Deep Filter]\n"
			"1. Scan the WHOLE indexed PC by default when the user does NOT name a specific folder — NEVER restrict to Documents/Downloads/Desktop unless the user specifically asked for those folders:\n"
			"   - A) General loose-file / messy-file categorization across the PC (no specific topic, content keyword, or file type filter — e.g. 'find all loose files and categorize them', 'tidy up my PC'):\n"
			"        Do NOT call run_pipeline (which recursively hashes deep subfolders). Call suggest_sorting with {\"whole_pc\": true, \"limit\": 2000} when no folder is named (scans EVERY indexed folder and drive on this PC, skipping OS/AppData/projects and already-organized destination folders), OR suggest_sorting({\"folders\": [...]}) / list_folder ONLY for the folder(s) the user named.\n"
			"   - B) Topic, content-keyword, or file-type filtering across subfolders (e.g. Japanese study files, invoices, photos):\n"
			"        Call run_pipeline FIRST with \"roots\": [] when no source folder is specified (empty roots automatically scans ALL indexed folders and drives across the whole PC), or pass \"roots\": [...] ONLY if the user named specific folder(s).\n"
			"        · Built-in presets: \"photos_clean\" (photos), \"dedup_and_batch_any\".\n"
			"        · Custom topic/keyword filter example: {\"roots\": [], \"stages\": [{\"name\": \"topic\", \"require_any\": [\"japanese\", \"nihongo\", \"jlpt\", \"kanji\", \"日本語\", \"漢字\", \"文法\", \"単語\", \"JLPT N1\", \"JLPT N2\", ...]}], \"classify_buckets\": [{\"name\": \"N1\", \"match_any\": [\"N1\", \"1級\"]}, {\"name\": \"N2\", \"match_any\": [\"N2\", \"2級\"]}, ...]} (up to 50 keywords per list; >= 2 chars each; matches BOTH filename/subfolder path and file content).\n"
			"        · Keep broad/short level codes (like bare \"N1\"..\"N5\") in classify_buckets rather than stages.require_any, and pass \"types\" when specific file types are requested.\n"
			"2. After inspecting, ask the save-location questions from [Asking where to save] unless the user already said where (and what to call the folder); then build the dry-run plan directly (do NOT ask 'Would you like me to create a plan?' — the plan card is already a safe dry-run that requires the user to click Execute):\n"
			"   - After run_pipeline: IMMEDIATELY call plan_pipeline_output using the returned run_id (with classify_buckets → output_mode=\"organize_files\", group_by=\"bucket\", unbucketed_folder=\"Other\"; without buckets → output_mode=\"organize_files\" or \"split_batches\" / \"report_only\").\n"
			"   - After suggest_sorting / list_folder: IMMEDIATELY call plan_organize ONCE using source_indices for all loose files that have a clear destination (use the user's requested folders or the organization profile destinations; leave system/shortcut files like desktop.ini and .lnk untouched, and list ambiguous files under 'needs your decision'). Only skip plan_organize if zero loose files have a clear destination.\n"
			"3. If the user asks to put files in \"a folder in Documents\" without naming it, ask for the name with [[choices: <a clear suggested name> (suggested) | @type | No new folder]] (e.g. suggest Japanese Studies or Invoices 2026).\n"
			"4. Keep the final reply concise (do NOT repeat big Markdown tables already shown in the UI table) and NEVER claim files were already moved or copied.\n"
			"5. Start the reply with ONE plain sentence saying what you searched, how many you found, and what you put in the plan and why. "
			"Never take files out of a subfolder the user made (keep folders together); only files sitting directly in Desktop / Downloads / Documents and similar landing folders are loose.\n\n"
			"User request: %1").arg(sc.rest);
	return QString(
		"[Slash command /sort-shallow — Fast loose-file sort (no deep content pipeline)]\n"
		"1. Call suggest_sorting with {\"whole_pc\": true, \"limit\": 2000} when no folder is specified (scans all indexed PC folders & drives for loose files outside projects/already-organized destinations), OR suggest_sorting({\"folders\": [...]}) / list_folder ONLY for the folder(s) the user named (do NOT use recursive run_pipeline).\n"
		"2. IMMEDIATELY build a dry-run plan_organize move/copy plan using source_indices for all loose files that have a clear destination (using the user's requested folders or the organization profile; leave desktop.ini and .lnk shortcuts untouched, and list ambiguous files under 'needs your decision'). The user clicks Execute themselves.\n"
		"3. Keep the reply concise (do NOT repeat big Markdown tables already shown in the UI table).\n\n"
		"User request: %1").arg(sc.rest);
}
