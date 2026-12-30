#include "HistoryDialog.h"
#include "I18n.h"
#include "Theme.h"

#include <QDialogButtonBox>
#include <QHBoxLayout>
#include <QHeaderView>
#include <QLabel>
#include <QLineEdit>
#include <QPushButton>
#include <QTimer>
#include <QTreeWidget>
#include <QVBoxLayout>

namespace
{
	QString TypeJp(const QString& t)
	{
		if (t == "move") return I18n::T("移動");
		if (t == "copy") return I18n::T("コピー");
		if (t == "rename") return I18n::T("名前変更");
		if (t == "recycle") return I18n::T("ごみ箱へ");
		if (t == "archive") return I18n::T("ZIP 圧縮");
		if (t == "extract") return I18n::T("ZIP 展開");
		if (t == "create_folder") return I18n::T("フォルダ作成");
		if (t == "pipeline_report") return I18n::T("一覧を保存");
		return I18n::T("その他の操作");   // never a raw word
	}

	QString StateJp(const QString& s)
	{
		if (s == "completed") return I18n::T("完了");
		if (s == "undone") return I18n::T("元に戻し済み");
		if (s == "cancelled") return I18n::T("中止");
		if (s == "in_progress") return I18n::T("途中で終了");
		if (s == "partially_undone") return I18n::T("一部を元に戻し済み");
		if (s == "failed") return I18n::T("失敗");
		return I18n::T("状態不明");
	}

	constexpr int RoleOpId{ Qt::UserRole + 1 };
	constexpr int RoleCanUndo{ Qt::UserRole + 2 };
	constexpr int RoleBlockedBy{ Qt::UserRole + 3 };
	constexpr int RoleLabel{ Qt::UserRole + 4 };
	constexpr int RolePaths{ Qt::UserRole + 5 };
}

HistoryDialog::HistoryDialog(QWidget* parent)
	: QDialog(parent)
{
	setWindowTitle(I18n::T("操作履歴（このPC）"));
	resize(900, 560);
	Theme::ApplyDarkTitleBar(this);
	auto* v{ new QVBoxLayout(this) };
	v->setContentsMargins(14, 12, 14, 12);
	v->setSpacing(10);

	auto* top{ new QHBoxLayout };
	m_search = new QLineEdit;
	m_search->setPlaceholderText(I18n::T("ファイル名・フォルダ名で検索（例: 請求書.pdf、Photo-App）— どこへ移動したかがわかります"));
	m_search->setClearButtonEnabled(true);
	m_refresh = new QPushButton(I18n::T("↻ 更新"));
	top->addWidget(m_search, 1);
	top->addWidget(m_refresh);
	v->addLayout(top);

	m_tree = new QTreeWidget;
	m_tree->setColumnCount(4);
	m_tree->setHeaderLabels({ I18n::T("日時 / 元の場所"), I18n::T("操作 / 移動先"), I18n::T("件数"), I18n::T("状態") });
	m_tree->header()->setSectionResizeMode(0, QHeaderView::Interactive);
	m_tree->header()->setSectionResizeMode(1, QHeaderView::Stretch);
	m_tree->setColumnWidth(0, 330);
	m_tree->setColumnWidth(2, 60);
	m_tree->setUniformRowHeights(true);
	m_tree->setAlternatingRowColors(true);
	m_tree->setAnimated(true);
	m_tree->setVerticalScrollMode(QAbstractItemView::ScrollPerPixel);
	m_tree->setHorizontalScrollMode(QAbstractItemView::ScrollPerPixel);
	v->addWidget(m_tree, 1);

	m_status = new QLabel;
	m_status->setWordWrap(true);
	v->addWidget(m_status);

	auto* buttons{ new QDialogButtonBox };
	m_undo = buttons->addButton(I18n::T("↶ 選択した操作を元に戻す"), QDialogButtonBox::ActionRole);
	m_undo->setEnabled(false);
	m_stop = buttons->addButton(I18n::T("■  中止"), QDialogButtonBox::ActionRole);
	m_stop->setObjectName("dangerButton");
	m_stop->setVisible(false);
	buttons->addButton(I18n::T("閉じる"), QDialogButtonBox::RejectRole);
	v->addWidget(buttons);

	m_debounce = new QTimer(this);
	m_debounce->setSingleShot(true);
	m_debounce->setInterval(350);
	connect(m_debounce, &QTimer::timeout, this, [this] { emit searchRequested(Query()); });
	connect(m_search, &QLineEdit::textChanged, this, [this] { m_result.clear(); m_debounce->start(); });
	connect(m_search, &QLineEdit::returnPressed, this, [this] { m_debounce->stop(); emit searchRequested(Query()); });
	connect(m_refresh, &QPushButton::clicked, this, [this] { m_result.clear(); emit searchRequested(Query()); });
	connect(m_tree, &QTreeWidget::currentItemChanged, this, [this]
		{
			if (m_rebuilding) return;
			m_result.clear();
			UpdateButtons();
		});
	connect(buttons, &QDialogButtonBox::rejected, this, &QDialog::reject);
	connect(m_stop, &QPushButton::clicked, this, [this] { emit cancelUndoRequested(); });
	connect(m_undo, &QPushButton::clicked, this, [this]
		{
			if (m_undoBusy) return;
			QTreeWidgetItem* it{ m_tree->currentItem() };
			while (it && it->parent()) it = it->parent();
			if (it && it->data(0, RoleCanUndo).toBool())
				emit undoRequested(it->data(0, RoleOpId).toString(), it->data(0, RoleLabel).toString(), it->data(0, RolePaths).toStringList());
		});
}

