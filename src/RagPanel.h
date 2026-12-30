#pragma once
#include <QJsonArray>
#include <QJsonObject>
#include <QProcess>
#include <QWidget>
#include <functional>

class QLabel;
class QPushButton;
class QTextBrowser;
class QTreeWidget;
class QTreeWidgetItem;
class Retriever;

// Right-hand Knowledge Base panel: Personal & Shared RAG sections, document/heading checkboxes,
// Markdown viewer, redactions, update checker, and CRUD actions.
class RagPanel : public QWidget
{
	Q_OBJECT
	friend struct DevWindowTest;   // developer hook --test-windows
public:
	explicit RagPanel(QWidget* parent = nullptr);
	~RagPanel() override;

	void SetBackend(Retriever* retriever);
	void Load();

	// Ticked sections/documents/heading-prefixes for RagServer.exe
	QJsonArray Selection() const;
	QList<QPair<QString, QString>> UserSections() const;
	QStringList SelectionSummary() const;
	void SetActive(bool ragMode);

private:
	void AddDocs(QTreeWidgetItem* root, const QString& dir);
	void ShowContent(QTreeWidgetItem* it);
	void SaveChecks() const;
	QString Mask(const QString& section, QString text, bool piece) const;
	QTreeWidgetItem* SectionOf(QTreeWidgetItem* it) const;
	void UpdateButtons();
	void RunOp(const QJsonObject& op, const QString& busyText);

	void AddSection();
	void AddDocument();
	void UpdateCurrent();
	void ShowUpdateCheck(const QJsonArray& docs, const QString& sectionId);
	void RenameCurrent();
	void DeleteCurrent();
	void RedactSelection();
	void EditRedactions();
	void Backup(QString path = QString());    // path: only for the test, no file dialog
	void Restore(QString path = QString());
	void ShowRestore(const QString& path, const QJsonObject& info);
	// One run of RagServer.exe with these arguments; done gets its JSON (never called when it failed: the user saw why).
	void RunTool(const QStringList& args, const QString& busyText, const QString& title, std::function<void(const QJsonObject&)> done);

	Retriever* m_retriever{};
	QTreeWidget* m_tree{};
	QTextBrowser* m_view{};
	QLabel* m_hint{};
	QLabel* m_busy{};
	QPushButton* m_addSection{};
	QPushButton* m_addDoc{};
	QPushButton* m_update{};
	QPushButton* m_rename{};
	QPushButton* m_delete{};
	QPushButton* m_backup{};
	QPushButton* m_restore{};
	QPushButton* m_redact{};
	QPushButton* m_redactions{};
	QJsonObject m_redacted;
	QMap<QString, QStringList> m_unreadable; // scope ("shared" / "personal") → damaged or locked index files
	bool m_loading{ false };
	int m_opId{ 0 };
	QProcess m_check;
	QString m_checkSection;
	QProcess m_tool;            // backup and restore
public:
	bool ToolRunning() const { return m_tool.state() != QProcess::NotRunning; }
private:
	std::function<void(const QJsonObject&)> m_toolDone;
	QString m_toolTitle;
};
