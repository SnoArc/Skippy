#include "ProjectDialog.h"
#include "AppConfig.h"
#include "I18n.h"
#include "Theme.h"

#include <QDir>
#include <QFile>
#include <QFileDialog>
#include <QFileInfo>
#include <QHBoxLayout>
#include <QLabel>
#include <QLineEdit>
#include <QListWidget>
#include <QLocale>
#include <QMessageBox>
#include <QPlainTextEdit>
#include <QPushButton>
#include <QSettings>
#include <QTimer>
#include <QVBoxLayout>

ProjectDialog::ProjectDialog(const Projects::Project& project, QWidget* parent)
	: QDialog(parent), m_project(project)
{
	setWindowTitle(project.id.isEmpty() ? I18n::T("新しいプロジェクト") : I18n::T("プロジェクトの設定"));
	resize(660, 620);
	Theme::ApplyDarkTitleBar(this);
	auto* v{ new QVBoxLayout(this) };
	v->setContentsMargins(14, 12, 14, 12);
	v->setSpacing(8);
	auto grey = [](const QString& text)
		{
			auto* l{ new QLabel(text) };
			l->setWordWrap(true);
			l->setStyleSheet("color: #8c9ab0;");
			return l;
		};

	v->addWidget(new QLabel(I18n::T("プロジェクトの名前")));
	m_name = new QLineEdit(project.name);
	m_name->setMaxLength(Projects::MaxName);
	m_name->setPlaceholderText(I18n::T("例: 京都旅行"));
	v->addWidget(m_name);

	v->addSpacing(6);
	v->addWidget(new QLabel(I18n::T("AI への指示（なくてもかまいません）")));
	m_instructions = new QPlainTextEdit(project.instructions);
	m_instructions->setTabChangesFocus(true);
	m_instructions->setPlaceholderText(I18n::T("例: 予算は 10 万円。歩く距離は短めに。"));
	v->addWidget(m_instructions, 2);

	v->addSpacing(6);
	v->addWidget(new QLabel(I18n::T("ファイル（なくてもかまいません）")));
	m_files = new QListWidget;
	m_files->setSelectionMode(QAbstractItemView::ExtendedSelection);
	v->addWidget(m_files, 2);
	auto* row{ new QHBoxLayout };
	auto* add{ new QPushButton(I18n::T("ファイルを追加…")) };
	m_again = new QPushButton(I18n::T("変更されたファイルを読み直す"));
	m_remove = new QPushButton(I18n::T("外す"));
	row->addWidget(add);
	row->addWidget(m_again);
	row->addWidget(m_remove);
	row->addStretch(1);
	v->addLayout(row);
	m_status = new QLabel;
	m_status->setWordWrap(true);
	v->addWidget(m_status);
	v->addWidget(grey(I18n::T("指示とファイルの本文は、このプロジェクトのチャットで質問するたびに、選択中の AI に送られます（ナレッジベースのチャットでは指示だけ）。"
		"ファイルは追加したときの内容の控えで、元のファイルは変わりません。")));

	auto* bottom{ new QHBoxLayout };
	m_save = new QPushButton(I18n::T("保存"));
	m_save->setObjectName("primaryButton");
	auto* cancel{ new QPushButton(I18n::T("キャンセル")) };
	bottom->addStretch(1);
	bottom->addWidget(m_save);
	bottom->addWidget(cancel);
	v->addLayout(bottom);
	for (QPushButton* b : { add, m_again, m_remove, cancel }) b->setAutoDefault(false);
	m_save->setDefault(true);

	connect(add, &QPushButton::clicked, this, [this]
		{
			const QStringList paths{ QFileDialog::getOpenFileNames(this, I18n::T("プロジェクトにファイルを追加（複数選べます）"), QSettings().value("lastPdfDir").toString(), DocReader::FileFilter()) };
			if (paths.isEmpty()) return;
			QSettings().setValue("lastPdfDir", QFileInfo(paths.first()).absolutePath());
			AddFiles(paths);
		});
	connect(m_again, &QPushButton::clicked, this, &ProjectDialog::ReadChanged);
	connect(m_remove, &QPushButton::clicked, this, &ProjectDialog::RemoveSelected);
	connect(m_files, &QListWidget::itemSelectionChanged, this, [this] { m_remove->setEnabled(!m_reading && !m_files->selectedItems().isEmpty()); });
	connect(m_save, &QPushButton::clicked, this, &ProjectDialog::Save);
	connect(cancel, &QPushButton::clicked, this, &QDialog::reject);
	connect(&m_reader, &DocReader::Done, this, [this](const DocReader::Result& r)
		{
			if (!r.cachePath.isEmpty()) QFile::remove(r.cachePath);   // the text is kept in the project
			if (!m_reading) return;
			const QString path{ m_waiting.takeFirst() };
			const Projects::File f{ QFileInfo(path).fileName(), path, r.text.trimmed(), m_modified };
			int at{ -1 }, others{ 0 };
			for (int i{ 0 }; i < m_project.files.size(); i++)
				if (QFileInfo(m_project.files[i].path) == QFileInfo(path)) at = i;
				else others += (int)m_project.files[i].text.size();
			QString problem;
			if (f.text.isEmpty()) problem = I18n::T("このファイルには、読める文字がありません。");
			else if (others + f.text.size() > Projects::MaxFileText)
				problem = QString(I18n::T("プロジェクトに入る文字数（全部で %1 文字）を超えるため、追加できません。\n大きな資料は、ナレッジベースに入れて「/資料」で質問してください。"))
					.arg(QLocale().toString(Projects::MaxFileText));
			else if (at >= 0) m_project.files[at] = f;
			else m_project.files << f;
			m_reading = false;
			// from the event loop: the reader's process has to finish first, and the message box must not hold it up
			QTimer::singleShot(0, this, [this, problem, name = f.name]
				{
					if (!problem.isEmpty()) QMessageBox::warning(this, windowTitle(), name + "\n\n" + problem);
					ReadNext();
				});
		});
	connect(&m_reader, &DocReader::Failed, this, [this](const QString& err)
		{
			if (!m_reading) return;
			const QString name{ QFileInfo(m_waiting.takeFirst()).fileName() };
			m_reading = false;
			QTimer::singleShot(0, this, [this, name, err]
				{
					QMessageBox::warning(this, windowTitle(), name + "\n\n" + err);
					ReadNext();
				});
		});
	UpdateState();
	m_name->setFocus();
}

