#pragma once
#include "Commands.h"

#include <QDialog>

class QLabel;
class QLineEdit;
class QPlainTextEdit;
class QPushButton;
class QTreeWidget;

// "/help": every command, and the user's own ones to add, change and delete.
class CommandsDialog : public QDialog
{
	Q_OBJECT
	friend struct DevWindowTest;   // developer hook --test-windows
public:
	explicit CommandsDialog(QWidget* parent = nullptr);
	QString Chosen() const { return m_chosen; }   // double-clicked: its name goes into the message box

private:
	void Fill(const QString& select = {});
	void ShowCurrent();
	void Save();
	void Delete();
	const Commands::Command* Current() const;     // the marked own command, or nullptr

	QTreeWidget* m_list{};
	QLineEdit* m_name{};
	QPlainTextEdit* m_text{};
	QLabel* m_status{};
	QPushButton* m_save{};
	QPushButton* m_delete{};
	QList<Commands::Command> m_custom;
	QString m_chosen;
};
