#include "Retriever.h"
#include "I18n.h"
#include "AppConfig.h"

#include <QDir>
#include <QFileInfo>
#include <QJsonArray>
#include <QJsonDocument>

namespace
{
	constexpr int RagIdleTimeoutMs{ 5 * 60 * 1000 }; // unload models after 5 min idle -> 0 MB RAM
}

Retriever::Retriever(QObject* parent) : QObject(parent)
{
	m_idleTimer.setSingleShot(true);
	connect(&m_idleTimer, &QTimer::timeout, this, [this]
		{
			if (!HasPending() && IsRunning())
			{
				AppConfig::AppendNasDebugLog("RAG", "idle timeout reached — stopping RAG engine to free RAM");
				Stop(300);
			}
		});

	connect(&m_proc, &QProcess::readyReadStandardOutput, this, &Retriever::ReadOutput);
	connect(&m_proc, &QProcess::readyReadStandardError, this, [this]
		{
			const QString err{ QString::fromUtf8(m_proc.readAllStandardError()).trimmed() };
			if (!err.isEmpty()) AppConfig::AppendNasDebugLog("RAG", "stderr: " + err.left(800));
		});
	connect(&m_proc, &QProcess::errorOccurred, this, [this](QProcess::ProcessError e)
		{
			if (e == QProcess::Timedout || e == QProcess::ReadError)
			{
				AppConfig::AppendNasDebugLog("RAG", "process warning: " + m_proc.errorString());
				return;
			}
			if (e == QProcess::Crashed) return;   // "finished" follows and tells
			if (m_proc.state() == QProcess::Running)   // it reads nothing any more: end it, or every later question waits for ever
			{
				AppConfig::AppendNasDebugLog("RAG", "process error, stopping: " + m_proc.errorString());
				m_proc.kill();
				return;
			}
			auto pending{ m_queued };
			auto inFlight{ m_inFlightIds };
			m_ready = false;
			m_inFlightIds.clear();
			m_queued.clear();
			m_idleTimer.stop();
			QString msg{ I18n::T("RAG 検索エンジンを起動できませんでした: ") + m_proc.errorString() };
			AppConfig::AppendNasDebugLog("RAG", "process error: " + m_proc.errorString());
			emit Error(-1, msg);
			for (int fid : inFlight)
				if (fid >= 0) emit Error(fid, msg);
			for (const QJsonObject& q : pending)
				if (int qid{ q.value("request_id").toInt(-1) }; qid >= 0) emit Error(qid, msg);
		});
	connect(&m_proc, &QProcess::finished, this, [this](int code, QProcess::ExitStatus)
		{
			bool wasReady{ m_ready };
			auto pending{ m_queued };
			auto inFlight{ m_inFlightIds };
			m_ready = false;
			m_inFlightIds.clear();
			m_queued.clear();
			m_idleTimer.stop();
			QString err{ QString::fromUtf8(m_proc.readAllStandardError()).right(800).trimmed() };
			AppConfig::AppendNasDebugLog("RAG", QString("exited code=%1 wasReady=%2 err=%3").arg(code).arg(wasReady ? 1 : 0).arg(err));
			QString msg{ QString(I18n::T("RAG 検索エンジンが停止しました (終了コード %1)%2"))
				.arg(code).arg(wasReady || err.isEmpty() ? QString() : ":\n" + err) };
			emit Error(-1, msg);
			for (int fid : inFlight)
				if (fid >= 0) emit Error(fid, msg);
			for (const QJsonObject& q : pending)
				if (int qid{ q.value("request_id").toInt(-1) }; qid >= 0) emit Error(qid, msg);
		});
}

Retriever::~Retriever()
{
	Stop();
}

bool Retriever::EnsureStarted(int failRequestId)
{
	if (m_proc.state() != QProcess::NotRunning) return true;

	const QString exe{ AppConfig::RagServerExe() };
	if (exe.isEmpty())
	{
		emit Error(failRequestId, AppConfig::RagServerMissing());
		return false;
	}

	m_buffer.clear();
	m_ready = false;
	m_inFlightIds.clear();
	m_idleTimer.stop();

	QProcessEnvironment env{ QProcessEnvironment::systemEnvironment() };
	env.insert("PRAG_SHARED_RAG", QDir::toNativeSeparators(AppConfig::SharedRagDir()));
	env.insert("PRAG_PERSONAL_RAG", QDir::toNativeSeparators(AppConfig::PersonalRagDir()));
	env.insert("PRAG_LANG", I18n::English() ? "en" : "ja");
	env.insert("PRAG_MODELS_DIR", QDir::toNativeSeparators(AppConfig::ModelsDir()));

	m_proc.setWorkingDirectory(QFileInfo(exe).absolutePath());
	m_proc.setProgram(exe);
	m_proc.setArguments({ "--serve" });
	m_proc.setProcessEnvironment(env);
	AppConfig::AppendNasDebugLog("RAG", "start " + exe + " models=" + AppConfig::ModelsDir());
	emit Starting(I18n::T("RAG 検索エンジンを起動しています…"));
	m_proc.start();
	// Loading the models takes seconds, on a slow PC a minute. One that never gets ready must not keep the questions.
	QTimer::singleShot(4 * 60 * 1000, &m_proc, [this, pid = m_proc.processId()] { if (!m_ready && pid && m_proc.processId() == pid) m_proc.kill(); });
	return true;
}

