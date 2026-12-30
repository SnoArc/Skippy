#pragma once
// First start: choose an AI, install it, sign in, start. Plain words and one button per AI; everything can be skipped.
#include "AiSetup.h"
#include <QDialog>
#include <QHash>
#include <QPointer>
#include <QTimer>

class QLabel;
class QLineEdit;
class QProgressBar;
class QPushButton;

class SetupDialog : public QDialog
{
	Q_OBJECT
	friend struct DevWindowTest;   // developer hook --test-windows
public:
	explicit SetupDialog(QWidget* parent = nullptr);
	~SetupDialog() override;
	QString Chosen() const { return m_chosen; }   // "claude" | "google" | "llama", empty when skipped
	void done(int result) override;               // the name is kept however the window is closed

private:
	enum class State { Checking, NotInstalled, Installing, SignedOut, SigningIn, Ready };
	struct Row
	{
		State state{ State::Checking };
		QLabel* status{};
		QPushButton* main{};     // Install -> Sign in -> Use this AI
		QPushButton* other{};    // Cancel / The browser did not open
		QProgressBar* bar{};
		QString note;            // last error or progress text
		QPointer<QProcess> check;
		bool terminal{ false };   // sign-in was moved to a terminal window
	};
	QWidget* MakeRow(const QString& key, const QString& name, const QString& about);
	void Check(const QString& key);
	void SetState(const QString& key, State s);
	void Draw(const QString& key);
	void DrawAll();
	void OnMain(const QString& key);
	void OnOther(const QString& key);
	static QString KeyOf(AiSetup::Tool t);

	QLineEdit* m_name{};
	QHash<QString, Row> m_rows;
	QString m_chosen;
	QString m_model;        // suggested model for this PC
	QTimer m_poll;          // while a sign-in runs in a window Skippy cannot see (terminal)
};
