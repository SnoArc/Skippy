#pragma once
#include "ChatStore.h"
#include "ChatTypes.h"
#include "DocReader.h"
#include "LlmClient.h"
#include "NasMcpClient.h"
#include "NewFiles.h"
#include "Projects.h"
#include "RequestId.h"
#include "ResultTables.h"
#include "Retriever.h"

#include <QAbstractNativeEventFilter>
#include <QDateTime>
#include <QDialog>
#include <QIcon>
#include <QJsonArray>
#include <QMainWindow>
#include <QPair>
#include <QPointer>
#include <QProcess>

class QComboBox;
class QFrame;
class QLabel;
class QListWidget;
class QMenu;
class QPushButton;
class QScrollArea;
class QSplitter;
class QTimer;
class QToolButton;
class QVBoxLayout;
class ComposerEdit;
class ElidedLabel;
class RagPanel;

// Skippy: 日本語 3ペイン (サイドバー | チャット | ナレッジベース).
class ChatWindow : public QMainWindow, public QAbstractNativeEventFilter
{
	Q_OBJECT
	friend struct DevWindowTest;   // developer hook --test-windows
	friend struct DevReplayTest;   // developer hook --test-replay
public:
	explicit ChatWindow(QWidget* parent = nullptr);
	~ChatWindow() override;
	void ShowFirstSetup();   // once, on a PC where Skippy was never used
	void StartQuickOpen();   // the shortcut and the tray icon; again after the settings changed
	void StartNewFileAlerts();
	static QIcon AppIcon();
#if !defined(NDEBUG) || defined(SKIPPY_DEV_TOOLS)
	// Developer hook (--test-chat): runs the real chat loop for each question in a fresh chat, writes the turns as
	// JSON to outPath, deletes the test chat and quits. Plans are only created, never executed.
	void RunTestChat(const QStringList& questions, const QString& mode, const QString& provider, const QString& model,
		const QString& outPath, int timeoutSec);
	// Developer hook (--test-sort): opens the sort window on a folder, saves a screenshot and the rows as JSON,
	// optionally sets the profile destination on rows without one (and saves again). Never creates a plan.
	void RunTestSort(const QString& outBase, const QString& folder, bool subfolders, const QString& profileDest);
	// Developer hook (--test-pipeline): launcher run → screenshot of the card → CSV plan (never executed) →
	// screenshot → JSON of the turns; the test chat is deleted.
	void RunTestPipeline(const QString& outBase, const QString& preset, const QString& folder, const QString& planDir);
#endif

protected:
	bool eventFilter(QObject* obj, QEvent* e) override;
	// UI zoom like Claude Code: Ctrl + mouse wheel, Ctrl+= / Ctrl+- / Ctrl+0 (reset). dir: +1 bigger, -1 smaller, 0 reset.
	void StepZoom(int dir);
	void ApplyZoomNow();
	QTimer* m_zoomTimer{};
	QLabel* m_zoomBadge{};
	QTimer* m_zoomBadgeTimer{};
	int m_zoomWheelAccum{ 0 };
	void showEvent(QShowEvent* e) override;
	// A4 / D5: asks before closing while files are being changed or an AI is being installed.
	void closeEvent(QCloseEvent* e) override;
	bool nativeEventFilter(const QByteArray& type, void* message, qintptr* result) override;
	void dragEnterEvent(QDragEnterEvent* e) override;
	void dropEvent(QDropEvent* e) override;

private:
	static constexpr int MaxNasSteps{ 6 };

	// ui
	void BuildUi();
	QWidget* BuildSidebar();
	QWidget* BuildHeader();
	QWidget* BuildComposer();
	void SaveChoices();
	void FillModelList();
	void FillEffortList();
	void RefreshModels(const QString& provider);     // Google / Claude: ask the CLI for its current models
	void OnModelsChanged(const QString& provider);   // shows the new list, keeps the user's choice
	void UpdateModeUi();
	void UpdateGreeting();
	void RefreshKeyState();
	void CheckClaudeSignIn();
	void CheckClaudeUpdate();
	QString ClaudeUpdateNotice() const;
	void CheckGoogleSignIn();
	void CheckLlamaStatus();
	void RefreshChatList();
	void SelectCurrentChatInList();
	void UpdateTitle();
	void SetBusyUi();
	void UpdateQuickChips(const QString& mode);
	void SetComposerFocused(bool on);

