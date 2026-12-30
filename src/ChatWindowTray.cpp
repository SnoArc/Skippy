// ChatWindow: coming to the front with the shortcut, and staying in the tray when closed (QuickOpen.h has the settings).
#include "ChatWindow.h"
#include "AiSetup.h"
#include "Bubble.h"
#include "I18n.h"
#include "QuickOpen.h"

#include <QApplication>
#include <QDialog>
#include <QIcon>
#include <QMenu>
#include <QPainter>
#include <QSettings>
#include <QSystemTrayIcon>
#include <QTimer>
#include <utility>

QIcon ChatWindow::AppIcon()
{
	QIcon icon;
	for (const int size : { 16, 20, 24, 32, 48, 64, 256 })
	{
		QPixmap pm(size, size);
		pm.fill(Qt::transparent);
		QPainter p(&pm);
		p.setRenderHint(QPainter::Antialiasing);
		p.setPen(Qt::NoPen);
		p.setBrush(QColor("#3b63ad"));
		p.drawRoundedRect(QRectF(0, 0, size, size), size * 0.24, size * 0.24);
		QFont f("Segoe UI");
		f.setPixelSize(std::max(10, int(size * 0.78)));
		f.setBold(true);
		p.setFont(f);
		p.setPen(Qt::white);
		p.drawText(QRectF(0, -size * 0.04, size, size), Qt::AlignCenter, "S");
		p.end();
		icon.addPixmap(pm);
	}
	return icon;
}

// Only for the user's Skippy, not for the developer hooks (main.cpp).
void ChatWindow::StartQuickOpen()
{
	if (!m_quick)
	{
		m_quick = new QuickOpen(this);
		m_quick->onPressed = [this] { ToggleFromAnywhere(); };
		m_quick->onStartedAgain = [this]
			{
				if (isVisible()) return false;   // a second window is fine as before
				BringUp();
				return true;
			};
	}
	const bool ours{ m_quick->Listen() };
	const QString key{ QuickOpen::KeyText(QuickOpen::Key()) };
	QSettings st;
	if (!ours && !QuickOpen::Running() && st.value("quickOpenTakenShown").toString() != key)
	{
		st.setValue("quickOpenTakenShown", key);   // told once for each shortcut
		ShowNote(QString(I18n::T("%1 は別のアプリが使っています。「設定」のクイックオープンで変更できます。")).arg(key));
	}
	UpdateTray();
}

void ChatWindow::UpdateTray()
{
	const bool on{ m_quick && QuickOpen::KeepRunning() && QSystemTrayIcon::isSystemTrayAvailable() };
	// While hidden, closing a small window (a message) must not end the program.
	QApplication::setQuitOnLastWindowClosed(!on);
	if (!on)
	{
		if (m_tray) m_tray->hide();
		return;
	}
	if (!m_tray)
	{
		m_tray = new QSystemTrayIcon(AppIcon(), this);
		auto* menu{ new QMenu(this) };
		connect(menu->addAction(I18n::T("Skippy を開く")), &QAction::triggered, this, &ChatWindow::BringUp);
		menu->addSeparator();
		connect(menu->addAction(I18n::T("終了")), &QAction::triggered, this, &ChatWindow::Quit);
		m_tray->setContextMenu(menu);
		connect(m_tray, &QSystemTrayIcon::activated, this, [this](QSystemTrayIcon::ActivationReason r)
			{
				if (r == QSystemTrayIcon::Trigger || r == QSystemTrayIcon::DoubleClick) BringUp();
			});
		connect(m_tray, &QSystemTrayIcon::messageClicked, this, [this]
			{
				BringUp();
				if (std::exchange(m_newBalloon, false) && !QApplication::activeModalWidget()) AnswerNewFiles(true);
			});
	}
	m_tray->setToolTip(QuickOpen::On() ? "Skippy   " + QuickOpen::KeyText(QuickOpen::Key()) : QString("Skippy"));
	m_tray->show();
}

bool ChatWindow::StaysInTray() const { return m_tray && m_tray->isVisible(); }

void ChatWindow::BringUp()
{
	if (isMinimized()) setWindowState((windowState() & ~Qt::WindowMinimized) | Qt::WindowActive);   // stays maximized if it was
	show();
	for (const QPointer<QDialog>& d : std::exchange(m_hiddenDialogs, {})) if (d) d->show();
	raise();
	activateWindow();
	// A question that waits for an answer blocks the window: that one has to be in front.
	if (QWidget* question{ QApplication::activeModalWidget() })
	{
		question->raise();
		question->activateWindow();
	}
	else m_input->setFocus();
}

void ChatWindow::HideToTray()
{
	for (QDialog* d : findChildren<QDialog*>())
		if (d->isVisible() && !d->isModal()) { m_hiddenDialogs << d; d->hide(); }   // history, sorting
	hide();
	QSettings st;
	if (st.value("trayHintShown").toBool()) return;
	st.setValue("trayHintShown", true);
	m_newBalloon = false;
	m_tray->showMessage(I18n::T("Skippy は動いたままです"), QuickOpen::On()
		? QString(I18n::T("%1 でいつでも開けます。終了するには、このアイコンを右クリックします。")).arg(QuickOpen::KeyText(QuickOpen::Key()))
		: I18n::T("このアイコンをクリックすると開きます。終了するには右クリックします。"), AppIcon(), 6000);
}

// The shortcut: to the front, or away again when it is in front already.
void ChatWindow::ToggleFromAnywhere()
{
	if (!isVisible() || isMinimized() || !isActiveWindow() || QApplication::activeModalWidget()) { BringUp(); return; }
	if (StaysInTray()) HideToTray();
	else showMinimized();
}

void ChatWindow::Quit()
{
	if (QApplication::activeModalWidget()) { BringUp(); return; }   // an open question first: its answer belongs to this window
	m_quitting = true;
	if (!isVisible() && (FileWorkRunning() || AiSetup::Instance().IsRunning())) BringUp();   // closeEvent asks
	close();
}
