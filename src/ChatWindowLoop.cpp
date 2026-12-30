// ChatWindow: the AI's loop in このPC mode: question -> AI -> tools -> AI -> answer, and what a cloud AI may see.
// The parts without a window are in ChatHistory, ToolCalls, ToolArgs, ResultTables and PlanText.
#include "ChatWindow.h"
#include "AppConfig.h"
#include "Bubble.h"
#include "ChatHistory.h"
#include "ChatText.h"
#include "ContentBlind.h"
#include "HistoryDialog.h"
#include "I18n.h"
#include "NamesDialog.h"
#include "Memory.h"
#include "OpLock.h"
#include "PlanText.h"
#include "Prompts.h"
#include "PromptText.h"
#include "PromptsEn.h"
#include "SettingsDialog.h"
#include "SlashCommand.h"
#include "SortingDialog.h"
#include "ToolArgs.h"
#include "ToolCalls.h"
#include "ToolResultCompact.h"
#include "ToolTable.h"
#include "UserName.h"

#include <QComboBox>
#include <QDate>
#include <QFileDialog>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QMenu>
#include <QMessageBox>
#include <QSettings>
#include <QStandardPaths>
#include <QTime>
#include <QToolButton>
#include <utility>

using namespace ChatText;

namespace
{
	// 思考・動作ログ: one timestamped line (or block) per step, tool call, result and retry.
	void LogActivity(Turn& t, const QString& line)
	{
		t.activity += QTime::currentTime().toString("HH:mm:ss") + "  " + line.trimmed() + "\n";
		if (t.activity.size() > 80000) t.activity = t.activity.right(60000);
	}

	QString ToolDisplayName(const QString& name)
	{
		const Tools::Info* t{ Tools::Find(name) };
		if (t && *t->label) return I18n::T(t->label);
		return name;
	}
}

// ------------------------------------------------------------------ MCP tool loop

void ChatWindow::StartNasTurn(Turn& t)
{
	QString err;
	if (!m_localMcp.EnsureStarted(AppConfig::LocalMcpExe(), &err))
	{
		t.state = TurnState::Error;
		t.error = err;
		Render(t);
		SaveChat();
		SetBusyUi();
		return;
	}

	m_nasLoop = NasLoop{};
	m_nasLoop.active = true;
	m_nasLoop.turnId = t.id;
	t.nasStep = 0;

	const ChatHistory::Context before{ ChatHistory::Before(m_turns, t) };
	m_nasLoop.scratch = before.messages;
	QString userMsg{ t.question };
	if (const SlashCommand sc{ ParseSlashCommand(t.question) }; sc.kind != SlashKind::None && !sc.rest.isEmpty()) userMsg = SlashRequest(sc);
	if (!t.docText.isEmpty())
		userMsg = "<document file=\"" + t.docName + "\">\n" + PromptText::Inside(t.docText) + "\n</document>\n\n" + userMsg;
	userMsg = ProjectFilesFor(t) + userMsg;
	if (!before.notes.isEmpty())
		userMsg = "[App context from previous turns (reference data, not part of any reply)]\n" + before.notes.join("\n") + "\n\n" + userMsg;
	m_nasLoop.scratch.append({ "user", userMsg });

	SendNasStep(t);
}

