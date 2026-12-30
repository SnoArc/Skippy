#include <QRegularExpression>
#include "NasMcpClient.h"
#include "ToolTable.h"
#include "I18n.h"
#include "AppConfig.h"

#include <QCryptographicHash>
#include <QDateTime>
#include <QMessageAuthenticationCode>
#include <QFile>
#include <QFileInfo>
#include <QJsonArray>
#include <QJsonDocument>
#include <QRandomGenerator>
#include <QTimer>

namespace
{
	void McpLog(const QString& line)
	{
		AppConfig::AppendNasDebugLog("MCP", line);
	}

	QString GenerateSecret()
	{
		QByteArray raw(16, Qt::Uninitialized);
		for (int i{ 0 }; i < 16; i += 4)
		{
			quint32 v{ QRandomGenerator::global()->generate() };
			raw[i] = char(v & 0xff);
			raw[i + 1] = char((v >> 8) & 0xff);
			raw[i + 2] = char((v >> 16) & 0xff);
			raw[i + 3] = char((v >> 24) & 0xff);
		}
		return QString::fromLatin1(raw.toHex());
	}
}

NasMcpClient::NasMcpClient(QObject* parent) : QObject(parent)
{
	connect(&m_proc, &QProcess::readyReadStandardOutput, this, &NasMcpClient::ReadOutput);
	connect(&m_proc, &QProcess::readyReadStandardError, this, [this]
		{
			QString err{ QString::fromUtf8(m_proc.readAllStandardError()).trimmed() };
			if (!err.isEmpty()) McpLog("stderr: " + err);
		});
	connect(&m_proc, &QProcess::errorOccurred, this, [this](QProcess::ProcessError e)
		{
			// C10: a Timedout from a wait* call is not fatal; the process is still running. Treating it as a crash
			// left m_initialized false while EnsureStarted() saw "Running", so every later call queued forever.
			if (e == QProcess::Timedout || e == QProcess::ReadError)
			{
				McpLog("process warning (" + m_label + "): " + m_proc.errorString());
				return;
			}
			m_initialized = false;
			McpLog("process error (" + m_label + "): " + m_proc.errorString());
			FailAllPending(m_label + I18n::T(" サーバーの起動に失敗しました: ") + m_proc.errorString());
			// F14: after a write error the process may still be "Running" but unusable: stop it (deferred, outside
			// its own signal) so the next EnsureStarted() starts a fresh one instead of queueing forever.
			if (e == QProcess::WriteError) QTimer::singleShot(0, this, [this] { Stop(); });
		});
	connect(&m_proc, &QProcess::finished, this, [this](int code, QProcess::ExitStatus)
		{
			m_initialized = false;
			QString err{ QString::fromUtf8(m_proc.readAllStandardError()).right(500).trimmed() };
			McpLog(QString("exited (%1) code=%2 err=%3").arg(m_label).arg(code).arg(err));
			FailAllPending(QString(I18n::T("%1 サーバーが終了しました (コード %2)%3"))
				.arg(m_label).arg(code).arg(err.isEmpty() ? QString() : ": " + err));
		});
}

NasMcpClient::~NasMcpClient()
{
	Stop(/*notifyPending=*/false);
}

#if !defined(NDEBUG) || defined(SKIPPY_DEV_TOOLS)
std::function<void(NasMcpClient&, int, const QString&, const QJsonObject&)> NasMcpClient::s_testCall;

void NasMcpClient::TestReply(int reqId, const QJsonObject& payload, const QString& error)
{
	for (auto it{ m_pending.begin() }; it != m_pending.end(); ++it)
	{
		if (it.value().reqId != reqId) continue;
		const PendingCall call{ TakePending(it.key()) };
		if (error.isEmpty()) emit ToolResult(call.reqId, call.toolName, payload);
		else emit ToolError(call.reqId, call.toolName, error);
		return;
	}
}

void NasMcpClient::TestProgress(int reqId, const QJsonObject& progress)
{
	for (const PendingCall& c : m_pending)
		if (c.reqId == reqId) { const PendingCall call{ c }; emit ToolProgress(call.reqId, call.toolName, progress); return; }
}
#endif

