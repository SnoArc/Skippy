#pragma once
#include <QDialog>
#include <QJsonObject>
#include <QPointer>
#include <functional>

class QLabel;
class QLineEdit;
class QProcess;
class QPushButton;
class QTimer;
class QProgressBar;
class QComboBox;
class QHBoxLayout;

// 設定ダイアログ (このPC / ローカル LLM / Google CLI / Claude CLI / RAG バックエンド).
class SettingsDialog : public QDialog
{
	Q_OBJECT
	friend struct DevWindowTest;   // developer hook --test-windows
public:
	explicit SettingsDialog(QWidget* parent = nullptr);
	~SettingsDialog() override;

	QString BackendDir() const;
	QString SharedRagDir() const;
	QString LocalMcpPath() const;
	bool PrivatePathsChanged() const { return m_privateChanged; }
	bool FontChanged() const { return m_fontChanged; }
	// BUG-17: LocalFiles.Mcp privatePaths (never sent to the AI, never moved/renamed by the AI).
	static QString LocalMcpConfigPath();
	static QStringList ReadPrivatePaths(QString* error = nullptr);
	// U1 organization profile (organization_profile.json, written with defaults by LocalFiles.Mcp on first run)
	static QString OrganizationProfilePath();
	static QJsonObject ReadOrganizationProfile(QString* error = nullptr);
	static QString OrganizationProfilePrompt();

signals:
	void RebuildLocalContentRequested();

private:
	void RefreshGoogleStateAsync();
	void RefreshClaudeStateAsync();
	void RefreshLocalMcpState();
	void RefreshLlamaState();
	QString GoogleCliPath() const;
	QString ClaudeCliPath() const;

	QLineEdit* m_localMcp{};
	QLabel* m_localMcpState{};
	class QListWidget* m_privateList{};
	bool m_privateChanged{ false };
	bool WritePrivatePaths(const QStringList& paths, QString* error);

	class QPlainTextEdit* m_profInbox{};
	class QPlainTextEdit* m_profDest{};
	QLineEdit* m_profLang{};
	class QPlainTextEdit* m_profNever{};
	class QComboBox* m_profCloud{};
	QLineEdit* m_userName{};
	class QCheckBox* m_quickOn{};
	class QKeySequenceEdit* m_quickKey{};
	class QCheckBox* m_keepRunning{};
	class QCheckBox* m_newFileAlerts{};
	class QComboBox* m_language{};
	class QComboBox* m_fontFamily{};
	class QComboBox* m_fontSize{};
	class QComboBox* m_fontWeight{};
	QLabel* m_fontPreview{};
	bool m_fontChanged{ false };
	class QComboBox* m_profBackup{};
	class QComboBox* m_profDup{};
	bool m_profLoaded{ false };
	bool SaveOrganizationProfile(QString* error);

	QLineEdit* m_googleCli{};
	QLabel* m_googleState{};
	QPushButton* m_googleLoginBtn{};
	bool m_googleSignedIn{ false };
	QPointer<QProcess> m_googleCheckProc;

	QLineEdit* m_claudeCli{};
	QLabel* m_claudeState{};
	QPushButton* m_claudeLoginBtn{};
	QPushButton* m_claudeLogoutBtn{};
	bool m_claudeSignedIn{ false };
	QPointer<QProcess> m_claudeCheckProc;

	QLineEdit* m_llamaExe{};
	QLineEdit* m_llamaDir{};
	QLineEdit* m_llamaNumCtx{};
	QLineEdit* m_llamaIdle{};
	QLabel* m_llamaState{};
	// Optional AI tools: installed only when the user presses Install (AiSetup), then the path is filled in.
	struct SetupRow { QPushButton* install{}; QPushButton* cancel{}; QProgressBar* bar{}; QLabel* state{}; };
	SetupRow m_claudeSetup, m_googleSetup, m_llamaSetup, m_modelSetup;
	QComboBox* m_modelPick{};
	QHBoxLayout* MakeSetupRow(SetupRow& row, const QString& installText, std::function<void()> start);
	void SyncSetupRows();

	QLineEdit* m_backendDir{};
	QLineEdit* m_sharedRagDir{};
	QLineEdit* m_drawingOcr{};
	QTimer* m_watch{};
	QString m_watchFor;      // the sign-in that is waited for: "google" | "claude"
	int m_watchTicks{ 0 };
	void WatchSignIn(const QString& provider);
	void RunStartupTool(QPushButton* button, const QString& arg, const QString& title, const QString& okText, const QString& failText);
};