void HistoryDialog::SetUndoBusy(bool busy)
{
	m_undoBusy = busy;
	if (m_stop) m_stop->setVisible(busy);
	if (m_refresh) m_refresh->setEnabled(!busy);
	if (m_search) m_search->setEnabled(!busy);
	if (busy)
	{
		if (m_undo) m_undo->setEnabled(false);
	}
	else
	{
		UpdateButtons();
	}
}

QString HistoryDialog::Query() const
{
	return m_search->text().trimmed();
}

void HistoryDialog::SetStatus(const QString& text)
{
	m_status->setText(text);
}

void HistoryDialog::StartLoading(const QString& query)
{
	m_query = query;
	m_waiting = true;
	m_problem.clear();
	m_operations = {};
	if (m_result.isEmpty()) SetStatus(I18n::T("読み込み中…"));
}

void HistoryDialog::SetOperations(const QJsonArray& operations)
{
	m_operations = operations;
	m_problem.clear();
	m_waiting = false;
	Rebuild();
}

void HistoryDialog::SetProblem(const QString& text)
{
	if (!m_waiting) return;   // of an older search that was cut off
	m_problem = text;
	m_waiting = false;
	Rebuild();
}

void HistoryDialog::ShowResult(const QString& text)
{
	m_result = text;
	SetStatus(text);
}

