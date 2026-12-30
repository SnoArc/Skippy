#pragma once
#include "DocReader.h"
#include "Projects.h"

#include <QDialog>

class QLabel;
class QLineEdit;
class QListWidget;
class QPlainTextEdit;
class QPushButton;

// A new project, or the name, instructions and files of one. Nothing is written before "Save".
class ProjectDialog : public QDialog
{
	Q_OBJECT
	friend struct DevWindowTest;   // developer hook --test-windows
public:
	explicit ProjectDialog(const Projects::Project& project, QWidget* parent = nullptr);
	const Projects::Project& Result() const { return m_project; }

private:
	void AddFiles(const QStringList& paths);
	void ReadNext();
	void ReadChanged();
	void RemoveSelected();
	void UpdateState();
	void Save();

	Projects::Project m_project;
	QStringList m_waiting;         // files to read, the first one is being read
	QDateTime m_modified;          // of that one, before reading
	bool m_reading{ false };
	DocReader m_reader;
	QLineEdit* m_name{};
	QPlainTextEdit* m_instructions{};
	QListWidget* m_files{};
	QLabel* m_status{};
	QPushButton* m_remove{};
	QPushButton* m_again{};
	QPushButton* m_save{};
};
