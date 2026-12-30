#pragma once
#include <QDialog>
#include <QStringList>

class QCheckBox;
class QLabel;
class QLineEdit;
class QListWidget;
class QPushButton;

// "/memory": what Skippy remembers. Everything is saved at once; a double-click changes one.
class MemoryDialog : public QDialog
{
	Q_OBJECT
	friend struct DevWindowTest;   // developer hook --test-windows
public:
	explicit MemoryDialog(QWidget* parent = nullptr);

private:
	void Fill(int select = -1);
	void Add();
	void Changed(int row);
	void Delete();
	void UpdateState(const QString& problem = {});

	QStringList m_items;
	QCheckBox* m_on{};
	QListWidget* m_list{};
	QLineEdit* m_new{};
	QLabel* m_status{};
	QPushButton* m_add{};
	QPushButton* m_delete{};
	bool m_filling{ false };
};
