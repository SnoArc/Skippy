#include "PhotosDialog.h"
#include "I18n.h"

#include <QCheckBox>
#include <QComboBox>
#include <QDialogButtonBox>
#include <QDir>
#include <QFileDialog>
#include <QFileInfo>
#include <QFormLayout>
#include <QHBoxLayout>
#include <QJsonObject>
#include <QLabel>
#include <QLineEdit>
#include <QPushButton>
#include <QSettings>
#include <QStandardPaths>
#include <QVBoxLayout>

PhotosDialog::PhotosDialog(const QString& folder, QWidget* parent) : QDialog(parent)
{
	setWindowTitle(I18n::T("写真を撮影日で整理"));
	resize(640, 330);
	auto* v{ new QVBoxLayout(this) };
	auto* intro{ new QLabel(I18n::T("写真と動画を、撮影した年と月のフォルダに分ける計画を作ります。計画を確認して実行するまで、何も動きません。"
		"撮影日の記録がないもの（スクリーンショットなど）は、名前の中の日付か、ファイルの日付を使います。")) };
	intro->setWordWrap(true);
	v->addWidget(intro);
	auto* form{ new QFormLayout };
	v->addLayout(form);
	const QSettings st;
	auto folderRow = [&](const QString& label, const QString& path)
		{
			auto* edit{ new QLineEdit(QDir::toNativeSeparators(path)) };
			auto* choose{ new QPushButton(I18n::T("選択…")) };
			choose->setAutoDefault(false);
			auto* row{ new QHBoxLayout };
			row->addWidget(edit, 1);
			row->addWidget(choose);
			form->addRow(label, row);
			connect(choose, &QPushButton::clicked, this, [this, edit]
				{
					const QString dir{ QFileDialog::getExistingDirectory(this, I18n::T("フォルダを選択"), edit->text()) };
					if (!dir.isEmpty()) edit->setText(QDir::toNativeSeparators(dir));
				});
			connect(edit, &QLineEdit::textChanged, this, &PhotosDialog::Check);
			return edit;
		};
	m_problem = new QLabel;
	m_from = folderRow(I18n::T("写真のあるフォルダ:"), !folder.isEmpty() ? folder : st.value("photosFrom", QStandardPaths::writableLocation(QStandardPaths::DownloadLocation)).toString());
	m_subfolders = new QCheckBox(I18n::T("中のフォルダの写真も（アルバムのフォルダからも取り出します）"));
	form->addRow({}, m_subfolders);
	m_to = folderRow(I18n::T("整理先:"), st.value("photosTo", QStandardPaths::writableLocation(QStandardPaths::PicturesLocation)).toString());
	m_layout = new QComboBox;
	m_layout->addItem(I18n::T("年と月（2026 の中に 2026-03）"), "month");
	m_layout->addItem(I18n::T("年だけ（2026）"), "year");
	m_layout->setCurrentIndex(std::max(0, m_layout->findData(st.value("photosLayout"))));
	form->addRow(I18n::T("フォルダ:"), m_layout);
	m_operation = new QComboBox;
	m_operation->addItem(I18n::T("移動"), "move");
	m_operation->addItem(I18n::T("コピー"), "copy");
	form->addRow(I18n::T("方法:"), m_operation);
	m_problem->setWordWrap(true);
	m_problem->setStyleSheet("color: #e8c07d;");
	v->addWidget(m_problem);
	v->addStretch(1);
	auto* box{ new QDialogButtonBox };
	m_plan = box->addButton(I18n::T("計画を作成"), QDialogButtonBox::AcceptRole);
	box->addButton(I18n::T("閉じる"), QDialogButtonBox::RejectRole);
	v->addWidget(box);
	connect(box, &QDialogButtonBox::accepted, this, [this]
		{
			QSettings s;
			s.setValue("photosFrom", m_from->text().trimmed());
			s.setValue("photosTo", m_to->text().trimmed());
			s.setValue("photosLayout", m_layout->currentData());
			accept();
		});
	connect(box, &QDialogButtonBox::rejected, this, &QDialog::reject);
	Check();
}

void PhotosDialog::Check()
{
	if (!m_plan) return;
	const QString from{ m_from->text().trimmed() }, to{ m_to->text().trimmed() };
	QString why;
	if (!QFileInfo(from).isDir() || QDir::isRelativePath(from)) why = I18n::T("写真のあるフォルダが見つかりません。");
	else if (to.isEmpty() || QDir::isRelativePath(to)) why = I18n::T("整理先のフォルダを選んでください。");
	m_problem->setText(why);
	m_plan->setEnabled(why.isEmpty());
}

QJsonObject PhotosDialog::Arguments() const
{
	return { { "folder", m_from->text().trimmed() }, { "include_subfolders", m_subfolders->isChecked() }, { "destination", m_to->text().trimmed() },
		{ "layout", m_layout->currentData().toString() }, { "operation", m_operation->currentData().toString() } };
}