void Retriever::Stop(int waitMs, bool notifyPending)
{
	m_idleTimer.stop();
	QList<int> open{ notifyPending ? m_inFlightIds : QList<int>{} };
	if (notifyPending) for (const QJsonObject& q : m_queued) open << q.value("request_id").toInt(-1);
	m_inFlightIds.clear();
	m_queued.clear();
	const auto notify = [&] { for (int id : open) if (id >= 0) emit Error(id, I18n::T("設定の変更のため、検索エンジンを止めました。もう一度お試しください。")); };
	if (m_proc.state() == QProcess::NotRunning)
	{
		m_ready = false;
		notify();
		return;
	}
	m_proc.blockSignals(true);
	m_proc.closeWriteChannel();
	if (!m_proc.waitForFinished(waitMs)) m_proc.kill();
	m_proc.waitForFinished(500);
	m_proc.blockSignals(false);
	m_ready = false;
	emit Stopped();
	notify();
}

void Retriever::ResetIdleTimer()
{
	if (!HasPending() && IsRunning()) m_idleTimer.start(RagIdleTimeoutMs);
	else m_idleTimer.stop();
}

void Retriever::RagSearch(int requestId, const QStringList& queries, const QJsonArray& selection, int k,
	const QString& historyContext)
{
	if (!EnsureStarted(requestId)) return;
	QJsonObject req{
		{ "rag", true },
		{ "queries", QJsonArray::fromStringList(queries) },
		{ "selection", selection },
		{ "k", k },
		{ "request_id", requestId }
	};
	if (!historyContext.trimmed().isEmpty()) req.insert("history_context", historyContext.trimmed());
	Write(req);
}

void Retriever::Op(int requestId, QJsonObject req)
{
	if (!EnsureStarted(requestId)) return;
	req.insert("request_id", requestId);
	Write(req);
}

void Retriever::Write(const QJsonObject& req)
{
	m_idleTimer.stop();
	if (!m_ready)
	{
		m_queued.append(req);
		return;
	}
	const int id{ req.value("request_id").toInt(-1) };
	m_inFlightIds.append(id);
	const QString kind{ req.contains("op") ? req.value("op").toString() : QString("rag") };
	const QByteArray payload{ QJsonDocument(req).toJson(QJsonDocument::Compact) + '\n' };
	const qint64 written{ m_proc.write(payload) };
	AppConfig::AppendNasDebugLog("RAG", QString("send id=%1 kind=%2 bytes=%3/%4").arg(id).arg(kind).arg(written).arg(payload.size()));
}

void Retriever::ReadOutput()
{
	m_buffer += m_proc.readAllStandardOutput();
	int nl;
	while ((nl = m_buffer.indexOf('\n')) >= 0)
	{
		QByteArray line{ m_buffer.left(nl).trimmed() };
		m_buffer.remove(0, nl + 1);
		if (line.isEmpty() || line[0] != '{') continue;
		QJsonObject o{ QJsonDocument::fromJson(line).object() };
		if (o.value("ready").toBool())
		{
			m_ready = true;
			AppConfig::AppendNasDebugLog("RAG", QString("ready queued=%1").arg(m_queued.size()));
			emit Ready();
			auto queued{ m_queued };
			m_queued.clear();
			for (const QJsonObject& q : queued) Write(q);
			ResetIdleTimer();
			continue;
		}
		int id{ o.value("request_id").toInt(-1) };
		m_inFlightIds.removeOne(id);
		if (o.contains("error"))
		{
			AppConfig::AppendNasDebugLog("RAG", QString("error id=%1 msg=%2").arg(id).arg(o.value("error").toString().left(200)));
			emit Error(id, o.value("error").toString());
		}
		else
		{
			AppConfig::AppendNasDebugLog("RAG", QString("ok id=%1 len=%2").arg(id).arg(line.size()));
			emit Result(id, o);
		}
		ResetIdleTimer();
	}
}