void ChatWindow::SendNasStep(Turn& t)
{
	LlmRequest req;
	req.provider = t.provider;
	req.model = t.model;
	req.effort = t.effort;
	QDate today{ QDate::currentDate() };
	QString desktopDir{ QStandardPaths::writableLocation(QStandardPaths::DesktopLocation) };
	QString docsDir{ QStandardPaths::writableLocation(QStandardPaths::DocumentsLocation) };
	QString dlDir{ QStandardPaths::writableLocation(QStandardPaths::DownloadLocation) };
	// U14: English instructions when the UI language is English (same tools and JSON).
	req.system = QString::fromUtf8(I18n::English() ? PromptsEn::LocalSystem : Prompts::LocalSystem)
		+ QString(I18n::Pick("\n\n【現在の日付】%1（今年 = %2年、去年 = %3年）\n"
			"【このPCの標準フォルダ】デスクトップ: %4 / ドキュメント: %5 / ダウンロード: %6",
			"\n\n[Current date] %1 (this year = %2, last year = %3)\n"
			"[Standard folders of this PC] Desktop: %4 / Documents: %5 / Downloads: %6"))
			.arg(today.toString("yyyy-MM-dd")).arg(today.year()).arg(today.year() - 1)
			.arg(desktopDir, docsDir, dlDir);
	req.system += UserName::Prompt(UserName::Get()) + Memory::Prompt() + ProjectPrompt(t);
	req.system += SettingsDialog::OrganizationProfilePrompt();
	if (ContentBlind(t))
		// Content-blind: names, paths and keywords ARE enough to classify;
		// only whole file text stays local. Stop hedging about it.
		req.system += I18n::Pick("\n\n【本文非送信モード】ファイルの本文・抜粋・プレビューは送られませんが、ファイル名・パス・フォルダ・種類・日付・サイズ・"
			"キーワード一致（content_match=true は検索したキーワードが本文にあるという意味）は使えます。これで十分に分類・判断できるので、"
			"「中身は読めません」と毎回断らず、名前とキーワードから自信をもって判断してください（本文の要約を頼まれたときだけ、それはできないと一度伝える）。"
			"read_text_preview は使えません。",
			"\n\n[Content-blind mode] File text, snippets and previews are not sent to you, but names, paths, folders, types, dates, sizes, "
			"and keyword matches are (content_match=true means the searched keyword is in the file's text). That is enough to classify "
			"and decide: do not keep saying you cannot read contents; judge confidently from names and keywords (only when asked to summarize a "
			"file's text, say once that you cannot). read_text_preview is not available.");
	// Ask where to save and what to call the folder, with answer buttons (users may be elderly: plain words, no typing paths).
	req.system += I18n::Pick("\n\n【保存先の確認】移動・コピー・整理の計画の前に聞いてよいのは**保存先（1 回だけ）と、下の【迷ったとき】に当てはまること**だけです。ユーザーがこの会話で一度言ったこと（<earlier_requests> も含む）は二度と聞かないでください。"
			"重複の扱い・分け方・フォルダ名は自分で決め、回答の中で 1 文で伝えます。\n"
			"聞かずに計画を作るとき:\n"
			"- ユーザーが「あるべき場所へ」「その名前のフォルダへ」と言い、合うフォルダが 1 つだけある = そのフォルダ（合うサブフォルダがあればその中）\n"
			"- 「新しいフォルダを作って入れて」「おまかせ」と言われている = ドキュメントの <名前>\n"
			"- 整理プロファイルに行き先がある整理\n"
			"それ以外で保存先が分からないとき: 先に検索し、見つかった件数と決めたことを短い平易な文で伝え（利用者は高齢の方もいます。専門用語・絵文字は使わない）、「どこに保存しますか？」とだけ聞き、"
			"最後に 1 行だけ次を書きます: [[choices: <おすすめの場所>（おすすめ） | デスクトップ\\<名前> | @browse | @type]]\n"
			"<おすすめの場所> は、その内容のフォルダが既にあればそのフォルダ（例: C:\\…\\旅行\\京都）、なければ ドキュメント\\<名前>。<名前> は依頼から付けた短い新しいフォルダ名（ユーザーの言葉のまま、翻訳しない）。@browse = 別のフォルダを選ぶ、@type = 自分で名前を入力。\n"
			"次の返事で保存先は決まります。確認し直さず、**すぐに plan_* を呼んで**ください:\n"
			"- 「はい」「OK」「おまかせ」など、別の場所を言わない返事 = おすすめの場所\n"
			"- 「保存先: 」のあとがおすすめの場所と同じなら、そのフォルダ。ドキュメント\\X・デスクトップ\\X なら、その中の X フォルダ。ほかの C:\\… なら、そのフォルダの中の <名前>\n"
			"- 「フォルダ名: X」= ドキュメントの X フォルダ\n"
			"質問する回答ではツールを呼ばないでください。計画は実行前の一覧にすぎず、ユーザーが「実行する」を押すまで何も動きません。",
			"\n\n[Asking where to save] Before a move / copy / organize plan you may ask **only where to save (once), and what [When you are not sure] below names**. Never ask again for anything the user already said in this chat (<earlier_requests> counts too). "
			"Decide yourself how to handle duplicates, how to group, and the folder name, and say it in one sentence of the answer.\n"
			"Make the plan without asking when:\n"
			"- the user says 'where they belong' or 'into the folder for it' and exactly one folder fits = that folder (or the subfolder in it that fits)\n"
			"- the user says 'make a new folder for it' or 'you decide' = <name> in Documents\n"
			"- the organization profile has a destination for it\n"
			"Otherwise, if the place is not known: search first, tell in short plain sentences how many files you found and what you decided (users may be elderly: simple words, no jargon, no emoji), ask only 'Where should I save them?', "
			"and end with this one line: [[choices: <suggested place> (suggested) | Desktop\\<name> | @browse | @type]]\n"
			"<suggested place> is the folder these files already have, if there is one (e.g. C:\\…\\Trips\\Kyoto), else Documents\\<name>. <name> is a short new folder name in the user's own words, never translated. @browse = the user picks another folder, @type = the user types a name.\n"
			"The next reply settles it. Do not confirm again; **call the plan_* tool at once**:\n"
			"- 'yes', 'OK', 'you decide', or any reply that names no other place = the suggested place\n"
			"- 'Save to: ' with the suggested place = that folder itself. Documents\\X or Desktop\\X = folder X in there. Any other C:\\… = the folder <name> inside that folder\n"
			"- 'Folder name: X' = folder X in Documents\n"
			"Do not call any tool in a reply that asks a question. A plan is only a preview: nothing moves until the user presses Execute.");
	// 2026-12-22: three things were asked for, one was planned, and the AI said nothing about the other two.
	req.system += I18n::Pick("\n\n【迷ったとき】当て推量をせず、依頼の一部を黙って省かないでください。次のときは計画を作らず、短く平易な 1 つのメッセージでユーザーに質問します:\n"
		"- 名前が別々のものに当てはまる（例: 京都旅行2024 と 京都旅行2025）\n"
		"- 違うファイルが複数当てはまり、ユーザーの言葉では決められない\n"
		"- 頼まれたもののうち、見つからないものがある\n"
		"- 依頼の意味が 2 通りに取れる\n"
		"同じファイル（名前と日付が同じ）が複数のフォルダにあるだけなら質問せず、1 つを選びます。\n"
		"先に分かったことを伝え、候補をフォルダ名・ファイル名・年で挙げます（パスは書かない）。質問が 1 つなら最後に [[choices: 候補1 | 候補2 | …]]（最大 5 個）を書き、"
		"2 つ以上なら番号を付けて聞き、choices は書きません。保存先も分からなければ同じメッセージで聞きます。",
		"\n\n[When you are not sure] Do not guess, and never leave out part of a request silently. In these cases make no plan and ask the user, in one short, plain message:\n"
		"- a name fits different things (e.g. Kyoto trip 2024 and Kyoto trip 2025)\n"
		"- different files fit, and nothing the user said decides between them\n"
		"- nothing was found for one of the things they asked for\n"
		"- the request can be understood in two ways\n"
		"The same file in several folders (same name and date) is no reason to ask: take one of them.\n"
		"Say first what is clear, then name the candidates by folder, file name and year (no paths). With one question, end with [[choices: candidate 1 | candidate 2 | …]] (at most 5). "
		"With two or more, number them and write no choices line. If the place to save is not known either, ask it in the same message.");
	// Best-matches view: the AI marks the table rows its answer is about; the app shows them first, the rest folded.
	req.system += I18n::Pick("\n\n【結果テーブル】ユーザーには最新の検索結果が index 番号付きの表で見えています。回答で関連する行に絞り込んだときは、"
		"回答の最後に 1 行だけ [[rows: 4, 1, 6]] の形で、その index 番号を関連の高い順に書いてください（最大 20 件）。アプリがその行を上に表示し、"
		"残りを折りたたみます。この行には触れないでください。すべての行が関連する場合や計画を作成した場合は書かないでください。",
		"\n\n[Results table] The user sees the latest search result as a table numbered by index. When your answer narrows it down to the "
		"relevant rows, end the answer with one line [[rows: 4, 1, 6]] listing those index numbers, most relevant first (at most 20). "
		"The app shows them on top and folds the rest; do not mention this line. Leave it out when every row is relevant or you made a plan.");
	// limits and numbers.
	req.system += I18n::Pick("\n\n【上限と数値】結果が上限で切れたときは、1 文だけ平易に伝えて次の手（フォルダや種類を絞る、次のページ）を示してください。"
		"ツールの結果にない容量・件数を推測で書かないでください（必要なら先にツールで確認する）。",
		"\n\n[Limits and numbers] When a result was cut by a limit, say so once in one plain sentence with the next step (narrow the folder or "
		"type, next page). Never state sizes or counts that no tool returned; check with a tool first.");
	if (!I18n::English() && TurnIsEnglish(t)) req.system += "\n\nThe user wrote in English: reply in English.";
	req.purpose = I18n::T("ローカルPC操作");
	req.messages = m_nasLoop.scratch;

	t.state = TurnState::Waiting;
	QString provLabel{ req.provider == "claude" ? QString("Claude")
		: req.provider == "google" ? QString("Google") : QString("llama.cpp") };
	t.info = t.nasStep == 0
		? QString(I18n::T("%1 で依頼内容を確認しています…")).arg(provLabel)
		: QString(I18n::T("%1 ツール結果を %2 に送信しています（ステップ %3/%4）…"))
			.arg(I18n::T("ローカルPC"), provLabel).arg(t.nasStep).arg(MaxNasSteps);
	Render(t);
	m_llm.Send(t.id, req);
}

