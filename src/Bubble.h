#pragma once
#include <QFrame>
#include <QJsonObject>
#include <QLabel>
#include <QMap>
#include <QPlainTextEdit>
#include <QStringList>
#include <functional>

class QProgressBar;
class QPushButton;
class QTableWidget;
class QTreeWidget;
class QTreeWidgetItem;
class QToolButton;

// Escapes bare non-HTML angle-bracket tokens outside code blocks so Qt's Markdown parser never eats them.
QString SanitizeMarkdownForQt(const QString& md);

// Single-line QLabel that smoothly elides to its current width without pushing parent layouts wider.
class ElidedLabel : public QLabel
{
	Q_OBJECT
public:
	explicit ElidedLabel(const QString& text = {}, QWidget* parent = nullptr);
	QSize minimumSizeHint() const override;

protected:
	void paintEvent(QPaintEvent* e) override;
};

// Auto-growing chat composer input (56 px up to 180 px) with clean IME placeholder handling.
class ComposerEdit : public QPlainTextEdit
{
	Q_OBJECT
public:
	explicit ComposerEdit(const QString& hint, QWidget* parent = nullptr);
	void SetHint(const QString& hint);

protected:
	void inputMethodEvent(QInputMethodEvent* e) override;
	void focusInEvent(QFocusEvent* e) override;
	void resizeEvent(QResizeEvent* e) override;

private:
	void UpdatePlaceholder(bool composing);
	void UpdateHeight();
	QString m_hint;
};

// One message bubble (user or assistant) with Japanese actions + native plan approval & undo card.
class Bubble : public QFrame
{
	Q_OBJECT
	friend struct DevWindowTest;   // developer hook --test-windows
public:
	explicit Bubble(bool user, QWidget* parent = nullptr);

	std::function<void()> onRetry;
	std::function<void()> onExecutePlan;
	std::function<void()> onCancelPlan;
	std::function<void()> onStopOp;
	std::function<void()> onUndoOp;
	std::function<void()> onUpdateRefs;
	std::function<void()> onSweepEmpty;
	std::function<void()> onSaveRule;
	std::function<void()> onSavePipeline;   // pipeline tracker 3.3 (UI only)
	std::function<void()> onPlanPipeline;   // pipeline tracker 3.4: output plan from the funnel card
	std::function<void(int)> onPageChange;
	std::function<void()> onCopyAllResults;
	std::function<void(const QString& action, const QStringList& paths)> onActSelectedResults;
	std::function<void(const QString& path, bool open)> onPreview;   // open = false: only when the preview is open
	// Grouped duplicate view: Recycle Bin plan for the ticked copies; keeps = the original chosen in each of those groups.
	std::function<void(const QStringList& copies, const QStringList& keeps)> onRecycleDuplicates;
	// Answer buttons ("Where should I put them?" / "What should the folder be called?"): the clicked choice.
	std::function<void(const QString& choice)> onChoice;
	void SetChoices(const QStringList& choices, const QString& question = QString());

	void SetCopyText(const QString& text);
	void SetRetry(bool show);
	void SetNasResults(const QJsonObject& results);
	void ClearSelectedResults();
	// U4: indices of plan items the user unchecked (blocked items included); empty for table plans.
	QList<int> PlanExcludedIndices() const;
	void SetNasPlan(const QJsonObject& plan, const QString& state, const QString& opId, const QString& opSummary,
		const QString& refsState = {}, int emptiedCount = 0);
	void SetNasProgress(const QJsonObject& progress);

	void SetPlain(const QString& text);
	void SetText(const QString& markdown);
	void SetRich(const QString& html);
	void SetStatus(const QString& status);
	void SetThinking(const QString& log, bool running = false); // collapsible 思考・動作ログ, live while running
	void SetSources(const QString& sources);
	void SetError(bool isError);
	void RefreshTypography();

private:
	QLabel* m_text{};
	QLabel* m_status{};
	QToolButton* m_toggle{};
	QPlainTextEdit* m_thinking{};
	bool m_thinkingRunning{ false };
	QString m_thinkingText;
	bool m_thinkingDirty{ false };
	QString m_lastRenderedText;
	Qt::TextFormat m_lastTextFormat{ Qt::PlainText };
	QString m_lastStatus;
	bool m_isError{ false };
	bool m_nasStateError{ false };
	QLabel* m_sources{};
	QPushButton* m_retry{};
	QPushButton* m_copy{};
	QString m_copyText;

