#pragma once
#include <QDialog>
#include <QJsonArray>
#include <QJsonObject>

class QLabel;
class QLineEdit;
class QPushButton;
class QTimer;
class QTreeWidget;

// U9: 操作履歴 — past file operations of this PC (all chats), searchable by file name, with Undo.
// The dialog only shows data and asks; ChatWindow talks to the server (list_operations, undo_operation).
class HistoryDialog : public QDialog
{
	Q_OBJECT
public:
	explicit HistoryDialog(QWidget* parent = nullptr);
	void StartLoading(const QString& query);              // the list is on its way
	void SetOperations(const QJsonArray& operations);
	void SetProblem(const QString& text);                 // the list cannot be read
	void ShowResult(const QString& text);                 // of an Undo: stays until the user does something else
	void SetStatus(const QString& text);
	void SetUndoBusy(bool busy);
	QString Query() const;
	void SelectNewest() { m_selectNewest = true; }        // "/undo": marks the newest one that can be undone when the list comes

signals:
	void searchRequested(const QString& query);
	void undoRequested(const QString& opId, const QString& label, const QStringList& paths);
	void cancelUndoRequested();

private:
	void Rebuild();
	void UpdateButtons();

	QLineEdit* m_search{};
	QTreeWidget* m_tree{};
	QLabel* m_status{};
	QPushButton* m_undo{};
	QPushButton* m_stop{};
	QPushButton* m_refresh{};
	QTimer* m_debounce{};
	bool m_undoBusy{ false };
	bool m_rebuilding{ false };
	QString m_query, m_result;
	QJsonArray m_operations;
	QString m_problem;
	bool m_waiting{ false };
	bool m_selectNewest{ false };
};