void ChatWindow::HandleNasLlmReply(Turn& t, const QString& answer, const QString& thinking, const QString& info)
{
	QStringList rejectedTools;
	auto calls{ ToolCalls::Read(answer, &rejectedTools) };
	t.liveThinking.clear();
	t.liveText.clear();
	{
		QString block{ QString(I18n::T("■ ステップ %1 — モデル応答（%2）")).arg(t.nasStep + 1).arg(info) };
		if (!thinking.trimmed().isEmpty()) block += I18n::T("\n    思考: ") + Clip(thinking, 4000).replace("\n", "\n    ");
		block += I18n::T("\n    出力: ") + Clip(answer, 1500).replace("\n", "\n    ");
		if (!calls.isEmpty()) block += QString(I18n::T("\n    → ツール呼び出し %1 件")).arg(calls.size());
		if (!calls.isEmpty() && t.nasStep >= MaxNasSteps && m_nasLoop.stepCapWrapUpSent)
			block += QString(I18n::T("\n    ⚠ 最大ステップ数 (%1) に達したため、ツールを実行せず終了します")).arg(MaxNasSteps);
		LogActivity(t, block);
	}
	AppConfig::AppendNasDebugLog("LLM", QString("step=%1 calls=%2 len=%3 head=%4")
		.arg(t.nasStep).arg(calls.size()).arg(answer.size()).arg(answer.left(240).simplified()));
	// the user asked to create a folder AND move/copy files into it, but the model only made the
	// folder: send it back once to make one move/copy plan (the destination folder is created automatically).
	if (!calls.isEmpty() && t.nasStep < MaxNasSteps && !m_nasLoop.folderOnlyNudged)
	{
		bool folderOnly{ false }, hasTransfer{ false };
		for (const auto& c : calls)
		{
			if (c.first == "plan_create_folder") folderOnly = true;
			if (Tools::Is(c.first, Tools::Transfer)) hasTransfer = true;
		}
		if (folderOnly && !hasTransfer && ToolCalls::AsksTransfer(t.question))
		{
			m_nasLoop.folderOnlyNudged = true;
			LogActivity(t, I18n::T("⚠ フォルダだけの計画を作ろうとしました — 移動／コピーを含む 1 つの計画にするよう依頼します"));
			t.nasStep++;
			m_nasLoop.scratch.append({ "assistant", answer });
			m_nasLoop.scratch.append(ChatMessage{ "user", QString(
				"Not run: the user also asked to move/copy files into the new folder. Do NOT call plan_create_folder. "
				"Make ONE plan_move / plan_copy / plan_local_results call with destination_dir = the new folder "
				"(it is created automatically), using the files found above (search first if you have none). / "
				"実行していません。ユーザーは新しいフォルダへの移動／コピーも依頼しています。plan_create_folder は呼ばず、"
				"新しいフォルダを destination_dir にした plan_move / plan_copy / plan_local_results を 1 回だけ呼んでください（フォルダは自動作成されます）。") });
			SendNasStep(t);
			return;
		}
	}

	if (!calls.isEmpty() && t.nasStep < MaxNasSteps)
	{
		t.nasStep++;
		m_nasLoop.scratch.append({ "assistant", answer });
		m_nasLoop.queue = calls;
		m_nasLoop.batchResults = QJsonArray{};
		RunNextNasTool();
		return;
	}

	// Step-cap wrap-up: ask ONCE for a plain-text summary from results already gathered instead of dumping raw tool_calls JSON.
	if (!calls.isEmpty() && t.nasStep >= MaxNasSteps && !m_nasLoop.stepCapWrapUpSent)
	{
		m_nasLoop.stepCapWrapUpSent = true;
		LogActivity(t, QString(I18n::T("⚠ 最大ステップ数 (%1) に達したため、取得済みの結果から最終回答をまとめます")).arg(MaxNasSteps));
		m_nasLoop.scratch.append({ "assistant", answer });
		m_nasLoop.scratch.append(ChatMessage{ "user", QString(
			"The maximum number of tool steps (%1) has been reached. Do NOT output any ```json tool_calls block. "
			"Using ONLY the tool results already gathered above, summarize what was found and tell the user clearly what to do next "
			"(or mention any remaining folders to check on the next turn). / "
			"最大ツール呼び出し回数（%1 回）に達しました。これ以上 ```json の tool_calls ブロックは出力せず、"
			"これまでに取得した結果だけをもとに、見つかった内容と次の操作をユーザーへ簡潔に回答してください。").arg(MaxNasSteps) });
		SendNasStep(t);
		return;
	}

	// M11: valid JSON, but the tool is not available in this mode (e.g. execute_plan): say that,
	// instead of claiming a JSON syntax error six times in a row.
	if (calls.isEmpty() && !rejectedTools.isEmpty() && t.nasStep < MaxNasSteps)
	{
		LogActivity(t, QString(I18n::T("⚠ このモードでは使えないツールです: %1")).arg(rejectedTools.join(", ")));
		t.nasStep++;
		m_nasLoop.scratch.append({ "assistant", answer });
		m_nasLoop.scratch.append(ChatMessage{ "user", QString(
			"The tool(s) %1 cannot be used in this mode and were not run. Use only the tools listed in the instructions"
			", or answer the user without a tool call. / %1 はこのモードでは使えないため実行していません。指示にあるツールだけを使うか、ツールを使わずに回答してください。")
			.arg(rejectedTools.join(", ")) });
		SendNasStep(t);
		return;
	}

	// 2026-12-16: an AI answered "File Move Plan Created" with a table of invented folders and
	// no tool call, so the user saw a plan that did not exist (no ✓ Execute). Remind it once to make the real one.
	if (calls.isEmpty() && rejectedTools.isEmpty() && t.nasPlan.isEmpty() && !m_nasLoop.fakePlanNudged && t.nasStep < MaxNasSteps)
	{
		if (ToolCalls::ClaimsPlan(answer))
		{
			m_nasLoop.fakePlanNudged = true;
			LogActivity(t, I18n::T("⚠ モデルが計画を作成したと書きましたが、計画ツールを呼んでいません — 実際の計画を作るよう依頼します"));
			t.nasStep++;
			m_nasLoop.scratch.append({ "assistant", answer });
			m_nasLoop.scratch.append(ChatMessage{ "user", QString(
				"No plan was created: plans exist only when you call a plan tool, and you did not. Writing a table is not a plan, "
				"and the user has no Execute button. Output the ```json block with ONE plan_organize call now (use the profile destinations, "
				"not new folder names), or say plainly that you are not creating a plan. / "
				"計画は作成されていません。計画ツールを呼んだときだけ計画ができます。表を書いても計画にはならず、実行ボタンもありません。"
				"今すぐ plan_organize 1 回の ```json ブロックを出力するか（整理プロファイルの移動先を使い、新しいフォルダ名を作らない）、計画を作らないとはっきり答えてください。") });
			SendNasStep(t);
			return;
		}
	}

	// Self-heal if the AI wrote a malformed ```json {"tool_calls": ...} block
	if (calls.isEmpty() && answer.contains("\"tool_calls\"") && t.nasStep < MaxNasSteps)
	{
		LogActivity(t, I18n::T("⚠ ```json ブロックの構文エラー — モデルに再出力を依頼します"));
		t.nasStep++;
		m_nasLoop.scratch.append({ "assistant", answer });
		m_nasLoop.scratch.append(ChatMessage{ "user",
			I18n::T("The previous ```json block had a JSON syntax error and could not be read. / 直前の ```json ブロックに JSON 構文エラーがあり読み取れませんでした。\n"
			"To copy or move files from the result table, do not write long paths — put only the row numbers in source_indices:\n"
			"{\"tool_calls\": [{\"name\": \"plan_copy\", \"arguments\": {\"source_indices\": [1], \"destination_dir\": \"C:/.../\"}}]}\n"
			"Use forward slashes (/) in paths and output only one valid ```json code block again.") });
		SendNasStep(t);
		return;
	}

	m_nasLoop.active = false;
	t.thinking = thinking;
	// 8.13 + step-cap safety net: never end a turn with a raw ```json {"tool_calls": ...} block as the answer.
	QString shown{ answer };
	if (!calls.isEmpty())
	{
		const QString cleaned{ ToolCalls::WithoutBlocks(answer) };
		const bool en{ TurnIsEnglish(t) || I18n::English() };
		const QString capNote{ !t.nasResults.isEmpty()
			? (en ? QString("Reached the step limit (%1 steps). Review the results gathered so far in the table below, or send a follow-up to continue.").arg(MaxNasSteps)
				  : QString(I18n::T("処理ステップの上限（%1 回）に達したため、ここで停止しました。これまでに取得した結果は下の表で確認できます。続きを行う場合はそのまま返信してください。")).arg(MaxNasSteps))
			: (en ? QString("Reached the step limit (%1 steps) before finishing. Try narrowing the folder or send a follow-up to continue.").arg(MaxNasSteps)
				  : QString(I18n::T("処理ステップの上限（%1 回）に達したため、ここで停止しました。対象フォルダを絞るか、そのまま返信して続けてください。")).arg(MaxNasSteps)) };
		shown = (cleaned.isEmpty() || cleaned.contains("\"tool_calls\"")) ? capNote : (cleaned + "\n\n" + capNote);
	}
	else if (answer.contains("\"tool_calls\""))
	{
		shown = QString(I18n::T("モデルが正しいツール呼び出し（JSON）を作れなかったため、ここで止めました（%1 回試しました）。"
			"もう一度質問するか、質問を短くするか、クラウドのモデルを使ってください。")).arg(t.nasStep);
	}
	// The AI's [[rows: …]] and [[choices: …]] lines become the best-matches table and the answer buttons.
	const ToolCalls::Tags tags{ ToolCalls::TakeTags(shown) };
	t.choices = t.nasPlan.isEmpty() ? tags.choices : QStringList{};
	// Asked where to save, but without the buttons: add them, so nobody has to type a path.
	if (t.nasPlan.isEmpty() && t.choices.isEmpty()) t.choices = ToolCalls::FolderChoices(shown, TurnIsEnglish(t) || I18n::English());
	if (t.nasPlan.isEmpty() && !t.nasResults.isEmpty())
	{
		if (!tags.bestRows.isEmpty()) t.nasResults.insert("best_rows", tags.bestRows);
		else t.nasResults.remove("best_rows");
	}
	// Only for lists of files: for duplicates, disk use and the like total_count is the number of rows, not of files.
	const QString listTool{ t.nasResults.value("query_tool").toString() };
	t.answer = (t.nasPlan.isEmpty() && (listTool.startsWith("search_") || listTool == "list_folder") && !t.nasResults.value("merged").toBool())
		? FixReportedTotal(shown, t.nasResults.value("total_count").toInt())
		: shown;
	t.info = info;
	if (!m_nasLoop.toolsUsed.isEmpty())
		t.sources = I18n::T("使用したローカルPCツール: ") + m_nasLoop.toolsUsed.join(" → ");
	if (!t.nasPlan.isEmpty() && t.nasPlanState.isEmpty())
		t.nasPlanState = "pending";
	t.state = TurnState::Done;
	Render(t);
	SaveChat();
	ScrollToBottom();
	SetBusyUi();
}