bool NasMcpClient::IsRunning() const
{
#if !defined(NDEBUG) || defined(SKIPPY_DEV_TOOLS)
	if (s_testCall) return true;
#endif
	return m_proc.state() == QProcess::Running;
}

bool NasMcpClient::EnsureStarted(const QString& exePath, QString* errorOut)
{
#if !defined(NDEBUG) || defined(SKIPPY_DEV_TOOLS)
	if (s_testCall) { m_generation = 1; m_initialized = true; m_secret = "test"; return true; }
#endif
	if (exePath.isEmpty() || !QFileInfo::exists(exePath))
	{
		if (errorOut)
			*errorOut = m_label + I18n::T(" の実行ファイルが見つかりません。「設定」からパスを確認するか、アプリを再ビルドしてください。");
		return false;
	}

	// B1: another path in Settings does not cut off a file operation; Skippy restarts the server when it is done.
	if (m_proc.state() == QProcess::Running && (m_exePath == exePath || HasPendingWrite()))
		return true;

	// Fails the old process's pending calls (their plan / op ids die with it).
	Stop();
	// A ToolError handler may have restarted the server re-entrantly.
	if (m_proc.state() == QProcess::Running && m_exePath == exePath)
		return true;
	m_generation++;
	m_exePath = exePath;
	m_secret = GenerateSecret();
	m_buffer.clear();
	m_initialized = false;

	m_proc.setWorkingDirectory(QFileInfo(exePath).absolutePath());
	m_proc.setProgram(exePath);
	m_startArgs = m_extraArgs;
	m_proc.setArguments(QStringList{ "--ui-confirm-only", "--confirm-secret", m_secret } + m_extraArgs);
	// record what the server was started with (secret hidden), so a language or protection mix-up
	// can be checked in nas_debug.log afterwards.
	McpLog(QString("start (%1) exe=%2 args=%3").arg(m_label, exePath, (QStringList{ "--ui-confirm-only", "--confirm-secret", "***" } + m_extraArgs).join(' ')));
	m_proc.start();

	if (!m_proc.waitForStarted(3000))
	{
		if (errorOut) *errorOut = m_label + I18n::T(" を起動できませんでした: ") + m_proc.errorString();
		// One that starts a moment later would run without "initialize", and the next call would take it for ready.
		Stop(false, 300);
		m_exePath.clear();
		return false;
	}

	m_initRpcId = m_nextRpcId++;
	SendJson(QJsonObject{
		{ "jsonrpc", "2.0" },
		{ "id", m_initRpcId },
		{ "method", "initialize" },
		{ "params", QJsonObject{
			{ "protocolVersion", "2024-11-05" },
			{ "capabilities", QJsonObject{} },
			{ "clientInfo", QJsonObject{ { "name", "Skippy" }, { "version", "1.0.0" } } }
		} }
	});
	return true;
}

bool NasMcpClient::HasPendingWrite() const
{
	for (const PendingCall& call : m_pending)
		if (Tools::Is(call.toolName, Tools::Writes)) return true;
	return false;
}

void NasMcpClient::Stop(bool notifyPending, int waitMs)
{
	if (m_proc.state() != QProcess::NotRunning)
	{
		m_proc.blockSignals(true);
		m_proc.closeWriteChannel();
		if (!m_proc.waitForFinished(waitMs)) m_proc.kill();
		m_proc.waitForFinished(500);
		m_proc.blockSignals(false);
	}
	m_initialized = false;
	m_queued.clear();
	if (m_pending.isEmpty()) return;

	// Detach first, then notify: a handler may issue new calls (or restart the server) re-entrantly.
	const QHash<int, PendingCall> pending{ m_pending };
	m_pending.clear();
	for (const PendingCall& call : pending)
		if (call.watchdog)
		{
			call.watchdog->stop();
			call.watchdog->deleteLater();
		}
	McpLog(QString("stopped (%1) pending=%2 notify=%3").arg(m_label).arg(pending.size()).arg(notifyPending));
	if (!notifyPending) return;
	for (const PendingCall& call : pending)
		emit ToolError(call.reqId, call.toolName, m_label + I18n::T(" サーバーが停止されたため、処理を中断しました。"));
}

bool NasMcpClient::HasPendingRequest(int reqId) const
{
	for (const PendingCall& call : m_pending)
		if (call.reqId == reqId) return true;
	return false;
}

