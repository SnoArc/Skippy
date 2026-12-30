#include "CommandsDialog.h"
#include "Theme.h"

#include <QFormLayout>
#include <QGroupBox>
#include <QHBoxLayout>
#include <QHeaderView>
#include <QLabel>
#include <QLineEdit>
#include <QMessageBox>
#include <QPlainTextEdit>
#include <QPushButton>
#include <QTreeWidget>
#include <QVBoxLayout>

using Commands::Command;

CommandsDialog::CommandsDialog(QWidget* parent)
	: QDialog(parent), m_custom(Commands::Custom())
{
	setWindowTitle(I18n::T("コマンド"));
	resize(760, 640);
	Theme::ApplyDarkTitleBar(this);
	auto* v{ new QVBoxLayout(this) };
	v->setContentsMargins(14, 12, 14, 12);
	v->setSpacing(10);

	auto* intro{ new QLabel(I18n::T("入力欄で / を入力すると選べます。ダブルクリックでも入力欄に入ります。")) };
	intro->setWordWrap(true);
	v->addWidget(intro);

	m_list = new QTreeWidget;
	m_list->setColumnCount(2);
	m_list->setHeaderHidden(true);
	m_list->setRootIsDecorated(false);
	m_list->setIndentation(0);
	m_list->header()->setStretchLastSection(true);
	v->addWidget(m_list, 1);

	auto* own{ new QGroupBox(I18n::T("自分のコマンド")) };
	auto* form{ new QFormLayout(own) };
	m_name = new QLineEdit;
	m_name->setMaxLength(Commands::MaxNameLength + 1);
	m_name->setPlaceholderText(I18n::T("例: jp"));
	form->addRow(I18n::T("名前"), m_name);
	m_text = new QPlainTextEdit;
	m_text->setTabChangesFocus(true);
	m_text->setMaximumHeight(110);
	m_text->setPlaceholderText(I18n::Pick("例: 次の文章を丁寧な英語に翻訳してください: {text}", "Example: Translate this into polite Japanese: {text}"));
	form->addRow(I18n::T("送る文章"), m_text);
	auto* hint{ new QLabel(I18n::T("{text} の場所に、コマンドの後ろに書いた言葉が入ります。{text} がなければ最後に付きます。「/整理 ダウンロード」のような文章も登録できます。")) };
	hint->setWordWrap(true);
	hint->setStyleSheet("color: #8c9ab0;");
	form->addRow(QString(), hint);
	auto* row{ new QHBoxLayout };
	m_status = new QLabel;
	m_status->setWordWrap(true);
	m_delete = new QPushButton(I18n::T("削除"));
	auto* fresh{ new QPushButton(I18n::T("新規")) };
	m_save = new QPushButton(I18n::T("保存"));
	m_save->setObjectName("primaryButton");
	row->addWidget(m_status, 1);
	row->addWidget(m_delete);
	row->addWidget(fresh);
	row->addWidget(m_save);
	form->addRow(row);
	v->addWidget(own);

	auto* close{ new QPushButton(I18n::T("閉じる")) };
	auto* bottom{ new QHBoxLayout };
	bottom->addStretch(1);
	bottom->addWidget(close);
	v->addLayout(bottom);
	for (QPushButton* b : { m_save, m_delete, fresh, close }) b->setAutoDefault(false);   // Enter in the name must not close or delete

	connect(m_list, &QTreeWidget::currentItemChanged, this, [this] { ShowCurrent(); });
	connect(m_list, &QTreeWidget::itemDoubleClicked, this, [this](QTreeWidgetItem* it)
		{
			if (it->data(0, Qt::UserRole).toString().isEmpty()) return;
			m_chosen = it->text(0).mid(1);
			accept();
		});
	connect(m_save, &QPushButton::clicked, this, &CommandsDialog::Save);
	connect(m_delete, &QPushButton::clicked, this, &CommandsDialog::Delete);
	connect(fresh, &QPushButton::clicked, this, [this] { m_list->setCurrentItem(nullptr); ShowCurrent(); m_name->setFocus(); });
	connect(close, &QPushButton::clicked, this, &QDialog::reject);
	Fill();
}