void ProjectDialog::AddFiles(const QStringList& paths)
{
	for (const QString& p : paths) if (!m_waiting.contains(p)) m_waiting << p;
	ReadNext();
}

void ProjectDialog::ReadNext()
{
	if (!m_reading && !m_waiting.isEmpty())
	{
		m_reading = true;
		m_modified = QFileInfo(m_waiting.first()).lastModified();
		UpdateState();
		m_reader.Read(m_waiting.first(), AppConfig::DrawingOcrExe());   // may fail at once
		return;
	}
	UpdateState();
}

void ProjectDialog::ReadChanged()
{
	QStringList paths;
	for (const Projects::File& f : m_project.files) if (f.Changed()) paths << f.path;
	AddFiles(paths);
}

void ProjectDialog::RemoveSelected()
{
	for (int i{ m_files->count() - 1 }; i >= 0; i--) if (m_files->item(i)->isSelected()) m_project.files.removeAt(i);
	UpdateState();
}

void ProjectDialog::UpdateState()
{
	m_files->clear();
	bool changed{ false };
	for (const Projects::File& f : m_project.files)
	{
		const bool c{ f.Changed() };
		changed = changed || c;
		auto* it{ new QListWidgetItem(QString(I18n::T("%1  ·  %2文字")).arg(f.name, QLocale().toString(f.text.size()))
			+ (c ? "  ·  " + I18n::T("元のファイルが変わっています") : QString()), m_files) };
		it->setToolTip(QDir::toNativeSeparators(f.path));
	}
	m_again->setVisible(changed);
	m_again->setEnabled(!m_reading);
	m_remove->setEnabled(false);
	m_save->setEnabled(!m_reading);
	m_status->setText(m_reading ? QString(I18n::T("読み込み中: %1")).arg(QFileInfo(m_waiting.first()).fileName())
		: m_project.files.isEmpty() ? QString()
		: QString(I18n::T("%1 / %2 文字を使用中")).arg(QLocale().toString(m_project.TextSize()), QLocale().toString(Projects::MaxFileText)));
}

void ProjectDialog::Save()
{
	Projects::Project p{ m_project };
	p.name = m_name->text().simplified();
	p.instructions = m_instructions->toPlainText().trimmed();
	QString problem;
	if (p.name.isEmpty()) problem = I18n::T("プロジェクトの名前を入力してください。");
	else if (p.instructions.size() > Projects::MaxInstructions)
		problem = QString(I18n::T("指示が長すぎます（%1 文字）。%2 文字までにしてください。")).arg(QLocale().toString(p.instructions.size()), QLocale().toString(Projects::MaxInstructions));
	for (const Projects::Project& x : Projects::List())
		if (problem.isEmpty() && x.id != p.id && x.name.compare(p.name, Qt::CaseInsensitive) == 0) problem = I18n::T("同じ名前のプロジェクトがあります。別の名前にしてください。");
	if (problem.isEmpty() && !Projects::Save(p)) problem = I18n::T("保存できませんでした。少し待ってからもう一度お試しください。");
	if (!problem.isEmpty()) { QMessageBox::warning(this, windowTitle(), problem); return; }
	m_project = p;
	accept();
}