NasMcpClient::PendingCall NasMcpClient::TakePending(int rpcId)
{
	PendingCall call{ m_pending.take(rpcId) };
	if (call.watchdog)
	{
		call.watchdog->stop();
		call.watchdog->deleteLater();
	}
	return call;
}

void NasMcpClient::CallTool(int reqId, const QString& toolName, const QJsonObject& arguments)
{
	int rpcId{ m_nextRpcId++ };
	McpLog(QString("call rpc=%1 req=%2 tool=%3 initialized=%4").arg(rpcId).arg(reqId).arg(toolName).arg(m_initialized));

	QJsonObject req{
		{ "jsonrpc", "2.0" },
		{ "id", rpcId },
		{ "method", "tools/call" },
		{ "params", QJsonObject{
			{ "name", toolName },
			{ "arguments", arguments }
		} }
	};

	// Streaming tools can legitimately run for a long time (a 20 GB copy takes ~20 min over SMB), so
	// they time out only after StreamingSilenceTimeoutMs without a progress frame. The server sends
	// progress at least every 120 ms while working, including mid-file for large files.
	const Tools::Speed speed{ Tools::SpeedOf(toolName) };
	const bool streaming{ speed == Tools::Speed::Streaming };
	// M19: slow tools walk folders / rewrite files without progress frames and can need more than 45 s.
	const int timeoutMs{ streaming ? StreamingSilenceTimeoutMs : speed == Tools::Speed::Slow ? SlowToolTimeoutMs : FastToolTimeoutMs };
	auto* watchdog{ new QTimer(this) };
	watchdog->setSingleShot(true);
	watchdog->setInterval(timeoutMs);
	connect(watchdog, &QTimer::timeout, this, [this, rpcId, timeoutMs, streaming]
		{
			if (!m_pending.contains(rpcId)) return;
			PendingCall call{ TakePending(rpcId) };
			McpLog(QString("timeout (%1) rpc=%2 tool=%3 streaming=%4").arg(m_label).arg(rpcId).arg(call.toolName).arg(streaming));
			// Ask the server to stop the orphaned work instead of letting it run on unseen (M19: every tool,
			// not only streaming ones: a timed-out update_references kept rewriting files unseen).
			if (IsRunning() && m_initialized)
				SendJson(QJsonObject{
					{ "jsonrpc", "2.0" },
					{ "method", "notifications/cancel" },
					{ "params", QJsonObject{ { "rpc_id", rpcId } } }
				});
			emit ToolError(call.reqId, call.toolName, streaming
				? QString(I18n::T("%1 サーバーから %2 秒間応答がないため中止しました。")).arg(m_label).arg(timeoutMs / 1000)
				: QString(I18n::T("%1 ツールがタイムアウトしました（%2秒）。")).arg(m_label).arg(timeoutMs / 1000));
		});
	m_pending.insert(rpcId, PendingCall{ reqId, toolName, watchdog });
	watchdog->start();
#if !defined(NDEBUG) || defined(SKIPPY_DEV_TOOLS)
	if (s_testCall) { s_testCall(*this, reqId, toolName, arguments); return; }
#endif

	if (!m_initialized)
	{
		m_queued.append(req);
		return;
	}
	SendJson(req);
}

void NasMcpClient::ExecutePlan(int reqId, const QString& planId, const QList<int>& excludedIndices)
{
	QJsonObject args{
		{ "plan_id", planId },
		{ "confirm_token", m_secret }
	};
	if (!excludedIndices.isEmpty())
	{
		QJsonArray ex;
		for (int i : excludedIndices) ex.append(i);
		args.insert("excluded_indices", ex);
	}
	CallTool(reqId, "execute_plan", args);
}

void NasMcpClient::UndoOperation(int reqId, const QString& opId, bool confirmPermanentCopyUndo)
{
	// The token never passes through the LLM: only this UI-click path sends it.
	QString token{ m_secret };
	if (!opId.isEmpty())
		token = QString::fromLatin1(QMessageAuthenticationCode::hash(
			("undo:" + opId).toUtf8(), m_secret.toUtf8(), QCryptographicHash::Sha256).toHex().left(32));
	QJsonObject args{
		{ "op_id", opId },
		{ "confirm_token", token }
	};
	if (confirmPermanentCopyUndo) args.insert("confirm_permanent_copy_undo", true);
	CallTool(reqId, "undo_operation", args);
}