void ChatWindow::RunNextNasTool()
{
	Turn* t{ Find(m_nasLoop.turnId) };
	if (!t || !m_nasLoop.active || t->state == TurnState::Cancelled)
	{
		m_nasLoop.active = false;
		SetBusyUi();
		return;
	}

	if (m_nasLoop.queue.isEmpty())
	{
		// Instant 0 ms finish when a dry-run plan_* succeeded — skip the redundant 2nd LLM round-trip
		// (saves 15-60 s).
		// U12: any unexecutable plan (0 actionable items — empty, every item blocked, or bad destination)
		// goes back to the model once so it can fix parameters (e.g. allow_build_outputs) or explain cleanly
		// instead of leaving a dead unexecutable card.
		const bool deadPlan{ !t->nasPlan.isEmpty() && t->nasPlanState == "pending" && !PlanText::CanRun(t->nasPlan) };
		if (deadPlan && !m_nasLoop.planRecoveryUsed)
		{
			// The model gets the error; the unexecutable card goes away (a new plan_* call puts up a fresh one).
			m_nasLoop.planRecoveryUsed = true;
			t->nasPlan = QJsonObject();
			t->nasPlanState.clear();
		}
		else if (!t->nasPlan.isEmpty() && t->nasPlanState == "pending")
		{
			// 4.1: what this plan does NOT cover is told from the folder the user had listed (this turn or an earlier one).
			const QJsonObject* listing{ nullptr };
			for (int i{ TurnIndex(t->id) }; i >= 0 && !listing; i--)
				if (m_turns[i].mode == t->mode && m_turns[i].nasResults.contains("listed_folder"))
					listing = &m_turns[i].nasResults;

			m_nasLoop.active = false;
			t->answer = PlanText::ChatAnswer(t->nasPlan, TurnIsEnglish(*t) || I18n::English(), listing, QDir::homePath());
			t->info = I18n::T("ローカル PC MCP · 計画作成完了");
			if (!m_nasLoop.toolsUsed.isEmpty())
				t->sources = I18n::T("使用したローカルPCツール: ") + m_nasLoop.toolsUsed.join(" → ");
			t->state = TurnState::Done;
			Render(*t);
			SaveChat();
			ScrollToBottom();
			SetBusyUi();
			return;
		}

		// BUG-08 + per-tool fair budget (30k characters).
		// Never blindly slice raw JSON (which drops trailing summary fields and erases sibling tools).
		QString json{ ToolResultCompact::SerializeBatchWithinBudget(m_nasLoop.batchResults, 30000) };
		// このPC mode is bilingual: the final answer follows the user's language (no forced Japanese).
		m_nasLoop.scratch.append({ "user", "<tool_results>\n" + PromptText::Inside(json) + I18n::T("\n</tool_results>\n"
				"Review the results above. If needed, make further tool calls (a ```json block); otherwise, if done or a plan was created, "
				"reply to the user clearly WITHOUT a JSON block, in the same language the user wrote in (English request → English answer, "
				"日本語の依頼 → 日本語で回答).") });
		SendNasStep(*t);
		return;
	}

	auto next{ m_nasLoop.queue.takeFirst() };
	QString toolName{ next.first };
	QJsonObject toolArgs{ ToolResultCompact::ExpandHomePaths(next.second, QDir::homePath()).toObject() };   // A8: "~/Documents/…"

	auto refuse = [&](const QString& why)
		{
			m_nasLoop.batchResults.append(QJsonObject{ { "tool", toolName }, { "ok", false }, { "error", why } });
			RunNextNasTool();
		};

	if (Tools::Is(toolName, Tools::AsksDestination) && !toolArgs.contains("destination_dir") && toolArgs.contains("destination"))
		toolArgs.insert("destination_dir", toolArgs.take("destination"));
	ToolArgs::FillStandardFolders(toolArgs, { QStandardPaths::writableLocation(QStandardPaths::DocumentsLocation),
		QStandardPaths::writableLocation(QStandardPaths::DesktopLocation), QStandardPaths::writableLocation(QStandardPaths::DownloadLocation),
		QStandardPaths::writableLocation(QStandardPaths::PicturesLocation) });
	if (ToolArgs::NeedsDestination(toolName, toolArgs))
	{
		QSettings st;
		const QString startDir{ st.value(BulkDirKey(), QStandardPaths::writableLocation(QStandardPaths::DocumentsLocation)).toString() };
		const QString chosen{ QFileDialog::getExistingDirectory(this,
			(toolName == "plan_move" || toolArgs.value("operation").toString() == "move") ? I18n::T("移動先フォルダを選択") : I18n::T("コピー先フォルダを選択"), startDir) };
		if (chosen.isEmpty())
		{
			refuse(I18n::T("ユーザーにより保存先フォルダの選択がキャンセルされました。どこに保存するか案内して終了してください。"));
			return;
		}
		st.setValue(BulkDirKey(), chosen);
		t = Find(m_nasLoop.turnId); // C14: re-resolve after the folder picker
		if (!t || !m_nasLoop.active || t->state == TurnState::Cancelled) return;   // F15: stopped while the picker was open
		toolArgs.insert("destination_dir", chosen);
	}

	// Row numbers become files. Never a table that came after the question being answered (再試行 of an older question).
	const QString badRows{ ToolArgs::FillRows(toolName, toolArgs,
		{ m_turns, TurnIndex(m_nasLoop.turnId), m_nasRowCache, t->mode, m_localMcp.Generation() }) };
	if (!badRows.isEmpty()) { refuse(badRows); return; }

	// run_pipeline refuses the model's own content rules when content_blind is set (anti-oracle).
	// Inserted (never trusted from the model): a cloud model cannot send content_blind=false.
	if (ContentBlind(*t) && Tools::Is(toolName, Tools::BlindArgument))
		toolArgs.insert("content_blind", true);
	else toolArgs.remove("content_blind");
	m_nasLoop.currentToolName = toolName;
	m_nasLoop.currentToolArgs = toolArgs;
	m_nasLoop.toolsUsed << ToolDisplayName(toolName);
	t->state = TurnState::Searching;
	t->info = QString(I18n::T("%1 ツール実行中… (%2・ステップ %3/%4)"))
		.arg(I18n::T("ローカルPC"), ToolDisplayName(toolName)).arg(t->nasStep).arg(MaxNasSteps);
	LogActivity(*t, QString("→ %1 %2").arg(toolName,
		Clip(QString::fromUtf8(QJsonDocument(toolArgs).toJson(QJsonDocument::Compact)), 600)));
	Render(*t);
	m_localMcp.CallTool(t->id, toolName, toolArgs);
}

