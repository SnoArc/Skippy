// ChatWindow: "6 new files in Downloads" (NewFiles.h), as a line above the message box and from the tray icon.
#include "ChatWindow.h"
#include "I18n.h"
#include "SettingsDialog.h"
#include "SortingDialog.h"

#include <QApplication>
#include <QDir>
#include <QFileInfo>
#include <QLabel>
#include <QPushButton>
#include <QSystemTrayIcon>
#include <QTimer>

// Only for the user's Skippy, not for the developer hooks (main.cpp).
void ChatWindow::StartNewFileAlerts()
{
	if (m_newFilesTimer) { LookForNewFiles(); return; }
	m_newFilesTimer = new QTimer(this);
	m_newFilesTimer->setInterval(5 * 60 * 1000);
	connect(m_newFilesTimer, &QTimer::timeout, this, &ChatWindow::LookForNewFiles);
	m_newFilesTimer->start();
	QTimer::singleShot(20 * 1000, this, &ChatWindow::LookForNewFiles);
}

void ChatWindow::LookForNewFiles()
{
	if (FileWorkRunning()) return;   // Skippy's own files are not news; the next look comes soon
	QString error;
	const QStringList hidden{ SettingsDialog::ReadPrivatePaths(&error) };
	m_newAlerts = NewFiles::On() && error.isEmpty() ? m_newFiles.Look(SettingsDialog::ReadOrganizationProfile(), hidden) : QList<NewFiles::Alert>{};
	ShowNewFiles();
	if (m_newAlerts.isEmpty()) return;

	// Outside the window: only for files not mentioned there yet, and at most once an hour.
	const auto fresh{ std::find_if(m_newAlerts.begin(), m_newAlerts.end(), [this](const NewFiles::Alert& a)
		{ return std::any_of(a.names.begin(), a.names.end(), [&](const QString& n) { return !m_newMentioned.contains(a.folder + "/" + n); }); }) };
	if (fresh == m_newAlerts.end() || isActiveWindow() || !StaysInTray() || (m_newMentionedAt.isValid() && m_newMentionedAt.secsTo(QDateTime::currentDateTime()) < 60 * 60)) return;
	if (fresh != m_newAlerts.begin())   // the click on the message opens the folder that is shown first
	{
		std::rotate(m_newAlerts.begin(), fresh, fresh + 1);
		ShowNewFiles();
	}
	const NewFiles::Alert& a{ m_newAlerts.first() };
	for (const QString& n : a.names) m_newMentioned << a.folder + "/" + n;
	m_newMentionedAt = QDateTime::currentDateTime();
	m_newBalloon = true;
	m_tray->showMessage(NewFilesText(a), I18n::T("クリックすると、整理の画面を開きます。"), AppIcon(), 10000);
}

QString ChatWindow::NewFilesText(const NewFiles::Alert& a)
{
	const QString folder{ QFileInfo(a.folder).fileName() };
	if (a.names.size() == 1) return QString(I18n::T("「%1」に新しいファイル: %2")).arg(folder, a.names.first());
	return QString(I18n::T("「%1」に新しいファイルが %2 件あります。")).arg(folder).arg(a.names.size());
}

void ChatWindow::ShowNewFiles()
{
	m_newBar->setVisible(!m_newAlerts.isEmpty());
	if (m_newAlerts.isEmpty()) return;
	const NewFiles::Alert& a{ m_newAlerts.first() };
	m_newLabel->setText(NewFilesText(a) + (a.rule.isEmpty() ? QString() : " " + QString(I18n::T("ルール「%1」で %2 件を整理できます。")).arg(a.rule).arg(a.forRule)));
	m_newLabel->setToolTip(QDir::toNativeSeparators(a.folder) + "\n" + a.names.mid(0, 15).join('\n') + (a.names.size() > 15 ? "\n…" : ""));
	m_newSort->setText(a.rule.isEmpty() ? I18n::T("整理する") : I18n::T("計画を見る"));
}

// sort: the plan of the rule, or the sorting window with this folder. Nothing is moved before the user says so there.
void ChatWindow::AnswerNewFiles(bool sort)
{
	m_newBalloon = false;
	if (m_newAlerts.isEmpty()) return;
	const NewFiles::Alert a{ m_newAlerts.first() };
	if (sort && !a.rule.isEmpty() && Busy()) { RunRule(a.rule); return; }   // says that something is running; the line stays
	m_newFiles.Told(a);
	m_newAlerts.removeFirst();
	ShowNewFiles();
	if (!sort) return;
	if (!a.rule.isEmpty()) RunRule(a.rule);
	else OpenSorting(true, a.folder);
}