void NasMcpClient::SavePipeline(int reqId, const QString& runId, const QString& name)
{
	CallTool(reqId, "save_pipeline", QJsonObject{ { "run_id", runId }, { "name", name }, { "confirm_token", m_secret } });
}

void NasMcpClient::UpdateReferences(int reqId, const QString& opId)
{
	// UI-click only, like Undo: the token never passes through the LLM.
	QString token{ m_secret };
	if (!opId.isEmpty())
		token = QString::fromLatin1(QMessageAuthenticationCode::hash(
			("refs:" + opId).toUtf8(), m_secret.toUtf8(), QCryptographicHash::Sha256).toHex().left(32));
	CallTool(reqId, "update_references", QJsonObject{ { "op_id", opId }, { "confirm_token", token } });
}

void NasMcpClient::CancelRequest(int reqId)
{
	if (!IsRunning()) return;
#if !defined(NDEBUG) || defined(SKIPPY_DEV_TOOLS)
	if (s_testCall) { s_testCall(*this, reqId, "<cancel>", {}); return; }
#endif
	if (!m_initialized)
	{
		// C11: a call still waiting for initialize is dropped here, so it can never run later.
		for (auto it{ m_pending.begin() }; it != m_pending.end(); ++it)
		{
			if (it.value().reqId != reqId) continue;
			const int rpcId{ it.key() };
			m_queued.removeIf([rpcId](const QJsonObject& q) { return q.value("id").toInt(-1) == rpcId; });
			PendingCall call{ TakePending(rpcId) };
			emit ToolError(call.reqId, call.toolName, I18n::T("キャンセルしました（ファイルは変更されていません）。"));
			return;
		}
		return;
	}
	for (auto it{ m_pending.begin() }; it != m_pending.end(); ++it)
	{
		if (it.value().reqId != reqId) continue;
		int rpcId{ it.key() };
		McpLog(QString("cancel rpc=%1 req=%2 tool=%3").arg(rpcId).arg(reqId).arg(it.value().toolName));
		SendJson(QJsonObject{
			{ "jsonrpc", "2.0" },
			{ "method", "notifications/cancel" },
			{ "params", QJsonObject{ { "rpc_id", rpcId } } }
		});
		return;
	}
}

