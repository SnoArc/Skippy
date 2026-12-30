#pragma once
#include <QDialog>

class QCheckBox;
class QComboBox;
class QLabel;
class QLineEdit;
class QPushButton;

// "/photos": which photos, and into which folders by the date they were taken. Makes only a plan.
class PhotosDialog : public QDialog
{
	Q_OBJECT
	friend struct DevWindowTest;   // developer hook --test-windows
public:
	explicit PhotosDialog(const QString& folder, QWidget* parent = nullptr);   // folder empty: the last one, at first Downloads
	QJsonObject Arguments() const;   // for plan_photos

private:
	void Check();

	QLineEdit* m_from{};
	QCheckBox* m_subfolders{};
	QLineEdit* m_to{};
	QComboBox* m_layout{};
	QComboBox* m_operation{};
	QLabel* m_problem{};
	QPushButton* m_plan{};
};
