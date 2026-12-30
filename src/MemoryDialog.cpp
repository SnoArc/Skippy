#include "MemoryDialog.h"
#include "Memory.h"
#include "Theme.h"

#include <QCheckBox>
#include <QHBoxLayout>
#include <QLabel>
#include <QLineEdit>
#include <QListWidget>
#include <QMessageBox>
#include <QPushButton>
#include <QShortcut>
#include <QVBoxLayout>

MemoryDialog::MemoryDialog(QWidget* parent)
	: QDialog(parent), m_items(Memory::List())
{
	setWindowTitle(I18n::T("覚えていること"));
	resize(640, 500);
	Theme::ApplyDarkTitleBar(this);
	auto* v{ new QVBoxLayout(this) };
	v->setContentsMargins(14, 12, 14, 12);
	v->setSpacing(10);

	m_on = new QCheckBox(I18n::T("すべてのチャットで使う"));
	m_on->setChecked(Memory::On());
	v->addWidget(m_on);
	auto* intro{ new QLabel(I18n::T("オンの間は、質問と一緒に選択中の AI にも送られます。パスワードなどの秘密は書かないでください。")) };
	intro->setWordWrap(true);
	intro->setStyleSheet("color: #8c9ab0;");
	v->addWidget(intro);

	m_list = new QListWidget;
	m_list->setWordWrap(true);
	m_list->setEditTriggers(QAbstractItemView::DoubleClicked | QAbstractItemView::EditKeyPressed);
	v->addWidget(m_list, 1);

	auto* row{ new QHBoxLayout };
	m_new = new QLineEdit;
	m_new->setMaxLength(Memory::MaxItem);
	m_new->setPlaceholderText(I18n::T("例: 回答は短めが好き"));
	m_add = new QPushButton(I18n::T("追加"));
	m_add->setObjectName("primaryButton");
	row->addWidget(m_new, 1);
	row->addWidget(m_add);
	v->addLayout(row);

	auto* bottom{ new QHBoxLayout };
	m_status = new QLabel;
	m_status->setWordWrap(true);
	m_delete = new QPushButton(I18n::T("削除"));
	auto* close{ new QPushButton(I18n::T("閉じる")) };
	bottom->addWidget(m_status, 1);
	bottom->addWidget(m_delete);
	bottom->addWidget(close);
	v->addLayout(bottom);
	for (QPushButton* b : { m_add, m_delete, close }) b->setAutoDefault(false);   // Enter in the text adds, it must not close or delete

	connect(m_on, &QCheckBox::toggled, this, [this](bool on) { Memory::SetOn(on); UpdateState(); });
	connect(m_new, &QLineEdit::returnPressed, this, &MemoryDialog::Add);
	connect(m_add, &QPushButton::clicked, this, &MemoryDialog::Add);
	connect(m_delete, &QPushButton::clicked, this, &MemoryDialog::Delete);
	connect(close, &QPushButton::clicked, this, &QDialog::reject);
	connect(m_list, &QListWidget::currentRowChanged, this, [this] { if (!m_filling) UpdateState(); });
	connect(m_list, &QListWidget::itemChanged, this, [this](QListWidgetItem* it) { if (!m_filling) Changed(m_list->row(it)); });
	auto* del{ new QShortcut(QKeySequence::Delete, m_list) };
	del->setContext(Qt::WidgetShortcut);   // not while a line is being edited
	connect(del, &QShortcut::activated, this, &MemoryDialog::Delete);
	Fill();
	m_new->setFocus();
}

void MemoryDialog::Fill(int select)
{
	m_filling = true;
	m_list->clear();
	for (const QString& s : m_items)
	{
		auto* it{ new QListWidgetItem(s, m_list) };
		it->setFlags(it->flags() | Qt::ItemIsEditable);
	}
	m_list->setCurrentRow(select);
	m_filling = false;
	UpdateState();
}

void MemoryDialog::UpdateState(const QString& problem)
{
	m_delete->setEnabled(m_list->currentRow() >= 0);
	m_status->setText(!problem.isEmpty() ? problem
		: !m_on->isChecked() ? QString(I18n::T("オフ: %1 件は残りますが、AI には送りません。")).arg(m_items.size())
		: m_items.isEmpty() ? I18n::T("まだ何も覚えていません。")
		: QString(I18n::T("%1 件。ダブルクリックで変更できます。")).arg(m_items.size()));
}

void MemoryDialog::Add()
{
	const Memory::Added a{ Memory::Put(m_items, m_new->text()) };
	if (a != Memory::Added::Yes) { UpdateState(Memory::Problem(a)); return; }
	Memory::Save(m_items);
	m_new->clear();
	Fill((int)m_items.size() - 1);
}

// A line was edited in the list: saved, or put back with the reason.
void MemoryDialog::Changed(int row)
{
	const Memory::Added a{ Memory::Put(m_items, m_list->item(row)->text(), row) };
	if (a == Memory::Added::Yes) Memory::Save(m_items);
	m_filling = true;
	m_list->item(row)->setText(m_items[row]);
	m_filling = false;
	UpdateState(Memory::Problem(a));
}

void MemoryDialog::Delete()
{
	const int row{ m_list->currentRow() };
	if (row < 0) return;
	if (QMessageBox::question(this, I18n::T("覚えていること"), QString(I18n::T("これを忘れますか？\n\n%1")).arg(m_items[row])) != QMessageBox::Yes) return;
	m_items.removeAt(row);
	Memory::Save(m_items);
	Fill(std::min(row, (int)m_items.size() - 1));
}