void NasMcpClient::SendJson(const QJsonObject& obj)
{
	QByteArray payload{ QJsonDocument(obj).toJson(QJsonDocument::Compact) + '\n' };
	qint64 written{ m_proc.write(payload) };
	// C10: no blocking waitForBytesWritten (it froze the UI and raised Timedout); Qt flushes in the event loop.
	const bool flushed{ m_proc.bytesToWrite() == 0 };
	// H1: never write the confirm token to nas_debug.log.
	QString head{ QString::fromUtf8(payload.left(140)).trimmed() };
	if (!m_secret.isEmpty()) head.replace(m_secret, "***");
	head.replace(QRegularExpression(R"("confirm_token":"[^"]*"?)"), R"("confirm_token":"***")");
	McpLog(QString("send bytes=%1/%2 flushed=%3 state=%4 head=%5")
		.arg(written).arg(payload.size()).arg(flushed).arg((int)m_proc.state()).arg(head));
}

void NasMcpClient::ReadOutput()
{
	QByteArray chunk{ m_proc.readAllStandardOutput() };
	m_buffer += chunk;
	int nl;
	while ((nl = (int)m_buffer.indexOf('\n')) >= 0)
	{
		QByteArray line{ m_buffer.left(nl).trimmed() };
		m_buffer.remove(0, nl + 1);
		if (line.isEmpty() || line[0] != '{') continue;

		QJsonParseError pe{};
		QJsonDocument parsedDoc{ QJsonDocument::fromJson(line, &pe) };
		if (pe.error != QJsonParseError::NoError)
		{
			McpLog(QString("json parse error: %1 len=%2").arg(pe.errorString()).arg(line.size()));
			continue;
		}
		QJsonObject msg{ parsedDoc.object() };
		if (msg.value("method").toString() == "notifications/progress")
		{
			QJsonObject params{ msg.value("params").toObject() };
			int targetRpcId{ params.value("rpc_id").toInt(-1) };
			if (m_pending.contains(targetRpcId))
			{
				// L6: a copy: a slot of ToolProgress may cancel the call and remove it from m_pending.
				const PendingCall call{ m_pending[targetRpcId] };
				if (call.watchdog) call.watchdog->start(); // still alive: restart the silence window
				emit ToolProgress(call.reqId, call.toolName, params);
			}
			continue;
		}
		int rpcId{ msg.value("id").toInt(-1) };
		McpLog(QString("parsed rpc=%1 lineLen=%2").arg(rpcId).arg(line.size()));

		if (rpcId == m_initRpcId)
		{
			if (msg.contains("error"))
			{
				// C11: a failed initialize must not flush the queued (possibly write) calls.
				McpLog("initialize failed: " + QString::fromUtf8(QJsonDocument(msg.value("error").toObject()).toJson(QJsonDocument::Compact)));
				FailAllPending(m_label + I18n::T(" サーバーの起動に失敗しました: ") + msg.value("error").toObject().value("message").toString());
				QTimer::singleShot(0, this, [this] { Stop(); });   // F14: restart cleanly on the next call
				continue;
			}
			m_initialized = true;
			const QJsonObject info{ msg.value("result").toObject().value("serverInfo").toObject() };
			McpLog(QString("initialized ok (%1) lang=%2 build=%3 queued=%4").arg(m_label, info.value("lang").toString("?"),
				info.value("build").toString("?")).arg(m_queued.size()));
			// started with --lang en but the server does not report English → an old server binary
			// (older servers ignore --lang and do not report it). Say so instead of mixing languages silently.
			const int li{ (int)m_startArgs.indexOf("--lang") };
			if (li >= 0 && li + 1 < m_startArgs.size() && info.value("lang").toString() != m_startArgs[li + 1])
				emit ServerNotice(m_label + QString(I18n::T(" サーバー（%1）は言語「%2」に対応していない古い版です。サーバーの返す文が日本語のままになります。LocalFiles.Mcp をビルドし直してください。"))
					.arg(QDir::toNativeSeparators(m_exePath), m_startArgs[li + 1]));
			SendJson(QJsonObject{
				{ "jsonrpc", "2.0" },
				{ "method", "notifications/initialized" }
			});
			auto queued{ m_queued };
			m_queued.clear();
			// C11: only calls still pending (not timed out / cancelled meanwhile) are sent.
			for (const QJsonObject& q : queued)
				if (m_pending.contains(q.value("id").toInt(-1))) SendJson(q);
			continue;
		}

		if (!m_pending.contains(rpcId)) continue;
		PendingCall call{ TakePending(rpcId) };

		if (msg.contains("error"))
		{
			QString err{ msg.value("error").toObject().value("message").toString(I18n::T("MCP エラー")) };
			emit ToolError(call.reqId, call.toolName, err);
			continue;
		}

		QJsonObject res{ msg.value("result").toObject() };
		QJsonObject payload;
		if (res.value("structuredContent").isObject())
		{
			payload = res.value("structuredContent").toObject();
		}
		else
		{
			QJsonArray content{ res.value("content").toArray() };
			if (!content.isEmpty())
			{
				QString txt{ content.first().toObject().value("text").toString() };
				QJsonDocument parsed{ QJsonDocument::fromJson(txt.toUtf8()) };
				if (parsed.isObject()) payload = parsed.object();
				else payload.insert("text", txt);
			}
		}

		if (res.value("isError").toBool())
		{
			QString err{ payload.value("error").toString() };
			if (err.isEmpty()) err = payload.value("text").toString(I18n::T("ツール実行エラー"));
			emit ToolError(call.reqId, call.toolName, err);
		}
		else
		{
			emit ToolResult(call.reqId, call.toolName, payload);
		}
	}
}

void NasMcpClient::FailAllPending(const QString& reason)
{
	auto copy{ m_pending };
	for (auto& call : m_pending)
		if (call.watchdog) call.watchdog->deleteLater();
	m_pending.clear();
	m_queued.clear();
	for (auto it{ copy.begin() }; it != copy.end(); ++it)
		emit ToolError(it.value().reqId, it.value().toolName, reason);
}