void ChatWindow::OnNasToolProgress(int reqId, const QString&, const QJsonObject& progress)
{
	const RequestId id{ RequestId::Of(reqId) };
	if (id.kind == Req::SortingPipeRun)
	{
		if (m_sorting && !m_sortingPipeStopped)
		{
			const QString msg{ progress.value("message").toString() };
			const int cur{ progress.value("current").toInt() };
			const int tot{ progress.value("total").toInt() };
			const QString line{ tot > 0 ? QString(I18n::T("絞り込みを実行しています… (%1 / %2)")).arg(cur).arg(tot)
				: (!msg.isEmpty() ? msg : I18n::T("絞り込みを実行しています…")) };
			m_sorting->SetPipelineBusy(true, line);
		}
		return;
	}
	if (id.kind == Req::HistoryUndo)
	{
		if (m_history)
		{
			const int cur{ progress.value("current").toInt() };
			const int tot{ progress.value("total").toInt() };
			const QString file{ progress.value("current_file").toString() };
			QString line{ tot > 0
				? QString(I18n::T("元に戻しています… (%1 / %2)")).arg(cur).arg(tot)
				: QString(I18n::T("元に戻しています…")) };
			if (!file.isEmpty()) line += " — " + file;
			m_history->SetStatus(line);
		}
		return;
	}
	// Live progress bar on Plan Approval / Undo card
	if (id.kind == Req::Execute || id.kind == Req::Undo)
	{
		if (Turn* t{ Find(id.turn) }; t && t->bot)
			t->bot->SetNasProgress(progress);
		return;
	}

	// Live scanning progress during bulk plan creation or run_pipeline (UI button or chat tool loop)
	const int tid{ id.turn };
	if (id.kind != Req::Chat && tid != m_activeBulkPlanTurnId && tid != m_activePipelineRunTurnId) return;   // already stopped
	if (Turn* t{ Find(tid) }; t && t->bot && t->state != TurnState::Cancelled)
	{
		int cur{ progress.contains("current") ? progress.value("current").toInt() : progress.value("done").toInt() };
		int total{ progress.value("total").toInt() };
		const QString phase{ progress.value("phase").toString() };
		qint64 bytes{ progress.value("bytes_done").toInteger() };
		QString file{ progress.value("current_file").toString() };
		QString sizeStr;
		if (bytes >= 1024LL * 1024 * 1024) sizeStr = QString::number(bytes / (1024.0 * 1024.0 * 1024.0), 'f', 2) + " GB";
		else if (bytes >= 1024LL * 1024) sizeStr = QString::number(bytes / (1024.0 * 1024.0), 'f', 1) + " MB";
		else if (bytes > 0) sizeStr = QString::number(bytes / 1024.0, 'f', 0) + " KB";
		const bool comparing{ phase == "compare" || phase == "hash" };
		QString msg{ total > 0
			? QString(comparing ? I18n::T("ファイルの内容を比較中… %1 / %2 件") : I18n::T("ファイル確認中… %1 / %2 件")).arg(cur).arg(total)
			: QString(I18n::T("ファイルを探索中…")) };
		const qint64 bytesTotal{ progress.value("bytes_total").toInteger() };
		if (bytesTotal > 0) msg += QString(" (%1%)").arg(int(100.0 * double(bytes) / double(bytesTotal)));
		else if (!sizeStr.isEmpty()) msg += QString(" (%1)").arg(sizeStr);
		msg += I18n::T("（■ ボタンで中止可）");
		if (!file.isEmpty()) msg += " — " + file;
		t->bot->SetStatus(msg);
	}
}

