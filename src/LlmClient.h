#pragma once
#include "ChatTypes.h"

#include <functional>
#include <QHash>
#include <QJsonObject>
#include <QList>
#include <QObject>
#include <QPointer>
#include <QProcess>
#include <QProcessEnvironment>

struct LlmRequest
{
	QString provider{ "claude" };  // "claude" (Claude CLI, 既定) | "google" (Antigravity CLI) | "llama" (llama.cpp ローカル LLM)
	QString model;                 // Google/Claude: model id; llama: GGUF file name without .gguf
	QString effort;                // Google/Claude: low..max; llama: fast (thinking off) | think (thinking on)
	QString system;
	QList<ChatMessage> messages;
	QString purpose;               // ログ用: このPC / RAG検索 / 通常チャット / 資料整形
	// Optional output token cap floor for llama.cpp (e.g. Markdown formatting where output ≈ input length).
	int maxOutputTokens{ 0 };
};

class LlmClient : public QObject
{
	Q_OBJECT
public:
	explicit LlmClient(QObject* parent = nullptr);
	~LlmClient() override;

	static QStringList Models(const QString& provider);
	static QStringList Efforts(const QString& provider, const QString& model);
	// Asks the Google / Claude CLI which models it offers now and keeps the list.
	static void FetchModels(const QString& provider, QObject* owner, const std::function<void(bool changed)>& done);
	static QString ModelDisplayName(const QString& provider, const QString& apiModel);
	static QString EffortDisplayName(const QString& effort);
	static QString ClaudeCli();
	static QString GoogleCli();
	static QString LlamaServerExe();   // llama-server.exe: setting, next to Skippy, or the repo's tools/llama-server
	static QString LlamaModelDir();    // folder of *.gguf models (default %USERPROFILE%/llm-models)
	static QStringList LlamaModels();  // model ids = *.gguf base names, excluding mmproj-* vision projectors
	static int LlamaNumCtx();
	// 8.13: rough token count of a text for the local model (ASCII ≈ 3.5 chars/token, other ≈ 1 char/token).
	static double EstimateTokensRaw(const QString& s);
	// Shortens messages (oldest tool results first, then oldest steps) so system + messages fit in budgetTokens.
	// scale converts the raw estimate into real tokens. Returns a short note when anything was shortened.
	static QString FitMessages(const QString& system, QList<QPair<QString, QString>>& msgs, int budgetTokens, double scale);
	static int LlamaIdleSeconds();     // free VRAM after this many idle seconds (server keeps running)
	static QProcessEnvironment CliEnvironment();

	void Send(int id, const LlmRequest& req);
	void Cancel(int id);
#if !defined(NDEBUG) || defined(SKIPPY_DEV_TOOLS)
	static std::function<void(int id, const LlmRequest& req)> s_testSend;   // developer hook --test-replay: no AI program is started
#endif
	void StopLlamaServer();            // frees VRAM; called on app exit (the server also sleeps itself when idle)

signals:
	void Status(int id, const QString& text);
	void Finished(int id, const QString& answer, const QString& thinking, const QString& info);
	void Failed(int id, const QString& error);
	void Partial(int id, const QString& thinking, const QString& text); // live stream for the activity log

private:
	void SendClaude(int id, const LlmRequest& req);
	void OnClaudeOutput(int id, QProcess* proc, bool flush);
	void EmitClaudeStatus(int id);
	void SendGoogle(int id, const LlmRequest& req);
	void OnGoogleOutput(int id, QProcess* proc, bool flush);
	void EmitGoogleStatus(int id);
	void SendLlama(int id, const LlmRequest& req);
	void StartLlamaRequest(int id);
	void OnLlamaOutput(int id, QProcess* proc, bool flush);
	void EmitLlamaStatus(int id);
	void OnLlamaServerReady();
	void OnLlamaServerFailed(const QString& why);
	static QString Transcript(const LlmRequest& req, bool withSystem);
	void Done(int id);

	struct Job
	{
		QString provider;
		QPointer<QProcess> process;
		QStringList tempFiles;
		QString purpose, model, label;
		QByteArray buf;
		QString text;
		QString thinking;
		qint64 started{ 0 };
		QJsonObject result;
		int parts{ 1 }, partsDone{ 0 };   // Google: a long text goes in several messages; only the last one is answered
		int loadRetries{ 0 };   // M16: HTTP 503 "Loading model" right after "listening on"
		// 8.13: what llama-server reports for the request (prompt / generated tokens, why it stopped).
		int promptTokens{ -1 };
		int predictedTokens{ -1 };
		QString finishReason;
		QString contextNote;   // set when the request was shortened to fit the context
	};

	QHash<int, Job> m_jobs;
	QPointer<QProcess> m_llamaServer;
	QString m_llamaServerModel;       // model id the running server has loaded
	QString m_llamaServerSig;         // M16: exe / model / context / idle the running server was started with
	bool m_llamaReady{ false };
	double m_llamaTokenScale{ 1.25 };   // 8.13: real tokens / raw estimate, learned from llama-server's prompt_n
	double m_llamaLastRawEstimate{ 0 };
	QByteArray m_llamaLog;            // tail of the server's output, for error messages
	QList<int> m_llamaPending;        // requests waiting for the server to finish loading
	void* m_llamaJob{ nullptr };      // Job Object: the server dies with Skippy, even on a crash
	static constexpr int LlamaDefaultPort{ 18089 };
	int m_llamaPort{ LlamaDefaultPort };   // H16: another free port when a second Skippy already uses 18089
};