void CommandsDialog::Fill(const QString& select)
{
	m_list->clear();
	QTreeWidgetItem* current{};
	auto add = [&](const Command& c)
		{
			auto* it{ new QTreeWidgetItem(m_list) };
			it->setText(0, "/" + c.Shown());
			it->setText(1, c.about);
			it->setToolTip(1, c.text.isEmpty() ? c.about : c.text.left(1000));
			it->setData(0, Qt::UserRole, c.names.value(0));
			it->setForeground(0, QColor(c.id == Commands::Id::Custom ? "#e8c07d" : "#8cb2f0"));
			if (!select.isEmpty() && c.Is(select)) current = it;
		};
	for (const Command& c : m_custom) add(c);
	for (const Command& c : Commands::BuiltIn()) add(c);
	m_list->resizeColumnToContents(0);
	m_list->setColumnWidth(0, m_list->columnWidth(0) + 18);
	m_list->setCurrentItem(current);
	ShowCurrent();
}

const Command* CommandsDialog::Current() const
{
	const QTreeWidgetItem* it{ m_list->currentItem() };
	if (!it) return nullptr;
	for (const Command& c : m_custom) if (c.names.value(0) == it->data(0, Qt::UserRole).toString()) return &c;
	return nullptr;
}

void CommandsDialog::ShowCurrent()
{
	const Command* c{ Current() };
	m_name->setText(c ? c->names.value(0) : QString());
	m_text->setPlainText(c ? c->text : QString());
	m_delete->setEnabled(c);
	m_status->clear();
}

void CommandsDialog::Save()
{
	const QString name{ Commands::CleanName(m_name->text()) };
	const QString text{ m_text->toPlainText().trimmed() };
	if (name.isEmpty()) { m_status->setText(I18n::T("名前は、空白や記号のない 24 文字までの文字と数字にしてください（- と _ は使えます）。")); return; }
	if (text.isEmpty()) { m_status->setText(I18n::T("送る文章を入力してください。")); return; }
	if (text.size() > Commands::MaxTextLength) { m_status->setText(I18n::T("文章が長すぎます（4000 文字まで）。")); return; }
	for (const Command& c : Commands::BuiltIn())
		if (c.Is(name)) { m_status->setText(QString(I18n::T("/%1 は Skippy のコマンドです。別の名前にしてください。")).arg(name)); return; }
	const Command* old{ Current() };
	const QString oldName{ old ? old->names.value(0) : QString() };
	int at{ -1 };
	for (int i{ 0 }; i < m_custom.size(); i++)
	{
		if (!oldName.isEmpty() && m_custom[i].Is(oldName)) at = i;
		else if (m_custom[i].Is(name)) { m_status->setText(QString(I18n::T("/%1 はもうあります。一覧で選ぶと変更できます。")).arg(name)); return; }
	}
	if (at >= 0) m_custom[at] = Commands::MakeCustom(name, text);
	else m_custom << Commands::MakeCustom(name, text);
	Commands::SaveCustom(m_custom);
	Fill(name);
	m_status->setText(QString(I18n::T("保存しました。入力欄で /%1 と入力すると使えます。")).arg(name));
}

void CommandsDialog::Delete()
{
	const Command* c{ Current() };
	if (!c) return;
	const QString name{ c->names.value(0) };
	if (QMessageBox::question(this, I18n::T("コマンド"), QString(I18n::T("/%1 を削除しますか？")).arg(name)) != QMessageBox::Yes) return;
	m_custom.removeIf([&](const Command& x) { return x.Is(name); });
	Commands::SaveCustom(m_custom);
	Fill();
}
