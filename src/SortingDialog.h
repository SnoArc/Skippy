#pragma once
#include <QDialog>
#include <QJsonArray>
#include <QJsonObject>
#include <QList>
#include <QPair>

class QCheckBox;
class QComboBox;
class QLabel;
class QLineEdit;
class QPlainTextEdit;
class QPushButton;
class QSpinBox;
class QTabWidget;
class QTableWidget;
class QToolButton;
class QWidget;

// U5 + Pipeline merge: unified Sort & Deep Filter window.
// Tab 1 (Quick Sort): loose files in inbox / chosen folder with profile-suggested destinations.
// Tab 2 (Deep Filter): recursive multi-stage pipeline (dedup + PDF/Office/DXF/Image/Text filters)
// inside the same interactive checkbox table, with per-row destinations and full-set export.
class SortingDialog : public QDialog
{
	Q_OBJECT
	friend struct DevWindowTest;   // developer hook --test-windows
public:
	explicit SortingDialog(QWidget* parent = nullptr);

	// Tab 1 (Quick Sort)
	void SetItems(const QJsonObject& payload);
	void SetStatus(const QString& text);
	void SetDashboard(const QJsonObject& payload);   // U9 summary row
	void SetDashboardError(const QString& error);    // M21: chips no longer stay on "読み込み中…"
	// 6.1: the folder to sort (empty = the profile's inbox folders; IsWholePc() = whole indexed PC) and whether subfolders are listed too.
	QStringList Folders() const;
	bool IsWholePc() const;
	bool IncludeSubfolders() const;
	QString RequestKey() const;   // changes whenever the folder choice does
	void SetFolder(const QString& folder, bool subfolders);   // loads nothing by itself
	// 6.2: sets the selected rows' destination to the profile destination with this name ({year} per row).
	bool ApplyProfileDestination(const QString& name);
	static QString ExpandEnv(const QString& path);   // %USERPROFILE% … as the profile file may contain them

	// Tab 2 (Deep Filter / Pipeline)
	void SetPipelinePresets(const QJsonArray& presets);
	void SetPipelineResult(const QJsonObject& payload);
	void SetPipelineError(const QString& error);
	void SetPipelineBusy(bool busy, const QString& statusText = QString());   // busy: the run button becomes 停止
	void SwitchToFilterTab();
	void SwitchToQuickSortTab();

#if !defined(NDEBUG) || defined(SKIPPY_DEV_TOOLS)
	// Developer hook (--test-sort) helpers.
	int SelectRowsWithoutDestination();
	QJsonArray RowsForTest() const;
	QString StatusText() const;
#endif

signals:
	void pipelineStopRequested();
	// Tab 1 signals
	void reloadRequested();
	// (source path, destination folder) for every ticked row with a destination.
	void planRequested(const QList<QPair<QString, QString>>& moves);
	// U9: a dashboard item was clicked ("versions", "empty", "rules", "content", "history").
	void dashboardAction(const QString& key);

	// Tab 2 signals
	void pipelinePresetsRequested();
	void pipelineRunRequested(const QJsonObject& args);
	void pipelineSaveRequested(const QString& runId, const QString& name);
	void pipelineExportAllRequested(const QString& runId);
	void pipelinePlanRequested(const QString& operation, const QList<QPair<QString, QString>>& items);
	void pipelineBuildWithAiRequested(const QString& folder, const QString& description);

private:
	QWidget* BuildQuickSortTab();
	QWidget* BuildDeepFilterTab();

	// Tab 1 helpers
	void UpdateCount();
	void SetDestinationForSelected();
	void SetDestinationRows(const QList<int>& rows, const QString& dir);
	void ChooseFolder();
	void FillProfileMenu(QMenu* menu, bool forPipeline);
	QList<int> SelectedRows(QTableWidget* table) const;

	// Tab 2 helpers
	void TriggerPipelineRun();
	void UpdatePipelineCount();
	void SetPipelineDestinationForSelected();
	void SetPipelineDestinationRows(const QList<int>& rows, const QString& dir);
	bool ApplyProfileDestinationToPipeline(const QString& name);

	QTabWidget* m_tabs{};
	QString m_lastDir;              // 6.2: the folder picker starts here (or in Documents)

	// Tab 1 (Quick Sort)
	QTableWidget* m_table{};
	QLabel* m_status{};
	class PreviewPanel* m_preview{};
	QPushButton* PreviewButton(QTableWidget* table, int nameColumn);
	QPushButton* m_plan{};
	QPushButton* m_reload{};
	QPushButton* m_setDest{};
	QToolButton* m_profileDest{};   // 6.2: profile destinations in one click
	QComboBox* m_folder{};
	QCheckBox* m_subfolders{};
	QLabel* m_scanned{};
	bool m_filling{ false };
	QWidget* m_dash{};
	QList<QToolButton*> m_dashButtons;

	// Tab 2 (Deep Filter / Pipeline)
	QLineEdit* m_pipeFolder{};
	QComboBox* m_pipePreset{};
	QLabel* m_pipePresetDesc{};
	QLineEdit* m_pipeTypes{};
	QSpinBox* m_pipeMinSize{};
	QComboBox* m_pipeMinUnit{};
	QLineEdit* m_pipeReqAny{};
	QLineEdit* m_pipeExcAny{};
	QCheckBox* m_pipeDedup{};
	QToolButton* m_pipeAdvToggle{};
	QPlainTextEdit* m_pipeJsonEdit{};
	QLineEdit* m_pipeAiEdit{};
	QPushButton* m_pipeAiBtn{};
	QPushButton* m_pipeRunBtn{};
	bool m_pipeBusy{ false };
	QWidget* m_pipeFunnelBox{};
	QLabel* m_pipeFunnelLabel{};
	QLabel* m_pipeChipsLabel{};
	QPushButton* m_pipeSaveBtn{};
	QTableWidget* m_pipeTable{};
	QLabel* m_pipeStatus{};
	QPushButton* m_pipeSetDest{};
	QToolButton* m_pipeProfileDest{};
	QComboBox* m_pipeOpBox{};
	QPushButton* m_pipeExportAll{};
	QPushButton* m_pipePlan{};
	QString m_pipeRunId;
	int m_pipeTotalKept{ 0 };
	bool m_pipeFilling{ false };
	bool m_pipePresetsLoaded{ false };
};
