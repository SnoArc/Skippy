#pragma once
#include <QHash>
#include <QJsonObject>
#include <QList>
#include <QObject>
#include <QPointer>
#include <QProcess>
#include <QStringList>
#include <functional>

class QTimer;

// Persistent stdio MCP JSON-RPC 2.0 client for LocalFiles.Mcp.exe (this PC only; the name is from the first version).
// Launches it with --ui-confirm-only --confirm-secret <token> so only C++ UI clicks
// (ExecutePlan / UndoOperation) can perform filesystem writes.
class NasMcpClient : public QObject
{
	Q_OBJECT
public:
	explicit NasMcpClient(QObject* parent = nullptr);
	~NasMcpClient() override;

	void SetLabel(const QString& label) { m_label = label; }
	// Extra command-line arguments appended after the confirm-secret arguments on the next start
	// (e.g. LocalFiles.Mcp's repeatable --protect-path <dir>). Takes effect on the next (re)start.
	void SetExtraArguments(const QStringList& args) { m_extraArgs = args; }
	// LocalFiles.Mcp verifies a per-operation undo token = hex(HMAC-SHA256(secret, "undo:" + opId))[0..32]
	// instead of the raw secret.
	bool EnsureStarted(const QString& exePath, QString* errorOut = nullptr);
	// Stops the server process. Every pending call is failed with ToolError (so Execute / Undo never stay
	// "running"), unless notifyPending is false (destructors).
	// waitMs: how long the server may take to exit after its input is closed before it is killed.
	void Stop(bool notifyPending = true, int waitMs = 1200);
	// True while a call that changes files (execute / undo / reference update) is still running.
	bool HasPendingWrite() const;
	bool IsRunning() const;
	// True while a call with this reqId is waiting for its response.
	bool HasPendingRequest(int reqId) const;
	// Increments each time a new MCP process is started. Plans (plan_id) live only in the
	// memory of the process that created them, so a plan is executable only within its generation.
	int Generation() const { return m_generation; }

	// Invokes a read-only or plan_* MCP tool. Emits ToolResult / ToolError with reqId.
	void CallTool(int reqId, const QString& toolName, const QJsonObject& arguments);
	// UI-only write/undo calls: automatically inject the private confirm_token.
	void ExecutePlan(int reqId, const QString& planId, const QList<int>& excludedIndices = {});
	void UndoOperation(int reqId, const QString& opId, bool confirmPermanentCopyUndo = false);
	// UI-only "Save as pipeline" (the server checks the confirm secret).
	void SavePipeline(int reqId, const QString& runId, const QString& name);
	void UpdateReferences(int reqId, const QString& opId);
	void CancelRequest(int reqId);

#if !defined(NDEBUG) || defined(SKIPPY_DEV_TOOLS)
	// Developer hook --test-replay: no server is started; every call (and "<cancel>") goes to this function instead.
	static std::function<void(NasMcpClient&, int reqId, const QString& toolName, const QJsonObject& args)> s_testCall;
	void TestReply(int reqId, const QJsonObject& payload, const QString& error = {});
	void TestProgress(int reqId, const QJsonObject& progress);
#endif

signals:
	void ToolProgress(int reqId, const QString& toolName, const QJsonObject& progress);
	void ToolResult(int reqId, const QString& toolName, const QJsonObject& payload);
	void ToolError(int reqId, const QString& toolName, const QString& error);
	// the server does not answer in the language it was started with (an outdated LocalFiles.Mcp.exe).
	void ServerNotice(const QString& text);

private:
	struct PendingCall
	{
		int reqId{ 0 };
		QString toolName;
		// Fast tools: fixed deadline. Streaming tools (execute_plan, undo_operation,
		// plan_local_results): inactivity watchdog, restarted on every progress frame.
		QPointer<QTimer> watchdog;
	};

	// Fixed timeout for quick read-only / plan tools.
	static constexpr int FastToolTimeoutMs{ 45000 };
	static constexpr int SlowToolTimeoutMs{ 180000 };
	// Streaming tools fail only after this much silence (no progress frame), however long they run.
	static constexpr int StreamingSilenceTimeoutMs{ 180000 };

	// Removes a pending call and disposes of its watchdog timer.
	PendingCall TakePending(int rpcId);
	void SendJson(const QJsonObject& obj);
	void ReadOutput();
	void FailAllPending(const QString& reason);

	QProcess m_proc;
	QByteArray m_buffer;
	QString m_label{ "LOCAL MCP" };
	QString m_exePath;
	QString m_secret;
	QStringList m_extraArgs;
	QStringList m_startArgs;   // the extra arguments the running process was started with
	bool m_initialized{ false };
	int m_nextRpcId{ 1 };
	int m_initRpcId{ 0 };
	int m_generation{ 0 };
	QHash<int, PendingCall> m_pending;
	QList<QJsonObject> m_queued;
};
