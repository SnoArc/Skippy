#pragma once
#include "FilePreview.h"

#include <QFrame>
#include <functional>

class DocReader;
class QAbstractItemView;
class QLabel;
class QModelIndex;
class QPlainTextEdit;
class QPushButton;
class QStackedWidget;
class QThread;
class QToolButton;

// The whole picture, as large as fits; never larger than it is, except a PDF page.
class PictureView : public QWidget
{
public:
	QImage image;
	bool page{ false };
	using QWidget::QWidget;

protected:
	void paintEvent(QPaintEvent*) override;
};

// The file of the chosen row: picture, PDF page or text, beside the results. Hidden until something is shown.
class PreviewPanel : public QFrame
{
	Q_OBJECT
	friend struct DevWindowTest;   // developer hook --test-windows
public:
	using ShowFn = std::function<void(const QString& path, bool open)>;   // open = false: only when the preview is open

	explicit PreviewPanel(QWidget* parent = nullptr);
	~PreviewPanel() override;

	void Show(const QString& path, bool open = true);   // open and already shown: closes it
	QString Path() const { return isVisibleTo(parentWidget()) ? m_path : QString(); }

	// Rows of a table or tree: the preview follows the chosen row; Space opens and closes it (not on a cell with a tick box, where it ticks).
	static void Follow(QAbstractItemView* view, std::function<QString(const QModelIndex&)> pathOf, ShowFn show);

protected:
	void hideEvent(QHideEvent* e) override;

private:
	void Load(int page);
	void Start();
	void Ready(const FilePreview& p);
	void ShowText(const QString& text, bool cut);

	QString m_path;
	int m_page{ 0 };
	int m_pages{ 0 };
	bool m_again{ false };   // another file or page was chosen while one was loading
	QThread* m_thread{};
	DocReader* m_doc{};
	QLabel* m_name{};
	QLabel* m_facts{};
	QLabel* m_note{};
	QLabel* m_pageText{};
	QWidget* m_pageBar{};
	QPushButton* m_prev{};
	QPushButton* m_next{};
	QStackedWidget* m_stack{};
	PictureView* m_picture{};
	QPlainTextEdit* m_text{};
};