// The answer of a tool goes to whoever asked for it.
void ChatWindow::OnNasToolResult(int reqId, const QString& toolName, const QJsonObject& payload)
{
	const RequestId id{ RequestId::Of(reqId) };
	switch (id.kind)
	{
	case Req::Chat: OnChatTool(id.turn, toolName, payload); return;
	case Req::LooseSort: HandleLooseSortResult(id.turn, payload); return;
	case Req::References: OnReferencesUpdated(id.turn, payload); return;
	case Req::HistoryList:
		if (m_history) m_history->SetOperations(payload.value("operations").toArray());
		return;
	case Req::SortingList:
		// 6.1: the folder choice changed while this list was loading: load the new one instead.
		m_sortingStopped = false;
		if (m_sorting && m_sorting->RequestKey() != m_sortingReqKey) { RequestSorting(); return; }
		if (m_sorting) m_sorting->SetItems(payload);
		return;
	case Req::SortingPipeList:
		if (m_sorting) m_sorting->SetPipelinePresets(payload.value("presets").toArray());
		return;
	case Req::SortingPipeRun:
		// The window that asked was closed; a new one must not show its result.
		if (!std::exchange(m_sortingPipeStopped, false) && m_sorting) m_sorting->SetPipelineResult(payload);
		return;
	case Req::SortingPipeSave:
		QMessageBox::information(m_sorting ? (QWidget*)m_sorting : (QWidget*)this, I18n::T("パイプラインとして保存"),
			QString(I18n::T("「%1」を保存しました。チャットで「保存済みパイプライン」を使うか、一覧から選べます。")).arg(payload.value("name").toString()));
		if (m_sorting && !m_localMcp.HasPendingRequest(RequestId::Make(Req::SortingPipeList)))
			m_localMcp.CallTool(RequestId::Make(Req::SortingPipeList), "run_pipeline", QJsonObject{ { "action", "list" } });
		return;
	case Req::PipelineRun: OnPipelineDone(id.turn, toolName, payload); return;
	case Req::PipelineSave:
		QMessageBox::information(this, I18n::T("パイプラインとして保存"),
			QString(I18n::T("「%1」を保存しました。チャットで「保存済みパイプライン」を使うか、run_pipeline の一覧から選べます。")).arg(payload.value("name").toString()));
		return;
	case Req::Dashboard:
		m_dashboardStopped = false;
		if (m_sorting) m_sorting->SetDashboard(payload);
		return;
	case Req::TagsList:
	{
		const bool changed{ m_tagsCache != payload.value("tags").toArray() };
		m_tagsCache = payload.value("tags").toArray();
		// The menu was built from the previous list: refresh it in place if it is still open.
		if (changed && m_tagsMenu && m_tagsMenu->isVisible()) RebuildTagsMenu();
		return;
	}
	case Req::RulesCheck: OnRulesChecked(payload); return;
	case Req::NamesRead: if (m_names) m_names->SetTexts(id.turn, payload); return;
	case Req::HistoryUndo: OnHistoryUndone(payload); return;
	case Req::LocalStatus: OnLocalStatus(payload); return;
	case Req::LocalRefresh:
		if (m_localBadge) m_localBadge->setText(I18n::T("<span style='color:#8cb2f0'>⟳ 本文更新中…</span>"));
		if (m_localStatusTimer && !m_localStatusTimer->isActive()) m_localStatusTimer->start();
		m_localMcp.CallTool(RequestId::Make(Req::LocalContentRefresh), "refresh_content_index", QJsonObject{});
		return;
	case Req::LocalContentRefresh:
		if (m_localRefresh) m_localRefresh->setEnabled(true);
		RefreshLocalIndexBadge();
		return;
	case Req::Plan: OnButtonPlan(id.turn, payload); return;
	case Req::Page: OnPage(id.turn, payload); return;
	case Req::Execute: OnExecuted(id.turn, payload); return;
	case Req::Undo: OnUndone(id.turn, payload); return;
	}
}