	// actions
	void StartRetriever();
	void Send();
	void SendPrompt(const QString& text);            // from a button: what is typed and attached for the next message stays
	bool m_sendPrompt{ false };
	QPointer<QProcess> m_claudeCheck, m_googleCheck;
	void EndCheck(QPointer<QProcess>& check);
	QStringList m_attachErrors;
	QStringList m_ragAsked;                          // what the running question was searched in
	bool m_saveFailed{ false };
	void CancelCurrent();
	void NewChat();
	void OpenChat(const QString& chatId);
	void DeleteChat(const QString& chatId);
	void ShowChatMenu(const QString& chatId, const QPoint& at);
	void RenameChat(const QString& chatId);
	void ExportChat(const QString& chatId, const QString& path = QString());   // path: only for the test, no file dialog
	void OpenSettings();
	bool FileWorkRunning() const;                    // execute / undo / reference update, including its follow-up question
	void AskBeforeClose(bool fileWork);
	void CloseWhenFilesDone(bool stopping, const QList<int>& watched, bool historyUndo);          // waits (window stays open), then closes; stays open after an error
	// B1: restarts a server for new settings, but never in the middle of a file operation: then as soon as it is done.
	// True = it has to wait.
	bool StopServerWhenIdle(NasMcpClient& mcp, bool& later);
	void ApplyLateServerStops();
	QPointer<class QMessageBox> m_closeBox;
	bool m_closeNow{ false };
	bool m_stopLocalLater{ false };
	QTimer* m_lateStopTimer{};
	void AttachFiles(QStringList paths = {});   // added to the files that are attached already
	void RemoveAttachment(int key);
	void ClearAttachments();
	void ReadNextAttachment();
	bool AttachmentsReady() const;
	void UpdateChips();

	// conversation (RAG & Normal)
	void Dispatch(Turn& t);
	void OnContext(int id, const QJsonObject& ctx);
	void FormatRagParts(const QJsonArray& parts, QString& excerpts, QStringList& src);
	void Retry(int id);

