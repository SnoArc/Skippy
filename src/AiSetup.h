#pragma once
// Installs the optional AI tools from Settings, only when the user asks (never forced):
//   - Claude Code CLI and Antigravity CLI (Google) with their official per-user PowerShell scripts,
//   - llama-server (llama.cpp release from GitHub; NVIDIA CUDA build when the driver supports it, else the CPU build),
//   - one local model (Qwen 3.5 Q4_K_M from Hugging Face), with a size suggested from the PC's RAM and graphics card.
// After an install the exe / model is checked on disk and its path is saved in the settings.
#include <QHash>
#include <QObject>
#include <QPointer>
#include <QProcess>
#include <QString>
#include <QStringList>
#include <QTimer>
#include <functional>

class AiSetup : public QObject
{
	Q_OBJECT
public:
	enum class Tool { Claude, Antigravity, LlamaServer, Model };

	struct PcInfo
	{
		double ramGb{ 0 };
		QString gpuName;      // NVIDIA card name, empty when none
		double vramGb{ 0 };
		int cudaMajor{ 0 };   // CUDA version the driver supports (nvidia-smi), 0 when none
	};

	struct ModelChoice
	{
		QString key;      // "4b" | "9b" | "35b"
		QString label;    // shown in the list
		QString repo;     // Hugging Face repository
		QString file;     // file name in the repository (and on disk)
		double sizeGb{ 0 };
	};

	static AiSetup& Instance();
	static PcInfo DetectPc();   // measured once per app session (nvidia-smi is slow), then remembered
	static QList<ModelChoice> Models();
	static QString SuggestedModelKey(const PcInfo& pc);
	static QString PcSummary(const PcInfo& pc);

	// Expected install locations of the official scripts (also what LlmClient looks for).
	static QString ClaudeExePath();
	static QString AntigravityExePath();
	static QString LlamaInstallDir();
	// The exe where the official script put it: the expected path, or a folder on the user / machine PATH in the registry.
	static QString FindInstalledExe(const QString& expected, const QString& exeName);

	bool IsBusy(Tool t) const { return m_busy == t && m_running; }
	bool IsRunning() const { return m_running; }
	QString LastStatus(Tool t) const { return m_running && m_busy == t ? m_status : QString(); }

	void InstallClaude();
	void InstallAntigravity();
	// Asks which Claude CLI is the newest (only a version number is read; nothing is installed). found is called with that
	// version when the installed one is old enough to offer an update (ModelCatalog::ClaudeUpdateDue).
	void CheckClaudeUpdate(std::function<void(const QString& version)> found);
	void InstallLlamaServer();
	void InstallModel(const QString& key);
	void InstallLocalAi(const QString& modelKey);   // llama-server when missing, then the model
	void Cancel();

	// Account sign-in ("claude" | "google") without a terminal window: the tool runs hidden and opens the browser.
	// Goes on when the dialog that started it is closed.
	void SignIn(const QString& provider, const QString& program = {});   // program: chosen in the settings, not saved yet
	bool IsSigningIn(const QString& provider) const;
	void CancelSignIn(const QString& provider);
	// "The browser did not open": opens the address the tool printed (true), or else stops the hidden sign-in and opens
	// the tool's own sign-in in a terminal (false).
	bool SignInHelp(const QString& provider);

signals:
	void SignInFinished(const QString& provider, bool ok, const QString& message);   // message empty: stopped by the user
	void Progress(AiSetup::Tool tool, const QString& text, int percent);   // percent -1 = unknown
	void Finished(AiSetup::Tool tool, bool ok, const QString& message);

private:
	explicit AiSetup(QObject* parent = nullptr);
	void Begin(Tool t, const QString& text);
	void Report(const QString& text, int percent = -1);
	void Done(bool ok, const QString& message);
	void RunScript(Tool t, const QString& url, const QString& expectedExe, const QString& settingsKey, const QString& name);
	// curl.exe download with progress from the growing file (resumes a .part file).
	void Download(const QString& url, const QString& target, qint64 expectedSize, const QString& label,
		std::function<void(bool ok, const QString& err)> then);
	void ExtractZip(const QString& zip, const QString& dest, std::function<void(bool ok, const QString& err)> then);
	// A helper that cannot start would never emit finished: report it, so an install is never stuck "running".
	void WatchStart(QProcess* p, std::function<void(const QString& err)> onFail);
	void InstallLlamaFlavor(const QString& flavor);

	bool m_running{ false };
	Tool m_busy{ Tool::Claude };
	QString m_status;
	QPointer<QProcess> m_proc;
	QTimer m_poll;
	bool m_cancelled{ false };
	QString m_thenModel;   // InstallLocalAi: model to download after llama-server
	struct SignInJob { QPointer<QProcess> proc; QByteArray out; };
	QHash<QString, SignInJob> m_signIns;
};