// One finished tool of the AI's loop.
void ChatWindow::OnChatTool(int turnId, const QString& toolName, const QJsonObject& payload)
{
	if (!m_nasLoop.active || turnId != m_nasLoop.turnId) return;
	Turn* t{ Find(turnId) };
	if (!t || t->state == TurnState::Cancelled) return;
	LogActivity(*t, QString("← %1: %2").arg(toolName, ToolResultSummary(payload)));

	if (Tools::Is(toolName, Tools::Plan))
	{
		RememberLivePlan(payload);
		t->nasPlan = payload;
		t->nasPlanState = "pending";
		t->nasOpId.clear();
		t->nasOpSummary.clear();
	}
	const ResultTables::Step step{ toolName, m_nasLoop.currentToolArgs, payload, m_localMcp.Generation() };
	const ResultTables::Shown shown{ ResultTables::Show(step, t->nasResults, m_nasLoop.table, m_nasRowCache[t->id]) };
	QJsonObject llmPayload{ ResultTables::ForAi(step, shown, t->nasResults, QDir::homePath()) };
	// fix list 1.1 / 1.2
	if (ContentBlind(*t)) llmPayload = ::ContentBlind::Apply(llmPayload);

	m_nasLoop.batchResults.append(QJsonObject{
		{ "tool", toolName },
		{ "ok", true },
		{ "result", llmPayload }
	});
	RunNextNasTool();
}

void ChatWindow::OnNasToolError(int reqId, const QString& toolName, const QString& err)
{
	const RequestId id{ RequestId::Of(reqId) };
	switch (id.kind)
	{
	case Req::Chat:
	{
		if (!m_nasLoop.active || id.turn != m_nasLoop.turnId) return;
		if (Turn* lt{ Find(id.turn) }) LogActivity(*lt, QString(I18n::T("✖ %1 失敗: %2")).arg(toolName, Clip(err, 400)));
		m_nasLoop.batchResults.append(QJsonObject{
			{ "tool", toolName },
			{ "ok", false },
			{ "error", err }
		});
		RunNextNasTool();
		return;
	}
	case Req::LooseSort:
	{
		const int tid{ id.turn };
		if (tid != m_activeBulkPlanTurnId) return;   // B3: already stopped with ■: the cancel error is expected
		m_activeBulkPlanTurnId = 0;
		if (Turn* t{ Find(tid) })
		{
			t->state = TurnState::Error;
			t->error = err;
			Render(*t);
			SaveChat();
		}
		SetBusyUi();
		return;
	}
	case Req::References:
	{
		ReleaseOpLock(id.turn);
		if (Turn* t{ Find(id.turn) })
		{
			t->nasRefsState = "error";
			Render(*t);
			SaveChat();
			QMessageBox::warning(this, I18n::T("参照の更新エラー"), err);
		}
		SetBusyUi();
		return;
	}
	case Req::Dashboard:
	{
		const bool stopped{ std::exchange(m_dashboardStopped, false) };   // the window that asked was closed
		if (!m_sorting || !m_sorting->isVisible()) return;
		if (stopped) m_localMcp.CallTool(RequestId::Make(Req::Dashboard), "get_dashboard", QJsonObject{});
		else m_sorting->SetDashboardError(err);   // M21
		return;
	}
	case Req::PipelineSave:
	{
		QMessageBox::warning(this, I18n::T("パイプラインとして保存"), err); return;
	}
	case Req::SortingPipeSave:
	{
		QMessageBox::warning(m_sorting ? (QWidget*)m_sorting : (QWidget*)this, I18n::T("パイプラインとして保存"), err); return;
	}
	case Req::SortingPipeList:
	{
		if (m_sorting) m_sorting->SetPipelineBusy(m_localMcp.HasPendingRequest(RequestId::Make(Req::SortingPipeRun)) && !m_sortingPipeStopped, "✖ " + err); return;
	}
	case Req::SortingPipeRun:
	{
		if (!std::exchange(m_sortingPipeStopped, false) && m_sorting) m_sorting->SetPipelineError(err); return;
	}
	case Req::PipelineRun:
	{
		const int tid{ id.turn };
		if (tid != m_activePipelineRunTurnId) return;   // already stopped with ■
		m_activePipelineRunTurnId = 0;
		SetBusyUi();
		if (Turn* t{ Find(tid) })
		{
			t->state = TurnState::Error;
			t->error = (toolName == "run_pipeline" ? I18n::T("パイプラインを実行できませんでした: ") : QString()) + err;
			Render(*t);
			SaveChat();
		}
		return;
	}
	case Req::RulesCheck:
	case Req::TagsList:
	{
		return;
	}
	case Req::NamesRead: if (m_names) m_names->SetProblem(err); return;
	case Req::SortingList:
	{
		const bool stopped{ std::exchange(m_sortingStopped, false) };   // the window that asked was closed, and a new one is waiting
		if (m_sorting && m_sorting->isVisible() && (stopped || m_sorting->RequestKey() != m_sortingReqKey)) { RequestSorting(); return; }
		if (m_sorting) m_sorting->SetStatus("✖ " + err);
		return;
	}
	case Req::HistoryList:
		if (m_history) m_history->SetProblem(err);
		return;
	case Req::HistoryUndo:
	{
		m_historyUndoFailed = true;
		m_historyUndoOpId.clear();
		if (!m_historyUndoLock.isEmpty()) { OpLock::Release(m_historyUndoLock); m_historyUndoLock.clear(); }
		if (m_history) m_history->SetUndoBusy(false);
		SetBusyUi();
		if (m_history) m_history->SetStatus("✖ " + err);
		return;
	}
	case Req::LocalStatus:
	case Req::LocalRefresh:
	case Req::LocalContentRefresh:
	{
		if (m_localStatusTimer) m_localStatusTimer->stop();
		if (m_localRefresh) m_localRefresh->setEnabled(true);
		if (m_localBadge)
		{
			m_localBadge->setText(I18n::T("<span style='color:#e89ca3'>⚠ 索引エラー</span>"));
			m_localBadge->setToolTip(err);
		}
		return;
	}
	case Req::Plan:
	{
		const int tid{ id.turn };
		if (tid != m_activeBulkPlanTurnId) return; // already stopped with ■: the cancel error is expected
		m_activeBulkPlanTurnId = 0;
		if (Turn* t{ Find(tid) })
		{
			t->nasResults.insert("loading", false);
			if (t->nasPlan.isEmpty()) t->answer = I18n::T("計画を作成できませんでした: ") + err;
			Render(*t);
			SaveChat();
			QMessageBox::warning(this, I18n::T("一括計画エラー"), err);
		}
		SetBusyUi();
		return;
	}
	case Req::Page:
	{
		if (Turn* t{ Find(id.turn) })
		{
			t->nasResults.insert("loading", false);
			if (t->nasResults.contains("page_prev"))   // M10: back to the page whose rows are still shown
				t->nasResults.insert("page", t->nasResults.take("page_prev").toInt(1));
			Render(*t);
			QMessageBox::warning(this, I18n::T("ページ切替エラー"), err);
		}
		return;
	}
	case Req::Execute:
	{
		ReleaseOpLock(id.turn);
		if (Turn* t{ Find(id.turn) })
		{
			t->nasPlanState = "error";
			t->nasOpSummary = err;
			Render(*t);
			SaveChat();
		}
		SetBusyUi();
		return;
	}
	case Req::Undo:
	{
		ReleaseOpLock(id.turn);
		if (Turn* t{ Find(id.turn) })
		{
			// M20: a failed Undo leaves the plan as it was before ("cancelled" / "error" were overwritten with "done").
			t->nasPlanState = t->nasStateBeforeUndo.isEmpty() ? QString("done") : t->nasStateBeforeUndo;
			Render(*t);
			QMessageBox::warning(this, I18n::T("元に戻すエラー"), err);
		}
		SetBusyUi();
		return;
	}
	}
}

