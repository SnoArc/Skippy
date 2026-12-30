#include "PreviewPanel.h"
#include "AppConfig.h"
#include "DocReader.h"
#include "I18n.h"

#include <QAbstractItemView>
#include <QDateTime>
#include <QDir>
#include <QFileInfo>
#include <QHBoxLayout>
#include <QItemSelectionModel>
#include <QKeyEvent>
#include <QLabel>
#include <QLocale>
#include <QPainter>
#include <QPlainTextEdit>
#include <QProcess>
#include <QPushButton>
#include <QStackedWidget>
#include <QThread>
#include <QToolButton>
#include <QVBoxLayout>
#include <memory>

void PictureView::paintEvent(QPaintEvent*)
{
	if (image.isNull()) return;
	const qreal ratio{ devicePixelRatioF() };
	QSizeF s{ QSizeF(image.size()) / ratio };
	if (page || s.width() > width() || s.height() > height()) s.scale(size(), Qt::KeepAspectRatio);
	const QImage shown{ image.scaled((s * ratio).toSize().expandedTo(QSize(1, 1)), Qt::KeepAspectRatio, Qt::SmoothTransformation) };
	QPainter(this).drawImage(QRectF((width() - s.width()) / 2, page ? 0 : (height() - s.height()) / 2, s.width(), s.height()), shown);
}

PreviewPanel::PreviewPanel(QWidget* parent) : QFrame(parent)
{
	setObjectName("previewPanel");
	setMinimumWidth(240);
	auto* v{ new QVBoxLayout(this) };
	v->setContentsMargins(14, 12, 14, 12);
	v->setSpacing(8);
	auto* top{ new QHBoxLayout };
	m_name = new QLabel;
	m_name->setTextFormat(Qt::PlainText);
	m_name->setWordWrap(true);
	m_name->setStyleSheet("font-weight: 600;");
	m_name->setTextInteractionFlags(Qt::TextSelectableByMouse);
	m_name->setSizePolicy(QSizePolicy::Ignored, QSizePolicy::Preferred);   // a long name does not make the panel wider
	top->addWidget(m_name, 1);
	auto* close{ new QToolButton };
	close->setText("✕");
	close->setObjectName("ragToggle");
	close->setToolTip(I18n::T("プレビューを閉じる"));
	close->setAccessibleName(I18n::T("プレビューを閉じる"));
	close->setCursor(Qt::PointingHandCursor);
	connect(close, &QToolButton::clicked, this, &QWidget::hide);
	top->addWidget(close, 0, Qt::AlignTop);
	v->addLayout(top);
	m_facts = new QLabel;
	m_facts->setObjectName("nasCardHint");
	m_facts->setTextFormat(Qt::PlainText);
	m_facts->setWordWrap(true);
	m_facts->setSizePolicy(QSizePolicy::Ignored, QSizePolicy::Preferred);
	v->addWidget(m_facts);

	m_stack = new QStackedWidget;
	m_picture = new PictureView;
	m_text = new QPlainTextEdit;
	m_text->setReadOnly(true);
	m_text->setAccessibleName(I18n::T("プレビュー"));
	m_stack->addWidget(m_picture);
	m_stack->addWidget(m_text);
	v->addWidget(m_stack, 1);
	m_note = new QLabel;
	m_note->setObjectName("nasCardHint");
	m_note->setTextFormat(Qt::PlainText);
	m_note->setWordWrap(true);
	v->addWidget(m_note);

	m_pageBar = new QWidget;
	auto* pages{ new QHBoxLayout(m_pageBar) };
	pages->setContentsMargins(0, 0, 0, 0);
	m_prev = new QPushButton(I18n::T("◀ 前へ"));
	m_next = new QPushButton(I18n::T("次へ ▶"));
	m_pageText = new QLabel;
	m_pageText->setObjectName("nasCardHint");
	m_pageText->setAlignment(Qt::AlignCenter);
	connect(m_prev, &QPushButton::clicked, this, [this] { if (m_page > 0) Load(m_page - 1); });
	connect(m_next, &QPushButton::clicked, this, [this] { if (m_page + 1 < m_pages) Load(m_page + 1); });
	pages->addWidget(m_prev);
	pages->addWidget(m_pageText, 1);
	pages->addWidget(m_next);
	v->addWidget(m_pageBar);

	auto* reveal{ new QPushButton(I18n::T("エクスプローラーで表示")) };
	connect(reveal, &QPushButton::clicked, this, [this]
		{
			QProcess p;   // explorer reads "/select," itself: the usual quoting would break it
			p.setProgram("explorer.exe");
			p.setNativeArguments("/select,\"" + QDir::toNativeSeparators(m_path) + "\"");
			p.startDetached();
		});
	v->addWidget(reveal);
	for (QPushButton* b : { m_prev, m_next, reveal }) { b->setObjectName("secondaryButton"); b->setCursor(Qt::PointingHandCursor); }

	m_doc = new DocReader(this);
	connect(m_doc, &DocReader::Done, this, [this](const DocReader::Result& r) { ShowText(r.text.left(64 * 1024), r.text.size() > 64 * 1024); });
	connect(m_doc, &DocReader::Failed, this, [this](const QString& e) { m_note->setText(e); m_note->show(); });
	hide();
}