	// Native search / folder results table card + pagination
	QFrame* m_nasResCard{};
	QLabel* m_nasResTitle{};
	QLabel* m_nasResHint{};
	QTableWidget* m_nasResTable{};
	// funnel (stage / remaining / removed), badges and "Save as pipeline" above the table
	QWidget* m_funnelBox{};
	QTableWidget* m_funnelTable{};
	QLabel* m_funnelChips{};
	QPushButton* m_savePipeline{};
	QPushButton* m_planPipeline{};
	QWidget* m_nasSelBar{};
	QPushButton* m_resNamesBtn{};
	QPushButton* m_resSelectPage{};
	QPushButton* m_resClearSel{};
	QLabel* m_resSelLabel{};
	QPushButton* m_resPlanBtn{};
	QPushButton* m_resMoveBtn{};
	QPushButton* m_resCopyBtn{};
	QPushButton* m_resRecycleBtn{};
	bool m_resTableUpdating{ false };
	QStringList m_selectedResultPaths;
	QMap<QString, qint64> m_selectedResultSizes;
	// Best-matches view: the AI's picks on top, the other rows folded under one separator row.
	bool m_showOtherResults{ false };
	int m_otherSepRow{ -1 };
	void ApplyOtherResultsVisibility();
	// Grouped duplicate view (original locked on top, copies ticked underneath)
	QWidget* m_choiceBox{};
	QStringList m_choicesShown;
	QWidget* m_dupBox{};
	QTreeWidget* m_dupTree{};
	QPushButton* m_dupAllBtn{};
	bool m_dupSimilar{ false };   // photos that look alike, not the same content: nothing is ticked for the user
	QLabel* m_dupSelLabel{};
	QPushButton* m_dupRecycleBtn{};
	bool m_dupUpdating{ false };
	void BuildDuplicateTree(const QJsonArray& groups);
	void SetDuplicateKeep(QTreeWidgetItem* copy);
	void UpdateDuplicateSelectionUi();
	void UpdateResultSelectionUi();
	void ToggleResultPageSelection();
	QWidget* m_nasPageBar{};
	QPushButton* m_nasPrevPage{};
	QLabel* m_nasPageLabel{};
	QPushButton* m_nasNextPage{};
	QPushButton* m_nasCopyAll{};
	int m_nasCurrentPage{ 1 };
	int m_nasPageCount{ 1 };

	// Native operation approval / undo card (table-based)
	QFrame* m_nasCard{};
	QLabel* m_nasTitle{};
	QLabel* m_nasWarn{};
	QTableWidget* m_nasPlanTable{};
	// U4: before -> after tree with checkboxes (Local plans that carry all_items)
	QTreeWidget* m_nasPlanTree{};
	QString m_treePlanId;
	bool m_treeChecksEnabled{ false };
	bool m_treeUpdating{ false };
	bool m_planTreeReadOnly{ false };   // a copy plan without all_items: no checkboxes
	bool m_planPending{ false };
	bool m_planServerCanExec{ false };
	bool m_planHasBlockedReasons{ false };
	void BuildPlanTree(const QJsonObject& plan);
	void SetPlanTreeCheckable(bool on);
	void UpdateExecButton();
	QProgressBar* m_nasProgress{};
	ElidedLabel* m_nasProgressText{};
	QLabel* m_nasState{};
	QPushButton* m_nasExec{};
	QPushButton* m_nasCancel{};
	QPushButton* m_nasStop{};
	QPushButton* m_nasUndo{};
	QPushButton* m_nasRefs{};
	QPushButton* m_nasSweep{};
	QPushButton* m_nasSaveRule{};
};
