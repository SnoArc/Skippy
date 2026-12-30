#pragma once
#include <QJsonArray>
#include <QJsonObject>
#include <QObject>
#include <QProcess>
#include <QTimer>

// The knowledge base engine (`RagServer.exe --serve`). Started by the first RAG search / op and stopped when leaving
// RAG mode or after 5 minutes idle, so idle RAM stays 0 MB. Reading documents (extract / links / check) uses the same
// program: it is the only engine, there is no second one with other results.
class Retriever : public QObject
{
	Q_OBJECT
public:
	explicit Retriever(QObject* parent = nullptr);
	~Retriever() override;

	void Stop(int waitMs = 1500, bool notifyPending = false);   // notifyPending: requests without an answer get an Error
	bool IsReady() const { return m_ready; }
	bool IsRunning() const { return m_proc.state() != QProcess::NotRunning; }
	bool HasPending() const { return !m_inFlightIds.isEmpty() || !m_queued.isEmpty(); }

	// RAG Search across ticked sections/documents/headings (optional historyContext resolves follow-up pronouns)
	void RagSearch(int requestId, const QStringList& queries, const QJsonArray& selection, int k = 6,
		const QString& historyContext = {});

	// CRUD / redaction ops executed inside the server process:
	// add_section | rename_section | delete_section | add_doc | rename_doc | delete_doc | redact | unredact
	void Op(int requestId, QJsonObject req);

signals:
	void Ready();
	void Starting(const QString& message);
	void Stopped();
	void Result(int requestId, const QJsonObject& context);
	void Error(int requestId, const QString& message);

private:
	bool EnsureStarted(int failRequestId);
	void ReadOutput();
	void Write(const QJsonObject& req);
	void ResetIdleTimer();

	QProcess m_proc;
	QTimer m_idleTimer;
	QByteArray m_buffer;
	bool m_ready{ false };
	QList<int> m_inFlightIds;
	QList<QJsonObject> m_queued;
};
