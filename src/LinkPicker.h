#pragma once
#include <QDialog>
#include <QList>
#include <QString>
#include <QStringList>

class QLabel;
class QPushButton;
class QTreeWidget;
class QTreeWidgetItem;

// The pages a web page links to, grouped by web folder and by the heading they stand under, with ticks. A list page often
// links to another folder of the site (/collections/list -> /kanji/x), so the user picks what to import.
class LinkPicker : public QDialog
{
	Q_OBJECT
	friend struct DevWindowTest;   // developer hook --test-windows
public:
	struct Link
	{
		QString url, title, heading, group;   // group: "www.example.com/kanji/"
		bool inFolder{ false };               // in the folder of the page the user entered: ticked from the start
	};

	LinkPicker(const QStringList& startPages, const QList<Link>& links, const QString& leftOut, QWidget* parent = nullptr);
	QStringList Selected() const;   // addresses, in the order of the list
	static int Minutes(int pages) { return pages * 2 / 60 > 1 ? pages * 2 / 60 : 1; }

private:
	void UpdateCount();

	QTreeWidget* m_tree{};
	QLabel* m_count{};
	QPushButton* m_ok{};
	bool m_countQueued{ false };
};