PreviewPanel::~PreviewPanel()
{
	// The thread knows nothing of this window: when it is stuck in a slow drive, it is left alone.
	if (m_thread && m_thread->wait(3000)) delete m_thread;
}

void PreviewPanel::Show(const QString& path, bool open)
{
	if (path.isEmpty() || (!open && !isVisibleTo(parentWidget()))) return;
	const bool same{ isVisibleTo(parentWidget()) && path == m_path };
	setVisible(!(same && open));   // asked for again: closed
	if (same) return;
	m_path = path;
	const QFileInfo fi(path);
	m_name->setText(fi.fileName().isEmpty() ? QDir::toNativeSeparators(path) : fi.fileName());
	QStringList facts;
	if (fi.isFile()) facts << QLocale().formattedDataSize(fi.size(), 1, QLocale::DataSizeTraditionalFormat);
	if (fi.exists()) facts << fi.lastModified().toString("yyyy-MM-dd HH:mm");
	m_facts->setText(facts.join(" · ") + "\n" + QDir::toNativeSeparators(fi.path()));
	Load(0);
}

// Closed: nothing is read on for nobody.
void PreviewPanel::hideEvent(QHideEvent* e)
{
	if (!e->spontaneous()) { m_doc->Cancel(); m_again = false; }
	QFrame::hideEvent(e);
}

void PreviewPanel::Load(int page)
{
	m_doc->Cancel();
	m_page = page;
	m_note->setText(I18n::T("読み込み中…"));
	m_note->show();
	if (page == 0) { m_pages = 0; m_pageBar->hide(); m_stack->hide(); }
	m_prev->setEnabled(false);
	m_next->setEnabled(false);
	if (m_thread) m_again = true;   // one at a time: holding the arrow key down must not start hundreds
	else Start();
}

void PreviewPanel::Start()
{
	m_again = false;
	auto result{ std::make_shared<FilePreview>() };
	m_thread = QThread::create([result, path = m_path, page = m_page] { *result = FilePreview::Load(path, page, 1800); });
	connect(m_thread, &QThread::finished, this, [this, result]
		{
			m_thread->deleteLater();
			m_thread = nullptr;
			if (m_again) Start();
			else if (isVisibleTo(parentWidget())) Ready(*result);
		});
	m_thread->start();
}

void PreviewPanel::ShowText(const QString& text, bool cut)
{
	m_text->setPlainText(text);
	m_stack->setCurrentWidget(m_text);
	m_stack->show();
	m_note->setText(cut ? I18n::T("はじめの部分だけを表示しています。") : QString());
	m_note->setVisible(cut);
}

void PreviewPanel::Ready(const FilePreview& p)
{
	m_page = p.page;
	m_pages = p.pages;
	m_pageBar->setVisible(p.pages > 1);
	m_pageText->setText(QString("%1 / %2").arg(p.page + 1).arg(p.pages));
	m_prev->setEnabled(p.page > 0);
	m_next->setEnabled(p.page + 1 < p.pages);
	if (p.kind == FilePreview::Kind::Document)
	{
		if (QFileInfo(m_path).size() > 50 * 1024 * 1024) m_note->setText(I18n::T("ファイルが大きいため、ここでは表示しません。"));
		else m_doc->Read(m_path, AppConfig::DrawingOcrExe());
		return;
	}
	if (p.kind == FilePreview::Kind::Text) { ShowText(p.text, p.cut); return; }
	m_picture->image = p.image;
	m_picture->page = p.pages > 0;
	m_picture->setAccessibleName(m_name->text());
	m_picture->update();
	m_stack->setCurrentWidget(m_picture);
	m_stack->show();
	m_note->setText(p.note.isEmpty() && p.size.isValid() ? QString("%1 × %2").arg(p.size.width()).arg(p.size.height()) : p.note);
	m_note->setVisible(!m_note->text().isEmpty());
}

namespace
{
	struct SpaceKey : QObject
	{
		QAbstractItemView* view;
		std::function<void()> press;
		SpaceKey(QAbstractItemView* v, std::function<void()> f) : QObject(v), view(v), press(std::move(f)) { v->installEventFilter(this); }
		bool eventFilter(QObject*, QEvent* e) override
		{
			if (e->type() != QEvent::KeyPress || static_cast<QKeyEvent*>(e)->key() != Qt::Key_Space || static_cast<QKeyEvent*>(e)->modifiers()) return false;
			const QModelIndex i{ view->currentIndex() };
			if (!i.isValid() || i.data(Qt::CheckStateRole).isValid()) return false;   // a tick box: Space ticks it
			press();
			return true;
		}
	};
}

void PreviewPanel::Follow(QAbstractItemView* view, std::function<QString(const QModelIndex&)> pathOf, ShowFn show)
{
	connect(view->selectionModel(), &QItemSelectionModel::currentChanged, view, [pathOf, show](const QModelIndex& i) { if (i.isValid()) show(pathOf(i), false); });
	new SpaceKey(view, [view, pathOf, show] { show(pathOf(view->currentIndex()), true); });
}