	// このPC: MCP tool loop & UI-only Execute / Undo ("Nas" in the names is from an earlier version)
	void RefreshLocalIndexBadge();
	// Badge poll tick: refreshes only while the Local server is running; never (re)spawns it.
	void PollLocalIndexBadge();
	void StopLocalBadgePolling(const QString& errorText, const QString& tooltip);
	void ConfigureLocalMcpArgs();
	void TriggerLocalIndexRefresh();
	void StartNasTurn(Turn& t);
	void SendNasStep(Turn& t);
	void HandleNasLlmReply(Turn& t, const QString& answer, const QString& thinking, const QString& info);
	void RunNextNasTool();
	void OnNasToolProgress(int reqId, const QString& toolName, const QJsonObject& progress);
	void OnNasToolResult(int reqId, const QString& toolName, const QJsonObject& payload);
	void OnNasToolError(int reqId, const QString& toolName, const QString& err);
	// ... the answer for each kind of request (RequestId.h)
	void OnReferencesUpdated(int turnId, const QJsonObject& payload);
	void OnPipelineDone(int turnId, const QString& toolName, const QJsonObject& payload);
	void OnRulesChecked(const QJsonObject& payload);
	void OnHistoryUndone(const QJsonObject& payload);
	void OnLocalStatus(const QJsonObject& payload);
	void OnButtonPlan(int turnId, const QJsonObject& payload);
	void OnPage(int turnId, const QJsonObject& payload);
	void OnExecuted(int turnId, const QJsonObject& payload);
	void OnUndone(int turnId, const QJsonObject& payload);
	void OnChatTool(int turnId, const QString& toolName, const QJsonObject& payload);
	void ExecuteNasPlan(int turnId);
	void CancelNasPlan(int turnId);
	void StopNasOp(int turnId);
	void UndoNasOp(int turnId);
	void UpdateNasRefs(int turnId);
	void SweepEmptiedFolders(int turnId);
	void OpenHistory();
	void OpenSorting(bool shallowTab = false, const QString& folder = {});   // folder: this one instead of the last choice
	// New files (ChatWindowAlerts.cpp)
	void LookForNewFiles();
	static QString NewFilesText(const NewFiles::Alert& a);
	void ShowNewFiles();
	void AnswerNewFiles(bool sort);
	NewFiles m_newFiles;
	QList<NewFiles::Alert> m_newAlerts;   // not answered yet; the first one is shown
	QTimer* m_newFilesTimer{};
	QSet<QString> m_newMentioned;         // by the tray icon
	QDateTime m_newMentionedAt;
	bool m_newBalloon{ false };           // the last message of the tray icon was about new files
	QWidget* m_newBar{};
	QLabel* m_newLabel{};
	QPushButton* m_newSort{};
	void UpdateSlashFeedback();
	// "/" commands (ChatWindowCommands.cpp)
	void UpdateCommandMenu();
	void PlaceCommandMenu();
	bool CommandMenuKey(class QKeyEvent* k);
	void AcceptCommand(bool writeOnly);
	void WriteCommand(const QString& text);
	bool CommandWithoutAi() const;
	bool RunCommand(QString& question, bool& message);
	void ChooseModel(const QString& words);
	void OpenCommands();
	void OpenMemory();
	// ChatWindowTray.cpp
	void UpdateTray();
	bool StaysInTray() const;
	void BringUp();
	void HideToTray();
	void ToggleFromAnywhere();
	void Quit();
	class QuickOpen* m_quick{};
	class QSystemTrayIcon* m_tray{};
	bool m_quitting{ false };                      // "Quit" in the tray menu: closing really closes
	QList<QPointer<QDialog>> m_hiddenDialogs;      // come back with the window
	void ShowNote(const QString& text);
	void StartToolTurn(const QString& tool, QJsonObject args, const QString& question);
	void OnToolTurnDone(Turn& t, const QString& tool, const QJsonObject& payload);
	static QString ToolTurnBusyText(const QString& tool);
	class QTreeWidget* m_commandMenu{};
	bool m_commandMenuClosed{ false };   // Esc: stays away until the next "/"
	bool m_noAiCommand{ false };         // what is typed runs without an AI
	void RebuildTagsMenu();
	void OpenResultsTurn(const QString& tool, QJsonObject args, const QString& title, const QString& question);
	void SaveCurrentSearch();
	void RequestSorting();
	void SavePipelineFromRun(int turnId);
	// Unified Sort + Deep Filter (pipeline) helpers
	void StartPipelineRun(const QString& preset, const QString& folder, const QJsonArray& stages, const QString& label,
		const QJsonObject& extraArgs = QJsonObject{});
	void PlanPipelineOutputFromRun(int turnId);
	bool OpenPipelineOutputDialog(const QString& runId, QWidget* parentOverride = nullptr);
	void RequestPipelineOutputPlan(const QJsonObject& args, const QString& question);
	void SubmitSortingOrganizePlan(const QString& operation, const QList<QPair<QString, QString>>& items);
	// "/sort find the loose files" runs one fixed path (suggest_sorting -> plan_organize), no AI choices.
	static bool IsLooseFilesRequest(const QString& rest);
	void StartLooseSort(const QString& question);
	void RunLooseSort(Turn& t);
	void RunPipelineTurn(Turn& t);
	int TurnIndex(int id) const;   // position in m_turns (a retried turn has a new id but keeps its place), or m_turns.size()
	void HandleLooseSortResult(int turnId, const QJsonObject& payload);
	int m_activePipelineRunTurnId{ 0 };
	bool m_sortingStopped{ false }, m_dashboardStopped{ false }, m_sortingPipeStopped{ false };   // stopped because the sorting window was closed
	QString m_sortingReqKey;   // 6.1: folder choice of the sort list being loaded
	void SaveRuleFromPlan(int turnId);
	void RunRule(const QString& name);
	void CheckRules();
	void RebuildRulesMenu();
	void RequestHistory(const QString& query);
	bool TurnIsEnglish(const Turn& t) const;
	void ChangeNasPage(int turnId, int newPage);
	void CopyAllNasResults(int turnId);
	void ActSelectedNasResults(int turnId, const QString& action, QStringList paths);
	QStringList m_pendingDupKeeps;     // grouped duplicate view: originals to keep for the next "recycle_dups" plan
	bool m_nameHintActive{ false };    // "Type my own name": the chat box hint asks for a folder name until the next send
	// The selected AI is not installed: Send is greyed out and a notice points to Settings (nothing is installed by force).
	QWidget* m_aiMissingBar{};
	QLabel* m_aiMissingLabel{};
	QPushButton* m_aiMissingOpen{};    // "Set up an AI"
	QPushButton* m_claudeUpdate{};     // in the same bar when the Claude CLI is old: update now / later
	QPushButton* m_claudeLater{};
	QString m_newClaude;               // the version to update to, empty = nothing to tell
	QString m_claudeUpdateError;
	QString AiMissingReason() const;
	QString AiNotice() const;      // shown in the same bar, but Send stays usable
	void OpenSetup();
	bool m_newUser{ false };
	bool m_claudeChecked{ false }, m_googleChecked{ false };   // the sign-in state is known
	void UpdateAiAvailability();
	void CacheNasRows(int turnId, const QJsonObject& results);
	// Cross-server / cross-instance destination lock (OpLock.h) held while Execute / Undo runs.
	bool AcquireOpLock(Turn& t, const QString& what);
	void ReleaseOpLock(int turnId);