void HistoryDialog::Rebuild()
{
	const QString prevOp{ m_tree->currentItem() ? m_tree->currentItem()->data(0, RoleOpId).toString() : QString() };
	m_rebuilding = true;
	m_tree->clear();
	const QString query{ m_query };
	const QJsonArray ops{ m_operations };
	QTreeWidgetItem* reselect{ nullptr };
	for (const QJsonValue& v : ops)
	{
		const QJsonObject o{ v.toObject() };
		const QString type{ TypeJp(o.value("type").toString()) };
		const int count{ o.value("item_count").toInt() };
		const int matches{ o.value("matches").toInt() };
		auto* top{ new QTreeWidgetItem(m_tree) };
		top->setText(0, o.value("time").toString());
		top->setText(1, type);
		top->setText(2, query.isEmpty() || matches == count ? QString::number(count) : QString("%1/%2").arg(matches).arg(count));
		top->setText(3, StateJp(o.value("state").toString()));
		top->setData(0, RoleOpId, o.value("op_id").toString());
		top->setData(0, RoleCanUndo, o.value("can_undo").toBool());
		top->setData(0, RoleBlockedBy, o.value("undo_blocked_by").toString());
		top->setData(0, RoleLabel, QString(I18n::T("%1 %2（%3 件）")).arg(o.value("time").toString(), type).arg(count));
		top->setToolTip(0, I18n::T("操作 ID: ") + o.value("op_id").toString());
		QStringList opPaths;
		for (const QJsonValue& iv : o.value("lock_paths").toArray()) opPaths << iv.toString();
		top->setData(0, RolePaths, opPaths);
		for (const QJsonValue& iv : o.value("items").toArray())
		{
			const QJsonObject it{ iv.toObject() };
			auto* child{ new QTreeWidgetItem(top) };
			child->setText(0, (it.value("dir").toBool() ? "📁 " : "") + it.value("source").toString());
			child->setText(1, it.value("destination").toString().isEmpty() ? QString("—") : "→ " + it.value("destination").toString());
			child->setToolTip(0, it.value("source").toString());
			child->setToolTip(1, it.value("destination").toString());
		}
		const int shown{ (int)o.value("items").toArray().size() };
		if (shown < (query.isEmpty() ? count : matches))
		{
			auto* more{ new QTreeWidgetItem(top) };
			more->setText(0, QString(I18n::T("… ほか %1 件")).arg((query.isEmpty() ? count : matches) - shown));
			more->setDisabled(true);
		}
		if (!query.isEmpty()) top->setExpanded(true);
		if (m_selectNewest ? !reselect && o.value("can_undo").toBool() : o.value("op_id").toString() == prevOp) reselect = top;
	}
	if (reselect) m_tree->setCurrentItem(reselect);
	if (!m_waiting) m_selectNewest = false;
	m_rebuilding = false;
	QStringList status;
	if (!ops.isEmpty()) status << QString(I18n::T("%1 件の操作（新しい順）。操作を選ぶと元に戻せるかどうかが表示されます。")).arg(ops.size());
	else if (m_waiting) status << I18n::T("読み込み中…");
	else if (m_problem.isEmpty())
		status << (query.isEmpty() ? QString(I18n::T("まだ操作の履歴はありません。")) : QString(I18n::T("「%1」に一致する操作はありません。")).arg(query));
	if (!m_problem.isEmpty()) status << I18n::T("⚠ このPC の履歴を読み込めません: ") + m_problem;
	SetStatus(status.join('\n'));
	UpdateButtons();
	if (!m_result.isEmpty()) SetStatus(m_result);
}

void HistoryDialog::UpdateButtons()
{
	QTreeWidgetItem* it{ m_tree->currentItem() };
	while (it && it->parent()) it = it->parent();
	const bool can{ !m_undoBusy && it && it->data(0, RoleCanUndo).toBool() };
	m_undo->setEnabled(can);
	if (m_undoBusy || !it) return;
	const QString blocked{ it->data(0, RoleBlockedBy).toString() };
	if (can)
		SetStatus(I18n::T("この操作は元に戻せます: ") + it->data(0, RoleLabel).toString());
	else if (it->text(3) == I18n::T("元に戻し済み"))
		SetStatus(I18n::T("この操作は既に元に戻されています。"));
	else if (blocked == "recycle_bin")
		SetStatus(I18n::T("ごみ箱へ移した操作は、Windows のごみ箱から「元に戻す」で復元してください。"));
	else if (!blocked.isEmpty())
		SetStatus(QString(I18n::T("同じファイルを扱う新しい操作 (%1) があるため、先にそちらを元に戻してください（新しい順）。")).arg(blocked));
	else
		SetStatus(I18n::T("この操作は元に戻せません。"));
}