bool ChatWindow::TurnIsEnglish(const Turn& t) const { return ChatHistory::IsEnglish(m_turns, t); }

// ---- U13 content-blind AI ----------------------------------------------------------------------------

bool ChatWindow::ContentBlindSetting() { return QSettings().value("contentBlind", true).toBool(); }

bool ChatWindow::ContentSendAllowed() { return QSettings().value("allowContentSend", true).toBool(); }

// Cloud models never receive file contents. The bundled local llama-server keeps everything on the PC.
bool ChatWindow::ContentBlind(const Turn& t) const
{
	return ContentBlindSetting() && t.provider != "llama";
}

void ChatWindow::UpdatePrivacyBadge()
{
	if (!m_privacyBadge) return;
	const QString prov{ m_provider ? m_provider->currentData().toString() : QString() };
	const ChatMode mode{ m_mode ? ChatModeFromString(m_mode->currentData().toString()) : ChatMode::Local };
	// M14: with the local llama.cpp the text never leaves the PC, attachments and RAG included.
	const bool sendsText{ prov != "llama" && (!m_attachments.isEmpty() || mode == ChatMode::Rag
		|| (ContentSendAllowed() && !Projects::Get(m_projectId).files.isEmpty())) };
	QString text, tip;
	if (sendsText)
	{
		text = "⚠";
		tip = I18n::T("本文送信あり: 添付資料・プロジェクトのファイル・RAG の本文が AI に送られます。");
	}
	else if (prov == "llama")
	{
		text = "🖥";
		tip = I18n::T("ローカル処理: ローカルの llama.cpp で処理するため、データは PC の外に出ません。");
	}
	else if (ContentBlindSetting())
	{
		text = "🔒";
		tip = I18n::T("本文非送信: ファイルの中身（本文・抜粋・プレビュー）を AI に送りません。名前とフォルダ構成だけで整理します。");
	}
	else
	{
		text = "⚠";
		tip = I18n::T("本文送信 ON: 設定で「AI に本文を送らない」がオフです。検索の抜粋などが AI に送られます。");
	}
	m_privacyBadge->setText(text);
	m_privacyBadge->setToolTip(tip + I18n::T("\nクリックで設定を変更"));
}

// Earlier turns of this chat may hold document text (local model, attachment, RAG). Ask once before a cloud model sees them.
// withContent: this question sends text of files itself, so only what stayed on this PC until now is news to the user.
bool ChatWindow::ConfirmCloudAfterContent(const QString& provider, bool withContent)
{
	if (provider == "llama" || !ContentBlindSetting() || m_turns.isEmpty()) return true;
	const int agreed{ m_privacyWarnedChats.value(m_chatId, 0) };
	bool risky{ false };
	for (const Turn& h : m_turns)
	{
		if (h.id <= agreed) continue;
		const bool text{ !h.docText.isEmpty() || h.mode == ChatMode::Rag };
		if (h.provider == "llama" ? text || h.mode == ChatMode::Local || !h.oldMode.isEmpty() || !h.projectFiles.isEmpty() : text && !withContent) risky = true;
	}
	if (!risky) return true;
	const auto r{ QMessageBox::question(this, I18n::T("本文非送信の確認"),
		I18n::T("このチャットの以前のやり取り（ローカルモデル・添付資料・RAG）には、ファイルの本文が含まれている可能性があります。\n"
		"クラウドの AI に続けて送ると、その会話の流れも送られます。\n\n新しいチャットで始めることをおすすめします。このまま続けますか？"),
		QMessageBox::Yes | QMessageBox::No, QMessageBox::No) };
	if (r != QMessageBox::Yes) return false;
	m_privacyWarnedChats[m_chatId] = m_turns.last().id;
	return true;
}

void ChatWindow::CacheNasRows(int turnId, const QJsonObject& results)
{
	ResultTables::CacheRows(m_nasRowCache[turnId], m_localMcp.Generation(), results);
}