	Turn* Find(int id);
	void AddBubbles(Turn& t);
	void Render(Turn& t);
	void RenderWaitingOnly(Turn& t);
	void ClearView();
	void SaveChat();
	void ShowChat(const ChatStore::LoadedChat& loaded);
	void ScrollToBottom();
	bool Busy() const;

	Retriever m_retriever;
	LlmClient m_llm;
	NasMcpClient m_localMcp;
	DocReader m_reader;

	struct NasLoop
	{
		bool active{ false };
		int turnId{ 0 };
		QList<ChatMessage> scratch;
		QList<QPair<QString, QJsonObject>> queue;
		QJsonArray batchResults;
		QStringList toolsUsed;
		QString currentToolName;
		QJsonObject currentToolArgs;
		ResultTables::Numbering table;   // the turn's result table and its row numbers
		// U12: one extra LLM round after a plan came back with 0 items (e.g. a missing parent folder).
		bool planRecoveryUsed{ false };
		// One reminder when a model says a plan was created but called no plan tool.
		bool fakePlanNudged{ false };
		// Step-cap wrap-up: one final no-tool LLM round when MaxNasSteps is reached so raw tool_calls JSON is never printed.
		bool stepCapWrapUpSent{ false };
		// "create folder X and move files there" must be ONE move/copy plan, not a folder-only plan.
		bool folderOnlyNudged{ false };
		// A copy plan without the files of something the user asked for goes back to the AI once; then the answer says it.
	} m_nasLoop;

	QList<Turn> m_turns;
	ResultTables::RowCache m_nasRowCache;
	// Turn id whose UI 「一致 N件をすべてコピー…」 scan is running; 0 = none.
	int m_activeBulkPlanTurnId{ 0 };
	// turn id -> OpLock id
	QHash<int, QString> m_opLocks;
	// plan_id -> NasMcpClient::Generation() of the server process that holds the plan.
	QHash<QString, int> m_livePlans;
	void RememberLivePlan(const QJsonObject& plan);
	// Projects (ChatWindowProjects.cpp)
	static constexpr int ProjectRole{ Qt::UserRole + 1 };   // in m_chats: the row of a project
	void AddProjectRow(const Projects::Project& p, int chats, bool open);
	static bool ProjectOpen(const QString& id);
	static void SetProjectOpen(const QString& id, bool open);
	void ShowProjectMenu(const QString& id, const QPoint& at);
	QString EditProject(const QString& id);
	void NewProject();
	void DeleteProject(const QString& id);
	void StartInProject(const QString& id);
	void FillMoveMenu(QMenu* menu, const QString& chatId);
	void MoveChat(const QString& chatId, const QString& project);
	void ProjectCommand(const QString& words);
	static bool ProjectFilesAllowed(const QString& provider);
	QString ProjectPrompt(const Turn& t) const;
	QString ProjectFilesFor(Turn& t);
	QString m_projectId;   // of the open chat; empty = none
	QString m_chatId;
	QDateTime m_chatCreated;
	int m_nextId{ 1 };

	QSplitter* m_splitter{};
	QWidget* m_sidebar{};
	QToolButton* m_sidebarToggle{};
	RagPanel* m_rag{};
	// Better names from what is in the files (ChatWindowNames.cpp)
	static QStringList FilesToName(const QString& folder);   // newest first
	void OpenNames(const QStringList& paths);
	void StartPlanTurn(const QString& question, const QString& answer, const QString& tool, const QJsonObject& args);
	class NamesDialog* m_names{};   // while it is open
	void OpenPhotos(const QString& folder);   // ChatWindowPhotos.cpp
	static QString PhotosSummary(const QJsonObject& photos);
	void ShowPreview(const QString& path, bool open);
	class PreviewPanel* m_preview{};
	QToolButton* m_ragToggle{};
	class QLineEdit* m_chatSearch{};
	QListWidget* m_chats{};
	ElidedLabel* m_title{};
	QLabel* m_localBadge{};
	QToolButton* m_localRefresh{};
	QToolButton* m_toolsBtn{};
	QMenu* m_tagsMenu{};
	QMenu* m_rulesMenu{};
	QPointer<class HistoryDialog> m_history;
	QString m_historyQuery;
	QString m_historyUndoOpId;
	bool m_historyUndoFailed{ false };   // result of the last Undo from 操作履歴
	QString m_historyUndoLock;
	QMap<QString, int> m_rulePending;
	QTimer* m_rulesTimer{};
	QToolButton* m_sortBtn{};
	QPointer<class SortingDialog> m_sorting;
	QJsonArray m_tagsCache;
	// U13 content-blind AI
	QToolButton* m_privacyBadge{};
	QHash<QString, int> m_privacyWarnedChats;   // chat, last turn the user agreed to send on
	bool ContentBlind(const Turn& t) const;
	static bool ContentBlindSetting();
	// BUG-15: the last copy/move folder is remembered per chat, so another chat never pre-fills it.
	QString BulkDirKey() const { return "bulkDirByChat/" + (m_chatId.isEmpty() ? QString("_new") : m_chatId); }
	static bool ContentSendAllowed();
	void UpdatePrivacyBadge();
	bool ConfirmCloudAfterContent(const QString& provider, bool withContent);
	QPushButton* m_keyStateBtn{};
	QLabel* m_hello{};      // "Skippy", or a greeting when the user gave a name
	QLabel* m_helloSub{};
	QList<QPushButton*> m_quickChips;
	QComboBox* m_mode{};
	QComboBox* m_provider{};
	QComboBox* m_model{};
	QComboBox* m_effort{};
	bool m_claudeSignedIn{ false };
	bool m_googleSignedIn{ false };
	bool m_llamaReady{ false };

	QScrollArea* m_scroll{};
	QVBoxLayout* m_list{};
	QWidget* m_empty{};
	QFrame* m_composerBox{};
	QLabel* m_slashPill{};
	ComposerEdit* m_input{};
	QToolButton* m_send{};
	QToolButton* m_stop{};
	QString m_ragStateLine;

	struct Attachment
	{
		int key{ 0 };
		QString path, name, text, cache, status;
		bool ready{ false };
		QLabel* chip{};
	};
	QList<Attachment> m_attachments;   // read one after the other, in this order
	Attachment* AttachmentOf(int key);
	int m_nextAttachment{ 1 };
	int m_readingAttachment{ 0 };      // key; 0 = none
	QScrollArea* m_chips{};            // one chip per file, above the text box

	QTimer* m_dots{};
	QTimer* m_streamTimer{};
	int m_streamTurnId{ 0 };
	QTimer* m_localStatusTimer{};
	int m_dotPhase{ 0 };
	bool m_filling{ false };
};
