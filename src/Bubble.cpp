#include "Bubble.h"
#include "ChatTypes.h"
#include "I18n.h"
#include "PreviewPanel.h"
#include "PlanSummary.h"
#include "Theme.h"
#include <QApplication>
#include <QScrollBar>
#include <QPlainTextEdit>
#include <QTextBlock>
#include <QTextCursor>

#include <QClipboard>
#include <QDesktopServices>
#include <QUrl>
#include <QDir>
#include <QFileInfo>
#include <QGuiApplication>
#include <QHBoxLayout>
#include <QHeaderView>
#include <QInputMethodEvent>
#include <QJsonArray>
#include <functional>
#include <utility>
#include <QLabel>
#include <QMenu>
#include <QMessageBox>
#include <QPainter>
#include <QProcess>
#include <QProgressBar>
#include <QPushButton>
#include <QRegularExpression>
#include <QSet>
#include <QStyle>
#include <QTableWidget>
#include <QTreeWidget>
#include <QTextDocument>
#include <QTimer>
#include <QToolButton>
#include <QVBoxLayout>
#include <algorithm>

#include <windows.h>
#include <shlobj.h>
#include <shellapi.h>

namespace
{
	// Prefixes "⚠ " unless the text already carries its own marker (⚠ / ℹ / ✖ …), so plan cards never
	// show doubled markers such as "⚠ ⚠" or "⚠ ℹ".
	QString WithWarnMarker(const QString& text)
	{
		static const QStringList markers{ "⚠", "ℹ", "✖", "✓", "❗", "⛔", "🔒", "📁", "※", "⟳" };
		const QString t{ text.trimmed() };
		for (const QString& m : markers)
			if (t.startsWith(m)) return t;
		return "⚠ " + t;
	}

	QString FormatBytesJp(qint64 bytes)
	{
		if (bytes <= 0) return "";
		if (bytes >= 1024LL * 1024 * 1024) return QString::number(bytes / (1024.0 * 1024.0 * 1024.0), 'f', 2) + " GB";
		if (bytes >= 1024LL * 1024) return QString::number(bytes / (1024.0 * 1024.0), 'f', 1) + " MB";
		if (bytes >= 1024LL) return QString::number(bytes / 1024.0, 'f', 1) + " KB";
		return QString::number(bytes) + " B";
	}

	QString ParentFolderOf(const QString& fullPath)
	{
		QString norm{ QDir::toNativeSeparators(fullPath) };
		while (norm.endsWith('\\') && norm.size() > 3) norm.chop(1);
		int idx{ (int)norm.lastIndexOf('\\') };
		// L2: the parent of C:\foo.txt is the drive root "C:\" (not "C:", which means the current folder on C).
		if (idx == 2 && norm.size() > 2 && norm[1] == ':') return norm.left(3);
		return idx > 0 ? norm.left(idx) : norm;
	}

	QString LeafNameOf(const QString& fullPath)
	{
		QString norm{ QDir::toNativeSeparators(fullPath) };
		while (norm.endsWith('\\') && norm.size() > 3) norm.chop(1);
		int idx{ (int)norm.lastIndexOf('\\') };
		return idx >= 0 ? norm.mid(idx + 1) : norm;
	}

	void OpenInExplorer(const QString& path, QWidget* parent)
	{
		if (path.trimmed().isEmpty()) return;
		QString native{ QDir::toNativeSeparators(path.trimmed()) };
		while (native.endsWith('\\') && native.size() > 3) native.chop(1);

		// Only folders, and only by "explore": a path from an answer must never start a program.
		auto showFolder = [](const QString& dir)
			{
				const QFileInfo d(dir);
				return d.isAbsolute() && d.isDir()
					&& reinterpret_cast<INT_PTR>(ShellExecuteW(nullptr, L"explore", reinterpret_cast<LPCWSTR>(dir.utf16()), nullptr, nullptr, SW_SHOWNORMAL)) > 32;
			};
		if (showFolder(native)) return;

		QFileInfo fi(native);

		if (fi.isAbsolute() && fi.exists())
		{
			PIDLIST_ABSOLUTE pidl{ nullptr };
			if (SUCCEEDED(SHParseDisplayName(reinterpret_cast<LPCWSTR>(native.utf16()), nullptr, &pidl, 0, nullptr)) && pidl)
			{
				HRESULT hr{ SHOpenFolderAndSelectItems(pidl, 0, nullptr, 0) };
				ILFree(pidl);
				if (SUCCEEDED(hr)) return;
			}
		}

		if (showFolder(ParentFolderOf(native))) return;

		QMessageBox::warning(parent, I18n::T("フォルダを開けません"),
			I18n::T("指定されたファイルまたはフォルダにアクセスできませんでした:\n\n") + native);
	}

	// Renders sanitized Markdown into clean HTML with distinct bold heading sizes,
	// generous line-height (152%), and soft-tinted inline code / emphasis, respecting user font settings.
	QString RenderStyledMarkdown(const QString& sanitizedMd, bool isError)
	{
		const Theme::FontSettings fs{ Theme::ReadFontSettings() };
		QTextDocument doc;
		doc.setDefaultFont(Theme::MakeFont(fs));
		doc.setMarkdown(sanitizedMd);

		const QColor bodyCol{ isError ? QColor("#e89ca3") : QColor("#cbd5e1") };
		const QColor headingCol{ isError ? QColor("#f2b6bc") : QColor("#e8eef6") };
		const QColor boldCol{ isError ? QColor("#f2b6bc") : QColor("#e4ebf5") };
		const QColor codeFg("#a6c2f5");
		const QColor codeBg("#1f2738");
		const QColor blockCodeBg("#151a25");
		const QColor linkCol("#8cb2f0");
		const QStringList bodyFams{ Theme::BuildFontFallbackChain(fs.family) };
		QStringList monoFams{ QStringLiteral("Cascadia Mono"), QStringLiteral("Consolas") };
		monoFams << bodyFams;

		QTextCursor cur(&doc);
		for (QTextBlock blk{ doc.begin() }; blk.isValid(); blk = blk.next())
		{
			QTextBlockFormat bf{ blk.blockFormat() };
			const int hLevel{ bf.headingLevel() };
			const bool isCodeBlock{ bf.hasProperty(QTextFormat::BlockCodeFence) || bf.nonBreakableLines() };
			const bool inList{ blk.textList() != nullptr };

			if (hLevel >= 1)
			{
				bf.setLineHeight(132, QTextBlockFormat::ProportionalHeight);
				bf.setTopMargin(blk == doc.begin() ? 2.0 : (hLevel == 1 ? 16.0 : hLevel == 2 ? 14.0 : 11.0));
				bf.setBottomMargin(hLevel <= 2 ? 7.0 : 5.0);
			}
			else if (isCodeBlock)
			{
				bf.setLineHeight(138, QTextBlockFormat::ProportionalHeight);
				bf.setBackground(blockCodeBg);
				bf.setLeftMargin(10.0);
				bf.setRightMargin(10.0);
			}
			else if (inList)
			{
				bf.setLineHeight(152, QTextBlockFormat::ProportionalHeight);
				bf.setTopMargin(2.0);
				bf.setBottomMargin(4.0);
			}
			else
			{
				bf.setLineHeight(155, QTextBlockFormat::ProportionalHeight);
				bf.setTopMargin(2.0);
				bf.setBottomMargin(blk.next().isValid() ? 9.0 : 2.0);
			}
			cur.setPosition(blk.position());
			cur.setBlockFormat(bf);

			if (hLevel >= 1)
			{
				const qreal delta{ hLevel == 1 ? 4.5 : hLevel == 2 ? 2.5 : hLevel == 3 ? 1.2 : 0.4 };
				cur.setPosition(blk.position());
				cur.setPosition(blk.position() + blk.length() - 1, QTextCursor::KeepAnchor);
				QTextCharFormat cf;
				cf.setFontFamilies(bodyFams);
				cf.setFontPointSize(fs.sizePt + delta);
				cf.setFontWeight(QFont::Bold);
				cf.setForeground(headingCol);
				cur.mergeCharFormat(cf);
				continue;
			}

			for (auto it{ blk.begin() }; !it.atEnd(); ++it)
			{
				const QTextFragment frag{ it.fragment() };
				if (!frag.isValid()) continue;
				QTextCharFormat orig{ frag.charFormat() };
				QTextCharFormat patch;
				if (orig.isAnchor())
				{
					patch.setFontFamilies(bodyFams);
					patch.setFontPointSize(fs.sizePt);
					patch.setFontWeight(fs.weight);
					patch.setForeground(linkCol);
					patch.setFontUnderline(false);
				}
				else if (isCodeBlock || orig.fontFixedPitch())
				{
					patch.setFontFamilies(monoFams);
					patch.setFontPointSize(std::max(8.0, fs.sizePt - (isCodeBlock ? 1.2 : 1.0)));
					patch.setForeground(isCodeBlock ? QColor("#c9d5e6") : codeFg);
					if (!isCodeBlock) patch.setBackground(codeBg);
				}
				else if (orig.fontWeight() >= QFont::Bold)
				{
					patch.setFontFamilies(bodyFams);
					patch.setFontPointSize(fs.sizePt);
					patch.setFontWeight(QFont::Bold);
					patch.setForeground(boldCol);
				}
				else
				{
					patch.setFontFamilies(bodyFams);
					patch.setFontPointSize(fs.sizePt);
					patch.setFontWeight(fs.weight);
					if (!orig.hasProperty(QTextFormat::ForegroundBrush))
						patch.setForeground(bodyCol);
				}
				if (!patch.isEmpty())
				{
					cur.setPosition(frag.position());
					cur.setPosition(frag.position() + frag.length(), QTextCursor::KeepAnchor);
					cur.mergeCharFormat(patch);
				}
			}
		}
		// What Qt understood as a picture or a background, whatever way it was written: only http(s) links are opened, and
		// nothing is loaded. In this HTML, written by Qt, a < of the text is always &lt;.
		static const QRegularExpression loads{ R"(<img\b[^>]*>|\sbackground="[^"]*"|background-image:\s*url\([^)]*\);?)" };
		return doc.toHtml().remove(loads);
	}

	QTableWidget* MakeNasTable(const QStringList& headers)
	{
		auto* t{ new QTableWidget(0, (int)headers.size()) };
		t->setObjectName("nasTable");
		t->setHorizontalHeaderLabels(headers);
		t->setAlternatingRowColors(true);
		t->setShowGrid(false);
		t->setFrameShape(QFrame::NoFrame);
		t->setVerticalScrollMode(QAbstractItemView::ScrollPerPixel);
		t->setHorizontalScrollMode(QAbstractItemView::ScrollPerPixel);
		t->setSelectionBehavior(QAbstractItemView::SelectRows);
		t->setSelectionMode(QAbstractItemView::SingleSelection);
		t->setEditTriggers(QAbstractItemView::NoEditTriggers);
		t->setWordWrap(false);
		t->setTextElideMode(Qt::ElideMiddle);
		t->verticalHeader()->setVisible(false);
		t->verticalHeader()->setDefaultSectionSize(31);
		t->horizontalHeader()->setHighlightSections(false);
		t->horizontalHeader()->setStretchLastSection(true);
		return t;
	}
}

// ------------------------------------------------------------------ Markdown sanitizer

static QString SanitizeMarkdown(const QString& md, bool keepTags, int& open, bool& even);

QString SanitizeMarkdownForQt(const QString& md)
{
	// Qt collects HTML until every tag is closed: one <p> or <b> left open (an answer that is still being written, too) would
	// hide the rest of the text. Then the tags are shown as text instead.
	int open{ 0 };
	bool even{ true };
	const QString clean{ SanitizeMarkdown(md, true, open, even) };
	return even && open == 0 ? clean : SanitizeMarkdown(md, false, open, even);
}

static QString SanitizeMarkdown(const QString& md, bool keepTags, int& open, bool& even)
{
	static const QSet<QString> htmlTags{
		// M9: no raw <a> / <img>: untrusted text could link to file:/// or load remote images.
		// Markdown links still work and are opened only for http(s) (see the Bubble constructor).
		"b", "i", "u", "s", "em", "strong", "code", "pre", "br", "hr", "p",
		"sub", "sup", "span", "div", "table", "tr", "td", "th", "thead", "tbody",
		"ul", "ol", "li", "h1", "h2", "h3", "h4", "h5", "h6", "blockquote",
		"details", "summary", "del", "ins", "mark", "kbd"
	};
	static const QRegularExpression angleTag{ R"(<(/?)([A-Za-z][A-Za-z0-9_]*)([^<>\n]*)>|<(?=[A-Za-z/])|!\[)" };

	auto escapeOutsideInlineCode = [&](const QString& seg) -> QString
		{
			static const QRegularExpression inlineCode{ R"((`+[^`\n]+`+))" };
			QString out;
			int pos{ 0 };
			auto it{ inlineCode.globalMatch(seg) };
			auto escapePlain = [&](const QString& plain) -> QString
				{
					QString res;
					int last{ 0 };
					auto mIt{ angleTag.globalMatch(plain) };
					while (mIt.hasNext())
					{
						auto m{ mIt.next() };
						const QString tag{ m.captured(2).toLower() };
						res += plain.mid(last, m.capturedStart() - last);
						last = (int)m.capturedEnd();
						if (m.captured(0) == "![") { res += "[🖼 "; continue; }   // a picture: a link, never loaded
						// Without its attributes: style, background … can name files and servers.
						if (tag == "br" || tag == "hr") { res += "<" + tag + "/>"; continue; }
						if (keepTags && htmlTags.contains(tag))
						{
							const bool alone{ m.captured(3).endsWith('/') };
							if (!alone) open += m.captured(1).isEmpty() ? 1 : -1;
							even = even && open >= 0;
							res += "<" + m.captured(1) + tag + (alone ? "/>" : ">");
							continue;
						}
						// Unknown, or a tag that goes on in the next line.
						QString raw{ m.captured(0) };
						raw.replace('<', "&lt;").replace('>', "&gt;");
						res += raw;
					}
					res += plain.mid(last);
					return res;
				};
			while (it.hasNext())
			{
				auto m{ it.next() };
				out += escapePlain(seg.mid(pos, m.capturedStart() - pos));
				out += m.captured(0);
				pos = (int)m.capturedEnd();
			}
			out += escapePlain(seg.mid(pos));
			return out;
		};

	const QStringList lines{ md.split('\n') };
	QStringList out;
	out.reserve(lines.size());
	bool inFence{ false }, inList{ false };
	QString fenceMark;
	// Exactly what Qt takes for a code block: anything else would leave tags in the text that hide what follows them.
	static const QRegularExpression fence{ R"(^(`{3,}(?=[^`]*$)|~{3,}))" }, item{ R"(^\s*([-*+]|\d{1,9}[.)])\s)" };
	for (const QString& line : lines)
	{
		const QString trimmed{ line.trimmed() };
		if (inFence)
		{
			out << line;
			if (trimmed.size() >= fenceMark.size() && trimmed.count(fenceMark[0]) == trimmed.size()) inFence = false;
			continue;
		}
		if (item.match(line).hasMatch()) inList = true;
		else if (!trimmed.isEmpty() && !line[0].isSpace()) inList = false;
		if (const auto m{ fence.match(trimmed) }; m.hasMatch() && (inList || !(line.startsWith("    ") || line.startsWith('\t'))))
		{
			inFence = true;
			fenceMark = m.captured(1);
			out << line;
			continue;
		}
		out << escapeOutsideInlineCode(line);
	}
	return out.join('\n');
}

// ------------------------------------------------------------------ ElidedLabel

ElidedLabel::ElidedLabel(const QString& text, QWidget* parent) : QLabel(text, parent)
{
	setSizePolicy(QSizePolicy::Ignored, QSizePolicy::Preferred);
}

QSize ElidedLabel::minimumSizeHint() const
{
	return { 0, QLabel::minimumSizeHint().height() };
}

void ElidedLabel::paintEvent(QPaintEvent*)
{
	QPainter p(this);
	QRect r{ contentsRect() };
	QString elided{ fontMetrics().elidedText(text(), Qt::ElideRight, r.width()) };
	p.setPen(palette().color(foregroundRole()));
	p.drawText(r, alignment() | Qt::AlignVCenter, elided);
}

// ------------------------------------------------------------------ ComposerEdit

ComposerEdit::ComposerEdit(const QString& hint, QWidget* parent)
	: QPlainTextEdit(parent), m_hint(hint)
{
	setPlaceholderText(hint);
	setFrameShape(QFrame::NoFrame);
	setFixedHeight(56);
	connect(this, &QPlainTextEdit::textChanged, this, [this]
		{
			UpdatePlaceholder(false);
			UpdateHeight();
		});
}

void ComposerEdit::SetHint(const QString& hint)
{
	m_hint = hint;
	UpdatePlaceholder(false);
}

void ComposerEdit::inputMethodEvent(QInputMethodEvent* e)
{
	QPlainTextEdit::inputMethodEvent(e);
	UpdatePlaceholder(!e->preeditString().isEmpty());
	UpdateHeight();
}

void ComposerEdit::focusInEvent(QFocusEvent* e)
{
	QPlainTextEdit::focusInEvent(e);
	UpdatePlaceholder(false);
}

void ComposerEdit::resizeEvent(QResizeEvent* e)
{
	QPlainTextEdit::resizeEvent(e);
	UpdateHeight();
}

void ComposerEdit::UpdatePlaceholder(bool composing)
{
	QString want{ composing || !document()->isEmpty() ? QString() : m_hint };
	if (placeholderText() != want) setPlaceholderText(want);
}

void ComposerEdit::UpdateHeight()
{
	int lines{ (int)document()->size().height() };
	int lineH{ fontMetrics().lineSpacing() };
	// Zoom: line height already follows the font; the padding and limits follow the zoom too.
	setProperty("zoomOwnHeight", true);
	int h{ std::clamp(lines * lineH + Theme::Px(22), Theme::Px(56), Theme::Px(180)) };
	if (height() != h) setFixedHeight(h);
}

// ------------------------------------------------------------------ Bubble

Bubble::Bubble(bool user, QWidget* parent) : QFrame(parent)
{
	setObjectName(user ? "userBubble" : "botBlock");
	auto* v{ new QVBoxLayout(this) };
	v->setContentsMargins(user ? 16 : 2, user ? 10 : 4, user ? 16 : 2, user ? 10 : 4);
	v->setSpacing(8);

	m_text = new QLabel;
	m_text->setObjectName(user ? "userText" : "botText");
	m_text->setWordWrap(true);
	m_text->setTextInteractionFlags(Qt::TextSelectableByMouse | Qt::LinksAccessibleByMouse);
	// M9: open only web links; a file:/// or other scheme in an AI answer must never run on click.
	m_text->setOpenExternalLinks(false);
	connect(m_text, &QLabel::linkActivated, this, [](const QString& link)
		{
			const QUrl url{ link };
			const QString scheme{ url.scheme().toLower() };
			if ((scheme == "http" || scheme == "https") && url.isValid()) QDesktopServices::openUrl(url);
		});
	m_text->setTextFormat(user ? Qt::PlainText : Qt::MarkdownText);
	v->addWidget(m_text);
	if (user) return;

	m_toggle = new QToolButton;
	m_toggle->setObjectName("reasonToggle");
	m_toggle->setText(I18n::T("▸  思考・動作ログ"));
	m_toggle->setCursor(Qt::PointingHandCursor);
	m_toggle->setVisible(false);

	m_thinking = new QPlainTextEdit;
	m_thinking->setObjectName("thinking");
	m_thinking->setReadOnly(true);
	m_thinking->setLineWrapMode(QPlainTextEdit::WidgetWidth);
	m_thinking->setMaximumHeight(320);
	m_thinking->setMinimumHeight(120);
	m_thinking->setVisible(false);

	connect(m_toggle, &QToolButton::clicked, m_toggle, [this]
		{
			bool show{ !m_thinking->isVisible() };
			if (show && m_thinkingDirty)
			{
				m_thinking->setPlainText(m_thinkingText);
				m_thinkingDirty = false;
			}
			m_thinking->setVisible(show);
			m_toggle->setText(QString(show ? I18n::T("▾  思考・動作ログ") : I18n::T("▸  思考・動作ログ")) + (m_thinkingRunning ? I18n::T("（実行中…）") : ""));
			if (show) m_thinking->verticalScrollBar()->setValue(m_thinking->verticalScrollBar()->maximum());
		});

	// ---- Native Search / Folder Results Table Card
	m_nasResCard = new QFrame;
	m_nasResCard->setObjectName("nasResultsCard");
	m_nasResCard->setVisible(false);
	auto* rv{ new QVBoxLayout(m_nasResCard) };
	rv->setContentsMargins(14, 10, 14, 12);
	rv->setSpacing(6);

	auto* resHdr{ new QHBoxLayout };
	m_nasResTitle = new QLabel;
	m_nasResTitle->setObjectName("nasCardTitle");
	m_nasResHint = new QLabel(I18n::T("チェックで選択 · ダブルクリックで開く"));
	m_nasResHint->setObjectName("nasCardHint");
	m_nasResHint->setWordWrap(true);   // on one line it would make the card wider than a chat with the preview open
	m_nasResHint->setAlignment(Qt::AlignRight | Qt::AlignVCenter);
	resHdr->addWidget(m_nasResTitle);
	resHdr->addWidget(m_nasResHint, 1);
	rv->addLayout(resHdr);

	// funnel card (only for run_pipeline results)
	m_funnelBox = new QWidget;
	m_funnelBox->setVisible(false);
	auto* fv{ new QVBoxLayout(m_funnelBox) };
	fv->setContentsMargins(0, 0, 0, 4);
	fv->setSpacing(4);
	m_funnelTable = MakeNasTable({ I18n::T("段階"), I18n::T("残り"), I18n::T("除外") });
	m_funnelTable->setColumnWidth(0, 300);
	m_funnelTable->setColumnWidth(1, 70);
	m_funnelTable->setColumnWidth(2, 70);
	fv->addWidget(m_funnelTable);
	auto* fh{ new QHBoxLayout };
	m_funnelChips = new QLabel;
	m_funnelChips->setObjectName("nasCardHint");
	m_funnelChips->setWordWrap(true);
	m_savePipeline = new QPushButton(I18n::T("💾 パイプラインとして保存"));
	m_savePipeline->setObjectName("secondaryButton");
	m_savePipeline->setCursor(Qt::PointingHandCursor);
	m_savePipeline->setToolTip(I18n::T("この実行の条件を名前を付けて保存します（次から一覧・メニューで選べます）"));
	connect(m_savePipeline, &QPushButton::clicked, this, [this] { if (onSavePipeline) onSavePipeline(); });
	m_planPipeline = new QPushButton(I18n::T("📦 出力計画を作成…"));
	m_planPipeline->setObjectName("secondaryButton");
	m_planPipeline->setCursor(Qt::PointingHandCursor);
	m_planPipeline->setToolTip(I18n::T("残ったファイルの一覧 CSV、または N 個のフォルダへのコピー / 移動の計画を作ります（実行は計画のボタンで）"));
	connect(m_planPipeline, &QPushButton::clicked, this, [this] { if (onPlanPipeline) onPlanPipeline(); });
	fh->addWidget(m_funnelChips, 1);
	m_funnelChips->setWordWrap(true);
	fv->addLayout(fh);
	auto* fb{ new QHBoxLayout };
	fb->setSpacing(6);
	fb->addWidget(m_planPipeline);
	fb->addWidget(m_savePipeline);
	fb->addStretch(1);
	fv->addLayout(fb);
	rv->addWidget(m_funnelBox);

	m_nasResTable = MakeNasTable({ "#", I18n::T("ファイル / フォルダ名"), I18n::T("種別"), I18n::T("作成日"), I18n::T("更新日"), I18n::T("場所（フォルダ）"), I18n::T("一致内容（スニペット）/ サイズ") });
	m_nasResTable->setSelectionMode(QAbstractItemView::ExtendedSelection);
	m_nasResTable->setContextMenuPolicy(Qt::CustomContextMenu);
	m_nasResTable->setColumnWidth(0, 72);   // checkbox + up to 4 digits (56 px cut off every row number from 10 up)
	m_nasResTable->setColumnWidth(1, 190);
	m_nasResTable->setColumnWidth(2, 52);
	m_nasResTable->setColumnWidth(3, 84);
	m_nasResTable->setColumnWidth(4, 84);
	m_nasResTable->setColumnWidth(5, 165);
	m_nasResTable->setColumnHidden(3, true); // Shown automatically when local results include 作成日 (created)
	connect(m_nasResTable, &QTableWidget::cellClicked, this, [this](int row, int)
		{
			if (row != m_otherSepRow || m_otherSepRow < 0) return;
			m_showOtherResults = !m_showOtherResults;
			ApplyOtherResultsVisibility();
			int shown{ 0 };
			for (int r{ 0 }; r < m_nasResTable->rowCount(); r++) if (!m_nasResTable->isRowHidden(r)) shown++;
			int headerH{ std::max(32, m_nasResTable->horizontalHeader()->height()) };
			m_nasResTable->setFixedHeight(headerH + std::clamp(shown, 1, 10) * Theme::Px(31) + 6);
		});
	connect(m_nasResTable, &QTableWidget::cellDoubleClicked, this, [this](int row, int col)
		{
			if (col == 0) return; // Don't open Explorer when double-clicking the checkbox cell
			if (auto* it{ m_nasResTable->item(row, 1) })
				OpenInExplorer(it->data(Qt::UserRole).toString(), this);
		});
	connect(m_nasResTable, &QTableWidget::itemChanged, this, [this](QTableWidgetItem* item)
		{
			if (m_resTableUpdating || !item || item->column() != 0) return;
			const QString path{ item->data(Qt::UserRole).toString() };
			if (path.isEmpty()) return;
			const QString key{ path.toLower() };
			if (item->checkState() == Qt::Checked)
			{
				if (!m_selectedResultSizes.contains(key)) m_selectedResultPaths.append(path);
				m_selectedResultSizes.insert(key, item->data(Qt::UserRole + 1).toLongLong());
			}
			else
			{
				m_selectedResultSizes.remove(key);
				for (int i{ (int)m_selectedResultPaths.size() - 1 }; i >= 0; i--)
					if (m_selectedResultPaths[i].compare(path, Qt::CaseInsensitive) == 0) m_selectedResultPaths.removeAt(i);
			}
			UpdateResultSelectionUi();
		});
	connect(m_nasResTable, &QTableWidget::customContextMenuRequested, this, [this](const QPoint& pos)
		{
			QList<int> rows;
			for (const QModelIndex& idx : m_nasResTable->selectionModel()->selectedRows()) rows << idx.row();
			const int hitRow{ m_nasResTable->rowAt(pos.y()) };
			if (rows.isEmpty() && hitRow >= 0) rows << hitRow;
			if (rows.isEmpty()) return;
			std::sort(rows.begin(), rows.end());

			QStringList highlightedPaths;
			bool anyUnchecked{ false }, anyChecked{ false };
			for (int r : rows)
			{
				auto* c0{ m_nasResTable->item(r, 0) };
				if (!c0) continue;
				const QString p{ c0->data(Qt::UserRole).toString() };
				if (!p.isEmpty()) highlightedPaths << p;
				if (c0->flags().testFlag(Qt::ItemIsUserCheckable))
				{
					if (c0->checkState() == Qt::Checked) anyChecked = true;
					else anyUnchecked = true;
				}
			}
			QMenu menu(this);
			if (hitRow >= 0)
			{
				if (auto* it1{ m_nasResTable->item(hitRow, 1) })
				{
					const QString p{ it1->data(Qt::UserRole).toString() };
					if (!p.isEmpty())
					{
						menu.addAction(I18n::T("プレビュー"), [this, p] { if (onPreview) onPreview(p, true); });
						menu.addAction(I18n::T("エクスプローラーで開く"), [this, p] { OpenInExplorer(p, this); });
					}
				}
			}
			if (anyUnchecked)
			{
				menu.addAction(rows.size() > 1 ? QString(I18n::T("選択中の %1 行をチェック")).arg(rows.size()) : I18n::T("この行をチェック"), [this, rows]
					{
						for (int r : rows)
							if (auto* c0{ m_nasResTable->item(r, 0) }; c0 && c0->flags().testFlag(Qt::ItemIsUserCheckable))
								c0->setCheckState(Qt::Checked);
					});
			}
			if (anyChecked)
			{
				menu.addAction(rows.size() > 1 ? QString(I18n::T("選択中の %1 行のチェックを外す")).arg(rows.size()) : I18n::T("チェックを外す"), [this, rows]
					{
						for (int r : rows)
							if (auto* c0{ m_nasResTable->item(r, 0) }; c0 && c0->flags().testFlag(Qt::ItemIsUserCheckable))
								c0->setCheckState(Qt::Unchecked);
					});
			}
			const QStringList actPaths{ !m_selectedResultPaths.isEmpty() ? m_selectedResultPaths : highlightedPaths };
			if (!actPaths.isEmpty() && onActSelectedResults)
			{
				menu.addSeparator();
				const int cnt{ (int)actPaths.size() };
				menu.addAction(QString(I18n::T("%1 件を計画どおり整理")).arg(cnt), [this, actPaths] { onActSelectedResults("plan_selected", actPaths); });
				menu.addAction(QString(I18n::T("%1 件を指定フォルダへ移動…")).arg(cnt), [this, actPaths] { onActSelectedResults("move", actPaths); });
				menu.addAction(QString(I18n::T("%1 件を指定フォルダへコピー…")).arg(cnt), [this, actPaths] { onActSelectedResults("copy", actPaths); });
				menu.addAction(QString(I18n::T("%1 件をごみ箱へ…")).arg(cnt), [this, actPaths] { onActSelectedResults("recycle", actPaths); });
			}
			if (!menu.isEmpty()) menu.exec(m_nasResTable->viewport()->mapToGlobal(pos));
		});
	rv->addWidget(m_nasResTable);
	auto show = [this](const QString& path, bool open) { if (onPreview) onPreview(path, open); };
	auto resPath = [](const QModelIndex& i) { return i.siblingAtColumn(1).data(Qt::UserRole).toString(); };
	PreviewPanel::Follow(m_nasResTable, resPath, show);
	// The chosen row, otherwise the first one with a file.
	auto previewButton = [this, show](QAbstractItemView* view, std::function<QString(const QModelIndex&)> pathOf)
		{
			auto* b{ new QPushButton(I18n::T("プレビュー")) };
			b->setObjectName("secondaryButton");
			b->setCursor(Qt::PointingHandCursor);
			b->setToolTip(I18n::T("選んだ行の中身を右側に表示します。開いている間は、選んだ行に合わせて変わります（スペースキーでも開けます）"));
			connect(b, &QPushButton::clicked, this, [view, pathOf, show]
				{
					QString path{ view->currentIndex().isValid() ? pathOf(view->currentIndex()) : QString() };
					for (QModelIndex i{ view->model()->index(0, 0) }; path.isEmpty() && i.isValid(); i = i.siblingAtRow(i.row() + 1))
					{
						path = pathOf(i);
						if (path.isEmpty() && view->model()->hasChildren(i)) path = pathOf(view->model()->index(0, 0, i));
					}
					show(path, true);
				});
			return b;
		};

	// Grouped duplicate view: each group = the original to keep (locked, no checkbox) + its copies (ticked).
	m_dupBox = new QWidget;
	m_dupBox->setVisible(false);
	{
		auto* dv{ new QVBoxLayout(m_dupBox) };
		dv->setContentsMargins(0, 0, 0, 0);
		dv->setSpacing(4);
		m_dupTree = new QTreeWidget;
		m_dupTree->setColumnCount(3);
		m_dupTree->setHeaderLabels({ I18n::T("重複グループ（✓ 残す原本 / チェックしたコピーをごみ箱へ）"), I18n::T("サイズ"), I18n::T("場所（フォルダ）") });
		m_dupTree->setColumnWidth(0, 360);
		m_dupTree->setColumnWidth(1, 80);
		m_dupTree->setUniformRowHeights(true);
		m_dupTree->setAlternatingRowColors(true);
		m_dupTree->setVerticalScrollMode(QAbstractItemView::ScrollPerPixel);
		m_dupTree->setFixedHeight(320);
		m_dupTree->setContextMenuPolicy(Qt::CustomContextMenu);
		m_dupTree->setToolTip(I18n::T("原本はチェックできません。右クリック →「これを残す」で原本を入れ替えられます。ダブルクリックでエクスプローラーに表示。"));
		connect(m_dupTree, &QTreeWidget::itemChanged, this, [this](QTreeWidgetItem*, int col)
			{
				if (col == 0 && !m_dupUpdating) UpdateDuplicateSelectionUi();
			});
		connect(m_dupTree, &QTreeWidget::itemDoubleClicked, this, [this](QTreeWidgetItem* it, int)
			{
				const QString p{ it->data(0, Qt::UserRole).toString() };
				if (!p.isEmpty()) OpenInExplorer(p, this);
			});
		connect(m_dupTree, &QTreeWidget::customContextMenuRequested, this, [this](const QPoint& pos)
			{
				QTreeWidgetItem* it{ m_dupTree->itemAt(pos) };
				if (!it || it->data(0, Qt::UserRole).toString().isEmpty()) return;
				QMenu menu(this);
				if (it->data(0, Qt::UserRole + 1).toString() == "copy")
					menu.addAction(I18n::T("これを残す（原本と入れ替え）"), [this, it] { SetDuplicateKeep(it); });
				menu.addAction(I18n::T("プレビュー"), [this, it] { if (onPreview) onPreview(it->data(0, Qt::UserRole).toString(), true); });
				menu.addAction(I18n::T("エクスプローラーで表示"), [this, it] { OpenInExplorer(it->data(0, Qt::UserRole).toString(), this); });
				menu.exec(m_dupTree->viewport()->mapToGlobal(pos));
			});
		dv->addWidget(m_dupTree);
		auto dupPath = [](const QModelIndex& i) { return i.siblingAtColumn(0).data(Qt::UserRole).toString(); };
		PreviewPanel::Follow(m_dupTree, dupPath, show);
		auto* bar{ new QHBoxLayout };
		bar->setSpacing(6);
		auto* allBtn{ new QPushButton(I18n::T("すべてのコピーを選択")) };
		allBtn->setObjectName("secondaryButton");
		allBtn->setCursor(Qt::PointingHandCursor);
		auto* noneBtn{ new QPushButton(I18n::T("選択解除")) };
		noneBtn->setObjectName("secondaryButton");
		noneBtn->setCursor(Qt::PointingHandCursor);
		auto setAll = [this](bool on)
			{
				m_dupUpdating = true;
				for (int g{ 0 }; g < m_dupTree->topLevelItemCount(); g++)
				{
					QTreeWidgetItem* grp{ m_dupTree->topLevelItem(g) };
					for (int c{ 0 }; c < grp->childCount(); c++)
						if (grp->child(c)->data(0, Qt::UserRole + 1).toString() == "copy")
							grp->child(c)->setCheckState(0, on ? Qt::Checked : Qt::Unchecked);
				}
				m_dupUpdating = false;
				UpdateDuplicateSelectionUi();
			};
		m_dupAllBtn = allBtn;
		connect(allBtn, &QPushButton::clicked, this, [setAll] { setAll(true); });
		connect(noneBtn, &QPushButton::clicked, this, [setAll] { setAll(false); });
		m_dupSelLabel = new QLabel;
		m_dupSelLabel->setObjectName("nasCardHint");
		m_dupRecycleBtn = new QPushButton(I18n::T("選択したコピーをごみ箱へ…"));
		m_dupRecycleBtn->setObjectName("accentButton");
		m_dupRecycleBtn->setCursor(Qt::PointingHandCursor);
		m_dupRecycleBtn->setToolTip(I18n::T("チェックしたコピーだけのごみ箱計画を作成します。実行前に各コピーが原本と同じ内容か SHA-256 で再確認し、元に戻せます。"));
		connect(m_dupRecycleBtn, &QPushButton::clicked, this, [this]
			{
				if (!onRecycleDuplicates) return;
				QStringList copies, keeps;
				for (int g{ 0 }; g < m_dupTree->topLevelItemCount(); g++)
				{
					QTreeWidgetItem* grp{ m_dupTree->topLevelItem(g) };
					QString keep;
					bool any{ false };
					for (int c{ 0 }; c < grp->childCount(); c++)
					{
						QTreeWidgetItem* it{ grp->child(c) };
						const QString role{ it->data(0, Qt::UserRole + 1).toString() };
						if (role == "keep") keep = it->data(0, Qt::UserRole).toString();
						else if (role == "copy" && it->checkState(0) == Qt::Checked) { copies << it->data(0, Qt::UserRole).toString(); any = true; }
					}
					if (any && !keep.isEmpty()) keeps << keep;
				}
				if (copies.isEmpty()) return;
				// Photos that only look alike have no original with the same content to compare with: a normal Recycle Bin plan.
				if (!m_dupSimilar) onRecycleDuplicates(copies, keeps);
				else if (onActSelectedResults) onActSelectedResults("recycle", copies);
			});
		bar->addWidget(allBtn);
		bar->addWidget(noneBtn);
		bar->addWidget(previewButton(m_dupTree, dupPath));
		bar->addStretch(1);
		dv->addWidget(m_dupSelLabel);   // a line of its own: beside the buttons the card gets wider than a chat with the preview open
		bar->addWidget(m_dupRecycleBtn);
		dv->addLayout(bar);
	}
	rv->addWidget(m_dupBox);

	// Inline selection action bar (direct Move / Copy / Recycle Bin for checked rows)
	m_nasSelBar = new QWidget;
	m_nasSelBar->setVisible(false);
	// Two rows (selection, then actions): one row needed ~1,000 px and pushed the whole answer wider than the chat column,
	// cutting the answer text off on the right and at the bottom.
	auto* selRows{ new QVBoxLayout(m_nasSelBar) };
	selRows->setContentsMargins(0, 2, 0, 0);
	selRows->setSpacing(6);
	auto* sh{ new QHBoxLayout };
	sh->setSpacing(6);
	auto* actRow{ new QHBoxLayout };
	actRow->setSpacing(6);
	selRows->addLayout(sh);
	selRows->addLayout(actRow);
	m_resSelectPage = new QPushButton(I18n::T("このページを全選択"));
	m_resSelectPage->setObjectName("secondaryButton");
	m_resSelectPage->setCursor(Qt::PointingHandCursor);
	connect(m_resSelectPage, &QPushButton::clicked, this, [this] { ToggleResultPageSelection(); });
	m_resClearSel = new QPushButton(I18n::T("選択解除"));
	m_resClearSel->setObjectName("secondaryButton");
	m_resClearSel->setCursor(Qt::PointingHandCursor);
	m_resClearSel->setVisible(false);
	connect(m_resClearSel, &QPushButton::clicked, this, [this] { ClearSelectedResults(); });
	m_resSelLabel = new QLabel;
	m_resSelLabel->setObjectName("nasCardHint");
	m_resPlanBtn = new QPushButton(I18n::T("計画どおり整理"));
	m_resPlanBtn->setObjectName("accentButton");
	m_resPlanBtn->setCursor(Qt::PointingHandCursor);
	m_resPlanBtn->setToolTip(I18n::T("チェックした項目だけを対象に、上の提案・整理プロファイルに沿って移動計画を作成します（確認後に実行）"));
	m_resPlanBtn->setEnabled(false);
	connect(m_resPlanBtn, &QPushButton::clicked, this, [this]
		{
			if (!m_selectedResultPaths.isEmpty() && onActSelectedResults)
				onActSelectedResults("plan_selected", m_selectedResultPaths);
		});
	m_resMoveBtn = new QPushButton(I18n::T("フォルダへ移動…"));
	m_resMoveBtn->setObjectName("secondaryButton");
	m_resMoveBtn->setCursor(Qt::PointingHandCursor);
	m_resMoveBtn->setToolTip(I18n::T("チェックした項目を1つの指定フォルダへ移動する計画を作成します（確認後に実行）"));
	m_resMoveBtn->setEnabled(false);
	connect(m_resMoveBtn, &QPushButton::clicked, this, [this]
		{
			if (!m_selectedResultPaths.isEmpty() && onActSelectedResults)
				onActSelectedResults("move", m_selectedResultPaths);
		});
	m_resCopyBtn = new QPushButton(I18n::T("フォルダへコピー…"));
	m_resCopyBtn->setObjectName("secondaryButton");
	m_resCopyBtn->setCursor(Qt::PointingHandCursor);
	m_resCopyBtn->setToolTip(I18n::T("チェックした項目を1つの指定フォルダへコピーする計画を作成します（確認後に実行）"));
	m_resCopyBtn->setEnabled(false);
	connect(m_resCopyBtn, &QPushButton::clicked, this, [this]
		{
			if (!m_selectedResultPaths.isEmpty() && onActSelectedResults)
				onActSelectedResults("copy", m_selectedResultPaths);
		});
	m_resRecycleBtn = new QPushButton(I18n::T("ごみ箱へ"));
	m_resRecycleBtn->setObjectName("dangerButton");
	m_resRecycleBtn->setCursor(Qt::PointingHandCursor);
	m_resRecycleBtn->setToolTip(I18n::T("チェックした項目を Windows ごみ箱へ移動する計画を作成します（完全削除はしません）"));
	m_resRecycleBtn->setEnabled(false);
	connect(m_resRecycleBtn, &QPushButton::clicked, this, [this]
		{
			if (!m_selectedResultPaths.isEmpty() && onActSelectedResults)
				onActSelectedResults("recycle", m_selectedResultPaths);
		});
	m_resNamesBtn = new QPushButton(I18n::T("名前を付ける…"));
	m_resNamesBtn->setObjectName("secondaryButton");
	m_resNamesBtn->setCursor(Qt::PointingHandCursor);
	m_resNamesBtn->setToolTip(I18n::T("チェックしたファイルの中身から、分かりやすい名前を提案します（確認後に変更）"));
	connect(m_resNamesBtn, &QPushButton::clicked, this, [this]
		{
			if (!m_selectedResultPaths.isEmpty() && onActSelectedResults) onActSelectedResults("names", m_selectedResultPaths);
		});
	sh->addWidget(m_resSelectPage);
	sh->addWidget(m_resClearSel);
	sh->addWidget(previewButton(m_nasResTable, resPath));
	sh->addWidget(m_resSelLabel, 1);
	m_resSelLabel->setWordWrap(true);
	m_resSelLabel->setMinimumWidth(0);
	actRow->addWidget(m_resPlanBtn);
	actRow->addWidget(m_resMoveBtn);
	actRow->addWidget(m_resCopyBtn);
	actRow->addWidget(m_resNamesBtn);
	actRow->addWidget(m_resRecycleBtn);
	actRow->addStretch(1);
	rv->addWidget(m_nasSelBar);

	// Pagination bar (shown when total_count > 1 page)
	m_nasPageBar = new QWidget;
	m_nasPageBar->setVisible(false);
	auto* ph{ new QHBoxLayout(m_nasPageBar) };
	ph->setContentsMargins(0, 2, 0, 0);
	ph->setSpacing(8);
	m_nasPrevPage = new QPushButton(I18n::T("◀ 前へ"));
	m_nasPrevPage->setObjectName("secondaryButton");
	m_nasPrevPage->setCursor(Qt::PointingHandCursor);
	connect(m_nasPrevPage, &QPushButton::clicked, this, [this]
		{
			if (m_nasCurrentPage > 1 && onPageChange) onPageChange(m_nasCurrentPage - 1);
		});
	m_nasPageLabel = new QLabel;
	m_nasPageLabel->setObjectName("nasCardHint");
	m_nasNextPage = new QPushButton(I18n::T("次へ ▶"));
	m_nasNextPage->setObjectName("secondaryButton");
	m_nasNextPage->setCursor(Qt::PointingHandCursor);
	connect(m_nasNextPage, &QPushButton::clicked, this, [this]
		{
			if (m_nasCurrentPage < m_nasPageCount && onPageChange) onPageChange(m_nasCurrentPage + 1);
		});
	m_nasCopyAll = new QPushButton(I18n::T("📁  検索結果をすべてコピー…"));
	m_nasCopyAll->setObjectName("accentButton");
	m_nasCopyAll->setCursor(Qt::PointingHandCursor);
	m_nasCopyAll->setToolTip(I18n::T("現在の検索・絞り込み条件に一致する全ファイルのコピー計画を作成します（確認後に実行）。"));
	connect(m_nasCopyAll, &QPushButton::clicked, this, [this] { if (onCopyAllResults) onCopyAllResults(); });
	ph->addWidget(m_nasPrevPage);
	ph->addWidget(m_nasPageLabel);
	ph->addWidget(m_nasNextPage);
	ph->addStretch(1);
	ph->addWidget(m_nasCopyAll);
	rv->addWidget(m_nasPageBar);

	// ---- Native Plan Approval & Undo Card (Table-based)
	m_nasCard = new QFrame;
	m_nasCard->setObjectName("nasCard");
	m_nasCard->setVisible(false);
	auto* nv{ new QVBoxLayout(m_nasCard) };
	nv->setContentsMargins(14, 12, 14, 12);
	nv->setSpacing(8);

	m_nasTitle = new QLabel;
	m_nasTitle->setObjectName("nasCardTitle");
	m_nasTitle->setWordWrap(true);
	nv->addWidget(m_nasTitle);

	m_nasWarn = new QLabel;
	m_nasWarn->setObjectName("nasCardWarn");
	m_nasWarn->setWordWrap(true);
	m_nasWarn->setVisible(false);
	nv->addWidget(m_nasWarn);

	m_nasPlanTable = MakeNasTable({ I18n::T("状態"), I18n::T("対象"), I18n::T("サイズ"), I18n::T("元フォルダ"), I18n::T("保存先 / 移動先"), I18n::T("備考") });
	m_nasPlanTable->setColumnWidth(0, 56);
	m_nasPlanTable->setColumnWidth(1, 170);
	m_nasPlanTable->setColumnWidth(2, 72);
	m_nasPlanTable->setColumnWidth(3, 165);
	m_nasPlanTable->setColumnWidth(4, 185);
	m_nasPlanTable->setToolTip(I18n::T("ダブルクリックでエクスプローラーに表示（元フォルダ列はコピー元、それ以外は保存先があれば保存先）"));
	connect(m_nasPlanTable, &QTableWidget::cellDoubleClicked, this, [this](int row, int col)
		{
			auto* it{ m_nasPlanTable->item(row, 1) };
			if (!it) return;
			const QString src{ it->data(Qt::UserRole).toString() };
			const QString dst{ it->data(Qt::UserRole + 1).toString() };
			// 元フォルダ column -> the source; otherwise the copied/moved result if it already exists on disk
			// (after 実行), falling back to the source (before 実行, or for a move that was undone).
			QString target;
			if (col == 3 && !src.isEmpty()) target = src;
			else if (!dst.isEmpty() && QFileInfo::exists(QDir::toNativeSeparators(dst))) target = dst;
			else target = src.isEmpty() ? dst : src;
			OpenInExplorer(target, this);
		});
	nv->addWidget(m_nasPlanTable);

	m_nasPlanTree = new QTreeWidget;
	m_nasPlanTree->setColumnCount(5);
	m_nasPlanTree->setHeaderLabels({ I18n::T("対象（チェックした項目だけ実行）"), I18n::T("サイズ"), I18n::T("元フォルダ"), I18n::T("移動先 / 保存先"), I18n::T("備考") });
	m_nasPlanTree->setColumnWidth(0, 260);
	m_nasPlanTree->setColumnWidth(1, 80);
	m_nasPlanTree->setColumnWidth(2, 170);
	m_nasPlanTree->setColumnWidth(3, 190);
	m_nasPlanTree->setUniformRowHeights(true);
	m_nasPlanTree->setAlternatingRowColors(true);
	m_nasPlanTree->setAnimated(true);
	m_nasPlanTree->setVerticalScrollMode(QAbstractItemView::ScrollPerPixel);
	m_nasPlanTree->setHorizontalScrollMode(QAbstractItemView::ScrollPerPixel);
	m_nasPlanTree->setFixedHeight(270);
	m_nasPlanTree->setVisible(false);
	m_nasPlanTree->setToolTip(I18n::T("チェックを外した項目は実行しません。ダブルクリックでエクスプローラーに表示。"));
	connect(m_nasPlanTree, &QTreeWidget::itemChanged, this, [this](QTreeWidgetItem*, int col)
		{
			if (col == 0 && !m_treeUpdating) UpdateExecButton();
		});
	connect(m_nasPlanTree, &QTreeWidget::itemDoubleClicked, this, [this](QTreeWidgetItem* it, int col)
		{
			const QString src{ it->data(0, Qt::UserRole + 1).toString() };
			const QString dst{ it->data(0, Qt::UserRole + 2).toString() };
			if (src.isEmpty() && dst.isEmpty()) return;
			QString target;
			if (col == 2 && !src.isEmpty()) target = src;
			else if (!dst.isEmpty() && QFileInfo::exists(QDir::toNativeSeparators(dst))) target = dst;
			else target = src.isEmpty() ? dst : src;
			OpenInExplorer(target, this);
		});
	nv->addWidget(m_nasPlanTree);
	// The plan: the file where it is now (after "Execute": at its new place).
	auto planPath = [](int column, int role)
		{
			return [column, role](const QModelIndex& i)
				{
					const QModelIndex at{ i.siblingAtColumn(column) };
					const QString src{ at.data(role).toString() }, dst{ at.data(role + 1).toString() };
					return src.isEmpty() || (!dst.isEmpty() && !QFileInfo::exists(src) && QFileInfo::exists(dst)) ? dst : src;
				};
		};
	PreviewPanel::Follow(m_nasPlanTable, planPath(1, Qt::UserRole), show);
	PreviewPanel::Follow(m_nasPlanTree, planPath(0, Qt::UserRole + 1), show);
	for (QAbstractItemView* view : { (QAbstractItemView*)m_nasPlanTable, (QAbstractItemView*)m_nasPlanTree })
	{
		view->setContextMenuPolicy(Qt::CustomContextMenu);
		connect(view, &QWidget::customContextMenuRequested, this, [this, view, show, planPath](const QPoint& pos)
			{
				const QString path{ (view == m_nasPlanTree ? planPath(0, Qt::UserRole + 1) : planPath(1, Qt::UserRole))(view->indexAt(pos)) };
				if (path.isEmpty()) return;
				QMenu menu(this);
				menu.addAction(I18n::T("プレビュー"), [show, path] { show(path, true); });
				menu.addAction(I18n::T("エクスプローラーで開く"), [this, path] { OpenInExplorer(path, this); });
				menu.exec(view->viewport()->mapToGlobal(pos));
			});
	}

	m_nasProgress = new QProgressBar;
	m_nasProgress->setObjectName("nasProgress");
	m_nasProgress->setTextVisible(false);
	m_nasProgress->setFixedHeight(10);
	m_nasProgress->setRange(0, 1000);
	m_nasProgress->setValue(0);
	m_nasProgress->setVisible(false);
	nv->addWidget(m_nasProgress);

	m_nasProgressText = new ElidedLabel;
	m_nasProgressText->setObjectName("nasProgressText");
	m_nasProgressText->setVisible(false);
	nv->addWidget(m_nasProgressText);

	m_nasState = new QLabel;
	m_nasState->setObjectName("nasCardState");
	m_nasState->setWordWrap(true);
	m_nasState->setVisible(false);
	nv->addWidget(m_nasState);

	auto* nasBtns{ new QHBoxLayout };
	nasBtns->setSpacing(8);
	m_nasExec = new QPushButton(I18n::T("✓  実行する"));
	m_nasExec->setObjectName("primaryButton");
	m_nasExec->setCursor(Qt::PointingHandCursor);
	connect(m_nasExec, &QPushButton::clicked, this, [this] { if (onExecutePlan) onExecutePlan(); });

	m_nasCancel = new QPushButton(I18n::T("キャンセル"));
	m_nasCancel->setObjectName("secondaryButton");
	m_nasCancel->setCursor(Qt::PointingHandCursor);
	connect(m_nasCancel, &QPushButton::clicked, this, [this] { if (onCancelPlan) onCancelPlan(); });

	m_nasStop = new QPushButton(I18n::T("■  中止"));
	m_nasStop->setObjectName("dangerButton");
	m_nasStop->setCursor(Qt::PointingHandCursor);
	m_nasStop->setVisible(false);
	m_nasStop->setToolTip(I18n::T("実行中のコピー・移動を途中で中止します（すでにコピー済みのファイルは「元に戻す」で取り消せます）。"));
	connect(m_nasStop, &QPushButton::clicked, this, [this]
		{
			m_nasStop->setEnabled(false);
			m_nasStop->setText(I18n::T("中止しています…"));
			if (onStopOp) onStopOp();
		});

	m_nasUndo = new QPushButton(I18n::T("↶  元に戻す"));
	m_nasUndo->setObjectName("accentButton");
	m_nasUndo->setCursor(Qt::PointingHandCursor);
	m_nasUndo->setVisible(false);
	connect(m_nasUndo, &QPushButton::clicked, this, [this] { if (onUndoOp) onUndoOp(); });

	m_nasRefs = new QPushButton(I18n::T("🔗  参照を更新"));
	m_nasRefs->setCursor(Qt::PointingHandCursor);
	m_nasRefs->setVisible(false);
	m_nasRefs->setToolTip(I18n::T("移動前のパスを参照しているファイル・ショートカット・設定を新しいパスに書き換えます。\n"
		"書き換え前にバックアップを取り、「元に戻す」で移動と一緒に元に戻ります。"));
	connect(m_nasRefs, &QPushButton::clicked, this, [this] { if (onUpdateRefs) onUpdateRefs(); });

	m_nasSweep = new QPushButton(I18n::T("🗑  空になったフォルダを整理…"));
	m_nasSweep->setCursor(Qt::PointingHandCursor);
	m_nasSweep->setVisible(false);
	m_nasSweep->setToolTip(I18n::T("この移動で空になった元のフォルダを、ごみ箱へ移す計画を作ります（確認してから実行）。"));
	connect(m_nasSweep, &QPushButton::clicked, this, [this] { if (onSweepEmpty) onSweepEmpty(); });

	m_nasSaveRule = new QPushButton(I18n::T("📌  ルールとして保存…"));
	m_nasSaveRule->setCursor(Qt::PointingHandCursor);
	m_nasSaveRule->setVisible(false);
	m_nasSaveRule->setToolTip(I18n::T("この整理を「ルール」として保存し、次からはヘッダーの「⚙ ルール」からワンクリックで計画を作れるようにします。"));
	connect(m_nasSaveRule, &QPushButton::clicked, this, [this] { if (onSaveRule) onSaveRule(); });

	nasBtns->addWidget(m_nasExec);
	nasBtns->addWidget(m_nasCancel);
	nasBtns->addWidget(m_nasStop);
	nasBtns->addWidget(m_nasRefs);
	nasBtns->addWidget(m_nasSweep);
	nasBtns->addWidget(m_nasSaveRule);
	nasBtns->addWidget(m_nasUndo);
	nasBtns->addStretch(1);
	nv->addLayout(nasBtns);

	// ---- Standard RAG / Chat buttons
	m_retry = new QPushButton(I18n::T("↻  再試行"));
	m_retry->setObjectName("accentButton");
	m_retry->setCursor(Qt::PointingHandCursor);
	m_retry->setVisible(false);
	m_retry->setToolTip(I18n::T("現在選択中のモデルで同じ質問をやり直します。"));
	connect(m_retry, &QPushButton::clicked, m_retry, [this] { if (onRetry) onRetry(); });

	m_copy = new QPushButton(I18n::T("⧉  コピー"));
	m_copy->setObjectName("secondaryButton");
	m_copy->setCursor(Qt::PointingHandCursor);
	m_copy->setVisible(false);
	m_copy->setToolTip(I18n::T("回答をクリップボードにコピー（Markdown）"));
	connect(m_copy, &QPushButton::clicked, m_copy, [this]
		{
			QGuiApplication::clipboard()->setText(m_copyText);
			m_copy->setText(I18n::T("✓  コピーしました"));
			QTimer::singleShot(1500, m_copy, [this] { m_copy->setText(I18n::T("⧉  コピー")); });
		});

	m_sources = new QLabel;
	m_sources->setObjectName("sources");
	m_sources->setWordWrap(true);
	m_sources->setTextInteractionFlags(Qt::TextSelectableByMouse);

	m_status = new QLabel;
	m_status->setObjectName("status");
	m_status->setWordWrap(true);

	v->insertWidget(0, m_toggle, 0, Qt::AlignLeft);
	v->insertWidget(1, m_thinking);
	v->addWidget(m_nasResCard);
	v->addWidget(m_nasCard);

	auto* buttons{ new QHBoxLayout };
	buttons->setSpacing(8);
	buttons->addWidget(m_retry);
	buttons->addWidget(m_copy);
	buttons->addStretch(1);
	v->addLayout(buttons);
	v->addWidget(m_sources);
	v->addWidget(m_status);

	// Answer buttons at the END of the answer (below any results), with the question repeated above them, so they
	// are where the eye ends up and never hidden above a long results table.
	m_choiceBox = new QWidget;
	m_choiceBox->setVisible(false);
	v->addWidget(m_choiceBox);
}

void Bubble::SetChoices(const QStringList& choices, const QString& question)
{
	if (!m_choiceBox || (choices == m_choicesShown && m_choiceBox->property("question").toString() == question)) return;
	m_choicesShown = choices;
	m_choiceBox->setProperty("question", question);
	delete m_choiceBox->layout();
	for (QWidget* w : m_choiceBox->findChildren<QWidget*>(QString(), Qt::FindDirectChildrenOnly)) w->deleteLater();
	m_choiceBox->setVisible(!choices.isEmpty());
	if (choices.isEmpty()) return;
	auto* lay{ new QVBoxLayout(m_choiceBox) };
	lay->setContentsMargins(0, 6, 0, 4);
	lay->setSpacing(6);
	if (!question.isEmpty())
	{
		auto* q{ new QLabel(question) };
		q->setObjectName("choiceQuestion");
		q->setWordWrap(true);
		lay->addWidget(q);
	}
	for (const QString& c : choices)
	{
		const QString label{ c == "@browse" ? QString(I18n::T("別のフォルダを選ぶ…"))
			: c == "@type" ? QString(I18n::T("自分で名前を入力する"))
			: c };
		auto* b{ new QPushButton(I18n::Label(label)) };
		b->setObjectName("choiceButton");
		b->setCursor(Qt::PointingHandCursor);
		b->setMaximumWidth(Theme::Px(560));
		lay->addWidget(b, 0, Qt::AlignLeft);
		connect(b, &QPushButton::clicked, this, [this, c, b]
			{
				// "Choose another folder" / "Type my own name" keep the buttons usable (the user may cancel).
				if (c != "@browse" && c != "@type")
				{
					for (QPushButton* o : m_choiceBox->findChildren<QPushButton*>()) o->setEnabled(false);
					b->setProperty("chosen", true);
					b->style()->unpolish(b);
					b->style()->polish(b);
				}
				if (onChoice) onChoice(c);
			});
	}
}

void Bubble::SetCopyText(const QString& text)
{
	m_copyText = text;
	if (m_copy) m_copy->setVisible(!text.trimmed().isEmpty());
}

void Bubble::SetRetry(bool show)
{
	if (m_retry) m_retry->setVisible(show);
}

void Bubble::ClearSelectedResults()
{
	m_selectedResultPaths.clear();
	m_selectedResultSizes.clear();
	if (m_nasResTable)
	{
		m_resTableUpdating = true;
		for (int r{ 0 }; r < m_nasResTable->rowCount(); r++)
		{
			if (auto* c0{ m_nasResTable->item(r, 0) }; c0 && c0->flags().testFlag(Qt::ItemIsUserCheckable))
				c0->setCheckState(Qt::Unchecked);
		}
		m_resTableUpdating = false;
	}
	UpdateResultSelectionUi();
}

void Bubble::ToggleResultPageSelection()
{
	if (!m_nasResTable || m_nasResTable->rowCount() == 0) return;
	bool allChecked{ true };
	int checkable{ 0 };
	for (int r{ 0 }; r < m_nasResTable->rowCount(); r++)
	{
		auto* c0{ m_nasResTable->item(r, 0) };
		if (!c0 || !c0->flags().testFlag(Qt::ItemIsUserCheckable) || m_nasResTable->isRowHidden(r)) continue;
		checkable++;
		if (c0->checkState() != Qt::Checked) { allChecked = false; break; }
	}
	if (checkable == 0) return;
	const Qt::CheckState target{ allChecked ? Qt::Unchecked : Qt::Checked };
	m_resTableUpdating = true;
	for (int r{ 0 }; r < m_nasResTable->rowCount(); r++)
	{
		auto* c0{ m_nasResTable->item(r, 0) };
		if (!c0 || !c0->flags().testFlag(Qt::ItemIsUserCheckable) || m_nasResTable->isRowHidden(r)) continue;
		c0->setCheckState(target);
		const QString path{ c0->data(Qt::UserRole).toString() };
		if (path.isEmpty()) continue;
		const QString key{ path.toLower() };
		if (target == Qt::Checked)
		{
			if (!m_selectedResultSizes.contains(key)) m_selectedResultPaths.append(path);
			m_selectedResultSizes.insert(key, c0->data(Qt::UserRole + 1).toLongLong());
		}
		else
		{
			m_selectedResultSizes.remove(key);
			for (int i{ (int)m_selectedResultPaths.size() - 1 }; i >= 0; i--)
				if (m_selectedResultPaths[i].compare(path, Qt::CaseInsensitive) == 0) m_selectedResultPaths.removeAt(i);
		}
	}
	m_resTableUpdating = false;
	UpdateResultSelectionUi();
}

void Bubble::UpdateResultSelectionUi()
{
	if (!m_nasSelBar) return;
	const int n{ (int)m_selectedResultPaths.size() };
	qint64 totalBytes{ 0 };
	for (auto it{ m_selectedResultSizes.constBegin() }; it != m_selectedResultSizes.constEnd(); ++it)
		if (it.value() > 0) totalBytes += it.value();

	bool allPageChecked{ false };
	if (m_nasResTable && m_nasResTable->rowCount() > 0)
	{
		int checkable{ 0 };
		allPageChecked = true;
		for (int r{ 0 }; r < m_nasResTable->rowCount(); r++)
		{
			auto* c0{ m_nasResTable->item(r, 0) };
			if (!c0 || !c0->flags().testFlag(Qt::ItemIsUserCheckable) || m_nasResTable->isRowHidden(r)) continue;
			checkable++;
			if (c0->checkState() != Qt::Checked) { allPageChecked = false; break; }
		}
		if (checkable == 0) allPageChecked = false;
	}
	if (m_resSelectPage)
		m_resSelectPage->setText(allPageChecked ? I18n::T("このページを解除") : I18n::T("このページを全選択"));
	if (m_resClearSel) m_resClearSel->setVisible(n > 0);
	if (m_resSelLabel)
	{
		if (n == 0)
		{
			m_resSelLabel->setStyleSheet({});
			m_resSelLabel->setText(I18n::T("チェックを入れて移動・コピー・ごみ箱へ"));
		}
		else
		{
			m_resSelLabel->setStyleSheet("color: #93b4f5; font-weight: 600;");
			m_resSelLabel->setText(totalBytes > 0
				? QString(I18n::T("%1 件選択中（%2）")).arg(n).arg(FormatBytesJp(totalBytes))
				: QString(I18n::T("%1 件選択中")).arg(n));
		}
	}
	for (QPushButton* b : { m_resPlanBtn, m_resMoveBtn, m_resCopyBtn, m_resNamesBtn, m_resRecycleBtn })
		if (b) { b->setVisible(true); b->setEnabled(n > 0); }
}

void Bubble::SetNasResults(const QJsonObject& results)
{
	if (!m_nasResCard || !m_nasResTable) return;
	// Grouped duplicate view replaces the flat table for find_duplicates results.
	{
		const QJsonArray dupGroups{ results.value("dup_groups").toArray() };
		const bool dupView{ !dupGroups.isEmpty() };
		if (m_dupBox) m_dupBox->setVisible(dupView);
		if (dupView)
		{
			m_nasResCard->setVisible(true);
			if (m_funnelBox) m_funnelBox->setVisible(false);
			m_nasResTable->setVisible(false);
			if (m_nasSelBar) m_nasSelBar->setVisible(false);
			if (m_nasPageBar) m_nasPageBar->setVisible(false);
			m_nasResTitle->setText("🔁 " + results.value("title").toString());
			// Rebuild only when the result changed (re-renders must not undo the user's ticks or swaps).
			const QString sig{ results.value("dup_sig").toString() };
			if (m_dupTree->property("dupSig").toString() != sig || m_dupTree->topLevelItemCount() == 0)
			{
				m_dupTree->setProperty("dupSig", sig);
				m_dupSimilar = results.value("dup_similar").toBool();
				m_dupTree->headerItem()->setText(0, m_dupSimilar ? I18n::T("似ている写真（✓ 残す / チェックした写真をごみ箱へ）") : I18n::T("重複グループ（✓ 残す原本 / チェックしたコピーをごみ箱へ）"));
				m_dupAllBtn->setVisible(!m_dupSimilar);   // each photo is the user's choice
				if (m_dupSimilar)
				{
					m_dupRecycleBtn->setText(I18n::T("選択した写真をごみ箱へ…"));
					m_dupRecycleBtn->setToolTip(I18n::T("チェックした写真だけのごみ箱計画を作成します。写真は同じ内容ではないので、先に見比べてください。元に戻すこともできます。"));
				}
				BuildDuplicateTree(dupGroups);
			}
			else UpdateDuplicateSelectionUi();
			return;
		}
	}
	const QJsonArray items{ results.value("items").toArray() };
	const QJsonArray funnel{ results.value("funnel").toArray() };
	if (items.isEmpty() && funnel.isEmpty())
	{
		m_selectedResultPaths.clear();
		m_selectedResultSizes.clear();
		m_nasResCard->setVisible(false);
		return;
	}

	m_nasResCard->setVisible(true);
	// the funnel of a run_pipeline result (shown even when 0 items survive so the user sees which stage dropped them)
	m_funnelBox->setVisible(!funnel.isEmpty());
	if (!funnel.isEmpty())
	{
		m_funnelTable->setRowCount((int)funnel.size());
		for (int r{ 0 }; r < funnel.size(); r++)
		{
			const QJsonObject f{ funnel[r].toObject() };
			auto cell = [](const QString& s, bool right) { auto* it{ new QTableWidgetItem(s) }; if (right) it->setTextAlignment(Qt::AlignRight | Qt::AlignVCenter); return it; };
			m_funnelTable->setItem(r, 0, cell(f.value("label").toString(f.value("stage").toString()), false));
			m_funnelTable->setItem(r, 1, cell(QString::number(f.value("remaining").toInteger()), true));
			const qint64 removed{ f.value("removed").toInteger() };
			m_funnelTable->setItem(r, 2, cell(removed > 0 ? "−" + QString::number(removed) : QString(), true));
		}
		const int rowH{ m_funnelTable->verticalHeader()->defaultSectionSize() };
		m_funnelTable->setProperty("zoomOwnHeight", true);
		m_funnelTable->setFixedHeight(std::min(Theme::Px(240), m_funnelTable->horizontalHeader()->height() + rowH * (int)funnel.size() + 4));
		QStringList chips;
		auto chip = [&](const char* key, const char* fmt) { const qint64 n{ results.value(key).toInteger() }; if (n > 0) chips << QString(I18n::T(fmt)).arg(n); };
		chip("dedup_skipped", "🔁 重複除外: %1 件");
		chip("skipped_private", "🔒 非公開スキップ: %1 件");
		chip("skipped_cloud_only", "☁ クラウド専用スキップ: %1 件");
		chip("no_text_layer", "📄 テキストなし: %1 件");
		chip("read_errors", "⚠ 読めなかったファイル: %1 件");
		chip("unreadable_folders", "⚠ 開けなかったフォルダ: %1 件");
		if (results.value("candidates_truncated").toBool()) chips << I18n::T("✂ 対象が多いため先頭 50,000 件まで");
		m_funnelChips->setText(chips.join("　"));
		m_savePipeline->setVisible(!results.value("run_id").toString().isEmpty());
		m_planPipeline->setVisible(!results.value("run_id").toString().isEmpty() && results.value("total_count").toInt() > 0);
	}
	const QString title{ results.value("title").toString(I18n::T("検索結果")) };
	const int ms{ results.value("elapsed_ms").toInt(-1) };
	if (items.isEmpty())
	{
		QString hdr{ QString(I18n::T("🔍 %1（0 件")).arg(title) };
		if (ms >= 0) hdr += QString(I18n::T("・%1 ms")).arg(ms);
		hdr += I18n::Pick("）", ")");
		m_nasResTitle->setText(hdr);
		m_nasResTable->setRowCount(0);
		m_nasResTable->setVisible(false);
		if (m_nasSelBar) m_nasSelBar->setVisible(false);
		m_nasPageBar->setVisible(false);
		return;
	}
	m_nasResTable->setVisible(true);
	const int total{ results.value("total_count").toInt((int)items.size()) };
	const int page{ std::max(1, results.value("page").toInt(1)) };
	const int pageSize{ std::max(1, results.value("page_size").toInt((int)items.size())) };
	const int pageCount{ std::max(1, results.value("page_count").toInt((total + pageSize - 1) / pageSize)) };
	const int offset{ (page - 1) * pageSize };
	const int numBase{ ResultRowOffset(results) };   // the "#" column; the header counts matches (offset)
	const bool loading{ results.value("loading").toBool(false) };

	m_nasCurrentPage = page;
	m_nasPageCount = pageCount;

	int startNum{ offset + 1 };
	int endNum{ offset + (int)items.size() };
	QStringList filterTags;
	const QJsonObject qArgs{ results.value("query_args").toObject() };
	const QString fFrom{ qArgs.value("from_date").toString().trimmed() };
	const QString fTo{ qArgs.value("to_date").toString().trimmed() };
	if (!fFrom.isEmpty() || !fTo.isEmpty())
		filterTags << QString(I18n::T("期間: %1〜%2")).arg(fFrom.isEmpty() ? "" : fFrom, fTo.isEmpty() ? "" : fTo);
	QStringList typeTags;
	for (const QJsonValue& tv : qArgs.value("types").toArray())
		if (!tv.toString().trimmed().isEmpty()) typeTags << tv.toString().trimmed().toUpper();
	if (!typeTags.isEmpty()) filterTags << I18n::T("種別: ") + typeTags.join("/");
	const QString fName{ qArgs.value("name_contains").toString().trimmed() };
	if (!fName.isEmpty()) filterTags << I18n::T("ファイル名: ") + fName;
	const QString fPrefix{ qArgs.value("folder_prefix").toString().trimmed() };
	if (!fPrefix.isEmpty()) filterTags << I18n::T("フォルダ絞り込み");

	QString hdr{ QString(I18n::T("🔍 %1（%2〜%3件 / 全 %4件")).arg(title).arg(startNum).arg(endNum).arg(total) };
	if (!filterTags.isEmpty()) hdr += I18n::T("・") + filterTags.join(I18n::T("・"));
	if (ms >= 0) hdr += QString(I18n::T("・%1 ms")).arg(ms);
	hdr += I18n::Pick("）", ")");   // M12: an English header opened with "("
	m_nasResTitle->setText(hdr);

	const QString qToolEarly{ results.value("query_tool").toString() };
	bool hasCreatedCol{ qToolEarly == "search_local" };
	if (!hasCreatedCol)
	{
		for (const QJsonValue& iv : items)
			if (!iv.toObject().value("created").toString().isEmpty()) { hasCreatedCol = true; break; }
	}
	m_nasResTable->setColumnHidden(3, !hasCreatedCol);

	// Best-matches view: rows the AI named ([[rows: …]]) first, then a separator, then the rest (folded).
	QVector<int> order;
	QSet<int> bestSet;
	for (const QJsonValue& bv : results.value("best_rows").toArray())
	{
		const int idx{ bv.toInt() - numBase - 1 };
		if (idx >= 0 && idx < items.size() && !bestSet.contains(idx)) { order << idx; bestSet.insert(idx); }
	}
	const bool bestView{ !bestSet.isEmpty() && bestSet.size() < items.size() };
	if (!bestView) { order.clear(); bestSet.clear(); }
	for (int i{ 0 }; i < items.size(); i++) if (!bestSet.contains(i)) order << i;
	m_otherSepRow = bestView ? int(bestSet.size()) : -1;

	m_resTableUpdating = true;
	m_nasResTable->clearSpans();
	m_nasResTable->setRowCount((int)items.size() + (bestView ? 1 : 0));
	if (bestView)
	{
		auto* sep{ new QTableWidgetItem };
		sep->setFlags(Qt::ItemIsEnabled);
		sep->setData(Qt::UserRole + 5, "other_sep");
		QFont f{ sep->font() }; f.setBold(true); sep->setFont(f);
		sep->setForeground(QColor("#93b4f5"));
		m_nasResTable->setItem(m_otherSepRow, 0, sep);
		m_nasResTable->setSpan(m_otherSepRow, 0, 1, m_nasResTable->columnCount());
	}
	for (int row{ 0 }, k{ 0 }; row < m_nasResTable->rowCount(); row++)
	{
		if (row == m_otherSepRow) continue;
		const int r{ order[k++] };
		QJsonObject it{ items[r].toObject() };
		QString name{ it.value("name").toString() };
		QString path{ it.value("path").toString() };
		bool isFolder{ it.value("is_folder").toBool() };
		qint64 szBytes{ it.value("size_bytes").toInteger() };
		QString type{ isFolder ? QString(I18n::T("フォルダ")) : it.value("type").toString().toUpper() };
		if (type.isEmpty()) type = QFileInfo(name).suffix().toUpper();
		QString mod{ it.value("modified").toString().left(10) };
		QString cre{ it.value("created").toString().left(10) };
		QString dateTip{ cre.isEmpty() ? it.value("modified").toString()
			: QString(I18n::T("更新: %1\n作成: %2")).arg(it.value("modified").toString(), it.value("created").toString()) };
		QString folder{ isFolder ? path : ParentFolderOf(path) };
		// The tags around file text are for the AI (Prompts.h); people see only the text.
		QString detail{ it.value("snippet").toString().remove("<untrusted_file_content>").remove("</untrusted_file_content>").simplified() };
		if (detail.isEmpty() && !it.value("project_type").toString().isEmpty())
			detail = I18n::T("プロジェクト: ") + it.value("project_type").toString().toUpper();
		if (detail.isEmpty() && it.contains("size_bytes") && !isFolder)
			detail = FormatBytesJp(szBytes);
		if (it.value("is_cloud_only").toBool())
			detail = (detail.isEmpty() ? QString() : detail + " · ") + I18n::T("☁ クラウド");

		auto makeCell = [&](const QString& text, const QString& tip = QString(), Qt::Alignment align = Qt::AlignVCenter | Qt::AlignLeft)
			{
				auto* cell{ new QTableWidgetItem(text) };
				cell->setTextAlignment(align);
				if (!tip.isEmpty()) cell->setToolTip(tip);
				return cell;
			};

		auto* idxCell{ makeCell(QString::number(numBase + r + 1), {}, Qt::AlignVCenter | Qt::AlignLeft) };
		idxCell->setForeground(QColor("#7d8ba1"));
		idxCell->setData(Qt::UserRole, path);
		idxCell->setData(Qt::UserRole + 1, static_cast<qlonglong>(szBytes));
		if (!path.isEmpty())
		{
			idxCell->setFlags(idxCell->flags() | Qt::ItemIsUserCheckable);
			const bool isChecked{ m_selectedResultSizes.contains(path.toLower()) };
			idxCell->setCheckState(isChecked ? Qt::Checked : Qt::Unchecked);
		}
		auto* nameCell{ makeCell(bestSet.contains(r) ? "★ " + name : name, path) };
		nameCell->setData(Qt::UserRole, path);
		if (isFolder) nameCell->setForeground(QColor("#93b4f5"));
		if (bestSet.contains(r)) { QFont bf{ nameCell->font() }; bf.setBold(true); nameCell->setFont(bf); }

		m_nasResTable->setItem(row, 0, idxCell);
		m_nasResTable->setItem(row, 1, nameCell);
		m_nasResTable->setItem(row, 2, makeCell(type, {}, Qt::AlignCenter));
		m_nasResTable->setItem(row, 3, makeCell(cre.isEmpty() ? "—" : cre, it.value("created").toString(), Qt::AlignCenter));
		m_nasResTable->setItem(row, 4, makeCell(mod, dateTip, Qt::AlignCenter));
		m_nasResTable->setItem(row, 5, makeCell(folder, path));
		m_nasResTable->setItem(row, 6, makeCell(detail, detail));
	}
	m_resTableUpdating = false;
	ApplyOtherResultsVisibility();
	if (m_nasSelBar) m_nasSelBar->setVisible(true);
	UpdateResultSelectionUi();

	int headerH{ m_nasResTable->horizontalHeader()->height() };
	if (headerH < 30) headerH = 32;
	int shownRows{ 0 };
	for (int row{ 0 }; row < m_nasResTable->rowCount(); row++) if (!m_nasResTable->isRowHidden(row)) shownRows++;
	int visibleRows{ std::clamp(shownRows, 1, 10) };
	m_nasResTable->setProperty("zoomOwnHeight", true);
	m_nasResTable->setFixedHeight(headerH + visibleRows * Theme::Px(31) + 6);

	const QString qTool{ results.value("query_tool").toString() };
	bool canPaginate{ qTool == "search_local" && pageCount > 1 };
	bool canCopyAll{ qTool == "search_local" && total > 0 && !qArgs.value("folders").toBool(false) };
	m_nasPageBar->setVisible(canPaginate || canCopyAll);
	m_nasPrevPage->setVisible(canPaginate);
	m_nasPageLabel->setVisible(canPaginate);
	m_nasNextPage->setVisible(canPaginate);
	if (canPaginate)
	{
		m_nasPrevPage->setEnabled(!loading && page > 1);
		m_nasNextPage->setEnabled(!loading && page < pageCount);
		m_nasPageLabel->setText(loading
			? QString(I18n::T("読み込み中… (ページ %1 / %2)")).arg(page).arg(pageCount)
			: QString(I18n::T("ページ %1 / %2（全 %3 件）")).arg(page).arg(pageCount).arg(total));
	}
	m_nasCopyAll->setVisible(canCopyAll);
	m_nasCopyAll->setEnabled(!loading);
	if (canCopyAll)
		m_nasCopyAll->setText(QString(I18n::T("📁  一致 %1件を移動／コピー…")).arg(total));
}

namespace
{
	// Plan tree leaves carry the plan item index (>= 0) in UserRole; folder / group nodes carry -1.
	// "… 12 more" rows (files the server did not list) carry their number in RoleUnlisted.
	constexpr int RoleUnlisted{ Qt::UserRole + 4 };
	void ForEachPlanLeaf(QTreeWidgetItem* node, const std::function<void(QTreeWidgetItem*)>& fn)
	{
		if (!node) return;
		if (node->childCount() == 0 && node->data(0, Qt::UserRole).toInt() >= 0 && node->data(0, Qt::UserRole + 3).isValid()) { fn(node); return; }
		for (int c{ 0 }; c < node->childCount(); c++) ForEachPlanLeaf(node->child(c), fn);
	}

	int UnlistedBelow(QTreeWidgetItem* node)
	{
		int n{ node->data(0, RoleUnlisted).toInt() };
		for (int c{ 0 }; c < node->childCount(); c++) n += UnlistedBelow(node->child(c));
		return n;
	}

	int CountPlanLeaves(QTreeWidgetItem* node)
	{
		int n{ UnlistedBelow(node) };
		ForEachPlanLeaf(node, [&](QTreeWidgetItem*) { n++; });
		return n;
	}

	// The rows of a plan in the short form of all_items. A copy plan without all_items: the items it lists.
	QJsonArray PlanRows(const QJsonObject& plan)
	{
		const QJsonArray all{ plan.value("all_items").toArray() };
		if (!all.isEmpty()) return all;
		QJsonArray out;
		if (plan.value("action").toString(plan.value("operation_type").toString()) != "copy") return out;
		for (const QJsonValue& v : plan.value("items").toArray())
		{
			const QJsonObject o{ v.toObject() };
			const QString st{ o.value("status").toString() };
			out.append(QJsonObject{ { "i", (int)out.size() }, { "s", o.value("source") }, { "d", o.value("destination") }, { "st", st == "already_exists" ? QString("skip") : st },
				{ "sz", o.value("size_bytes") }, { "dir", o.value("kind").toString() == "folder" },
				{ "r", st == "ok" ? QString() : o.value("message").toString(o.value("reason").toString()) } });
		}
		return out;
	}

	QStringList PathSegments(const QString& path)
	{
		return QDir::toNativeSeparators(path).split('\\', Qt::SkipEmptyParts);
	}
}

void Bubble::BuildPlanTree(const QJsonObject& plan)
{
	m_treeUpdating = true;
	m_nasPlanTree->clear();
	m_treePlanId = plan.value("plan_id").toString();
	const QString op{ plan.value("operation_type").toString(plan.value("action").toString()) };
	const bool rename{ op == "rename" };   // the new name is what the user agrees to: it must be seen at once
	m_nasPlanTree->setColumnWidth(0, rename ? 520 : 260);
	const bool bySource{ op == "recycle" };   // a Recycle Bin plan has no destination: group by where items come from
	const QJsonArray all{ PlanRows(plan) };

	// 1. The folders that receive (or, for recycle, give) the ok items, and their common root.
	auto folderOf = [&](const QJsonObject& o) {
		const QString src{ o.value("s").toString() }, dst{ o.value("d").toString() };
		return ParentFolderOf(bySource || dst.isEmpty() ? src : dst);
	};
	QStringList folders;
	for (const QJsonValue& v : all)
	{
		const QJsonObject o{ v.toObject() };
		if (o.value("st").toString() != "ok") continue;
		const QString f{ folderOf(o) };
		if (!f.isEmpty() && !folders.contains(f, Qt::CaseInsensitive)) folders << f;
	}
	QStringList rootSegs{ folders.isEmpty() ? QStringList{} : PathSegments(folders.first()) };
	for (const QString& f : folders)
	{
		const QStringList segs{ PathSegments(f) };
		int k{ 0 };
		while (k < rootSegs.size() && k < segs.size() && rootSegs[k].compare(segs[k], Qt::CaseInsensitive) == 0) k++;
		rootSegs = rootSegs.mid(0, k);
	}
	const QString root{ rootSegs.join('\\') + (rootSegs.size() == 1 ? "\\" : "") };

	// 2. Folder nodes: root on top, subfolders nested; 🆕 marks a folder this plan creates.
	QMap<QString, QTreeWidgetItem*> folderNodes;   // lower-case full path -> node
	auto makeFolderNode = [&](const QString& fullPath, const QString& label, QTreeWidgetItem* parent) {
		auto* n{ new QTreeWidgetItem };
		const bool isNew{ !bySource && !QFileInfo::exists(fullPath) };
		QString shown{ label };
		const QString home{ QDir::toNativeSeparators(QDir::homePath()) };
		if (shown.startsWith(home + "\\", Qt::CaseInsensitive)) shown = "~" + shown.mid(home.size());
		n->setText(0, (bySource ? "🗑 " : "📁 ") + shown + (isNew ? I18n::T("  🆕 新しいフォルダ") : QString()));
		n->setToolTip(0, fullPath);
		n->setData(0, Qt::UserRole, -1);
		n->setData(0, Qt::UserRole + 2, fullPath);
		QFont f{ n->font(0) }; f.setBold(true); n->setFont(0, f);
		if (isNew) n->setForeground(0, QColor("#8fd19e"));
		if (parent) parent->addChild(n); else m_nasPlanTree->addTopLevelItem(n);
		return n;
	};
	QTreeWidgetItem* rootNode{};
	auto nodeForFolder = [&](const QString& folder) -> QTreeWidgetItem* {
		const QString key{ folder.toLower() };
		if (auto* n{ folderNodes.value(key) }) return n;
		if (root.isEmpty())   // no common parent (e.g. C: and D:): one top-level node per folder
		{
			auto* n{ makeFolderNode(folder, folder, nullptr) };
			folderNodes.insert(key, n);
			return n;
		}
		if (!rootNode)
		{
			rootNode = makeFolderNode(root.isEmpty() ? folder : root, root.isEmpty() ? folder : root, nullptr);
			folderNodes.insert((root.isEmpty() ? folder : root).toLower(), rootNode);
			if (key == (root.isEmpty() ? folder : root).toLower()) return rootNode;
		}
		const QStringList segs{ PathSegments(folder) };
		QTreeWidgetItem* parent{ rootNode };
		QString cur{ root };
		for (int i{ int(rootSegs.size()) }; i < segs.size(); i++)
		{
			cur = cur.isEmpty() ? segs[i] : (cur.endsWith('\\') ? cur + segs[i] : cur + "\\" + segs[i]);
			QTreeWidgetItem* n{ folderNodes.value(cur.toLower()) };
			if (!n) { n = makeFolderNode(cur, segs[i], parent); folderNodes.insert(cur.toLower(), n); }
			parent = n;
		}
		return parent;
	};

	// 3. Items: ok items under their folder; blocked and skipped items in their own groups at the end.
	QTreeWidgetItem* blockedGrp{};
	QTreeWidgetItem* skipGrp{};
	auto specialGroup = [&](QTreeWidgetItem*& g, const QString& label, const QString& tip) {
		if (g) return g;
		g = new QTreeWidgetItem;
		g->setText(0, label);
		g->setToolTip(0, tip);
		g->setData(0, Qt::UserRole, -1);
		QFont f{ g->font(0) }; f.setBold(true); g->setFont(0, f);
		return g;
	};
	for (const QJsonValue& v : all)
	{
		const QJsonObject o{ v.toObject() };
		const QString st{ o.value("st").toString() };
		const QString src{ o.value("s").toString() };
		const QString dst{ o.value("d").toString() };
		QTreeWidgetItem* parent{};
		if (st == "blocked") parent = specialGroup(blockedGrp, I18n::T("✖ 実行できない項目"), I18n::T("安全チェックで止められた項目（実行されません）"));
		else if (st != "ok") parent = specialGroup(skipGrp, I18n::T("・ スキップ"), I18n::T("既に保存先にある項目など（何もしません）"));
		else parent = nodeForFolder(folderOf(o));
		auto* it{ new QTreeWidgetItem(parent) };
		it->setText(0, (o.value("dir").toBool() ? "📁 " : "") + LeafNameOf(src.isEmpty() ? dst : src) + (rename && !dst.isEmpty() ? " → " + LeafNameOf(dst) : QString()));
		it->setToolTip(0, rename ? it->text(0) : src.isEmpty() ? dst : src);
		it->setText(1, FormatBytesJp(o.value("sz").toInteger()));
		it->setTextAlignment(1, Qt::AlignRight | Qt::AlignVCenter);
		it->setText(2, ParentFolderOf(src));
		it->setToolTip(2, src);
		it->setText(3, dst);
		it->setToolTip(3, dst);
		const QString bucket{ o.value("b").toString() };
		const QString note{ o.value("r").toString() };
		it->setText(4, note.isEmpty() ? bucket : note);
		it->setToolTip(4, note.isEmpty() ? bucket : note);
		it->setData(0, Qt::UserRole, o.value("i").toInt());
		it->setData(0, Qt::UserRole + 1, src);
		it->setData(0, Qt::UserRole + 2, dst);
		it->setData(0, Qt::UserRole + 3, st);
		if (st == "ok") { if (!m_planTreeReadOnly) it->setCheckState(0, Qt::Checked); }
		else if (st == "blocked") { if (!m_planTreeReadOnly) it->setCheckState(0, Qt::Unchecked); it->setForeground(0, QColor("#e89ca3")); }
		else it->setForeground(0, QColor("#8c9ab0"));
	}
	// Files that are in the plan but not in the list.
	auto addUnlisted = [&](QTreeWidgetItem* parent, int missing) {
		if (missing <= 0) return;
		auto* more{ new QTreeWidgetItem };
		if (parent) parent->addChild(more); else m_nasPlanTree->addTopLevelItem(more);
		more->setText(0, QString(!parent || parent->childCount() > 1 ? I18n::T("… ほか %1 件") : I18n::T("… %1 件")).arg(missing));
		more->setToolTip(0, I18n::T("一覧に出るのは先頭のファイルだけです。実行は全件に対して行います。"));
		more->setForeground(0, QColor("#8c9ab0"));
		more->setData(0, Qt::UserRole, -1);
		more->setData(0, RoleUnlisted, missing);
	};
	if (m_planTreeReadOnly) addUnlisted(rootNode, plan.value("total_planned_items").toInt() - (int)all.size());
	if (blockedGrp) m_nasPlanTree->addTopLevelItem(blockedGrp);
	if (skipGrp) m_nasPlanTree->addTopLevelItem(skipGrp);

	// 4. Counts on every folder / group node; checkable folder nodes (tick a folder = tick its files).
	std::function<void(QTreeWidgetItem*)> finish = [&](QTreeWidgetItem* n) {
		if (n->data(0, Qt::UserRole).toInt() >= 0 || n->data(0, RoleUnlisted).toInt() > 0) return;
		n->setText(0, n->text(0) + QString(I18n::T("（%1）")).arg(CountPlanLeaves(n)));
		if (n == blockedGrp || n == skipGrp) n->setFlags(n->flags() & ~Qt::ItemIsUserCheckable);
		else if (!m_planTreeReadOnly) n->setCheckState(0, Qt::Checked);
		for (int c{ 0 }; c < n->childCount(); c++) finish(n->child(c));
	};
	for (int g{ 0 }; g < m_nasPlanTree->topLevelItemCount(); g++) finish(m_nasPlanTree->topLevelItem(g));

	// 5. Folders always open; files shown when the plan is not huge.
	auto isFolder = [](QTreeWidgetItem* n) { return n->data(0, Qt::UserRole).toInt() < 0 && n->data(0, RoleUnlisted).toInt() == 0; };
	if (all.size() <= 200) m_nasPlanTree->expandAll();
	else
	{
		std::function<void(QTreeWidgetItem*)> openFolders = [&](QTreeWidgetItem* n) {
			bool hasSubFolder{ false };
			for (int c{ 0 }; c < n->childCount(); c++) if (isFolder(n->child(c))) hasSubFolder = true;
			n->setExpanded(hasSubFolder);
			for (int c{ 0 }; c < n->childCount(); c++) if (isFolder(n->child(c))) openFolders(n->child(c));
		};
		for (int g{ 0 }; g < m_nasPlanTree->topLevelItemCount(); g++) openFolders(m_nasPlanTree->topLevelItem(g));
	}
	m_treeChecksEnabled = false;
	m_treeUpdating = false;
	SetPlanTreeCheckable(!m_planTreeReadOnly);
}

void Bubble::SetPlanTreeCheckable(bool on)
{
	if (!m_nasPlanTree || m_treeChecksEnabled == on) return;
	m_treeUpdating = true;
	m_treeChecksEnabled = on;
	std::function<void(QTreeWidgetItem*)> apply = [&](QTreeWidgetItem* n) {
		const bool leaf{ n->data(0, Qt::UserRole).toInt() >= 0 };
		if (leaf)
		{
			const bool okItem{ n->data(0, Qt::UserRole + 3).toString() == "ok" };
			// Blocked items stay unchecked and can't be checked; ok items are checkable only while pending.
			n->setFlags(on && okItem ? (n->flags() | Qt::ItemIsUserCheckable) : (n->flags() & ~Qt::ItemIsUserCheckable));
			return;
		}
		if (n->data(0, Qt::CheckStateRole).isValid())
			n->setFlags(on ? (n->flags() | Qt::ItemIsUserCheckable | Qt::ItemIsAutoTristate) : (n->flags() & ~Qt::ItemIsUserCheckable));
		for (int c{ 0 }; c < n->childCount(); c++) apply(n->child(c));
	};
	for (int g{ 0 }; g < m_nasPlanTree->topLevelItemCount(); g++) apply(m_nasPlanTree->topLevelItem(g));
	m_treeUpdating = false;
}

QList<int> Bubble::PlanExcludedIndices() const
{
	QList<int> out;
	if (!m_nasPlanTree || !m_nasPlanTree->isVisible() || m_treePlanId.isEmpty() || m_planTreeReadOnly) return out;
	for (int g{ 0 }; g < m_nasPlanTree->topLevelItemCount(); g++)
		ForEachPlanLeaf(m_nasPlanTree->topLevelItem(g), [&](QTreeWidgetItem* it) {
			const QString st{ it->data(0, Qt::UserRole + 3).toString() };
			if (st == "blocked" || (st == "ok" && it->checkState(0) != Qt::Checked))
				out << it->data(0, Qt::UserRole).toInt();
		});
	return out;
}

void Bubble::UpdateExecButton()
{
	if (!m_nasExec) return;
	const bool tree{ m_nasPlanTree && m_nasPlanTree->isVisibleTo(this) && !m_treePlanId.isEmpty() && !m_planTreeReadOnly };
	bool canExec{ m_planServerCanExec };
	QString label{ I18n::T("✓  実行する") };
	if (tree)
	{
		int checked{ 0 }, total{ 0 };
		for (int g{ 0 }; g < m_nasPlanTree->topLevelItemCount(); g++)
			ForEachPlanLeaf(m_nasPlanTree->topLevelItem(g), [&](QTreeWidgetItem* it) {
				if (it->data(0, Qt::UserRole + 3).toString() != "ok") return;
				total++;
				if (it->checkState(0) == Qt::Checked) checked++;
			});
		// Blocked items are excluded automatically; plan-level blocks (limits, destination) still stop it.
		canExec = !m_planHasBlockedReasons && checked > 0;
		label = checked == total ? QString(I18n::T("✓  実行する（%1 件）")).arg(checked) : QString(I18n::T("✓  選択した %1 / %2 件を実行")).arg(checked).arg(total);
		if (!m_planHasBlockedReasons && checked == 0) label = I18n::T("チェックした項目がありません");
	}
	m_nasExec->setEnabled(m_planPending && canExec);
	m_nasExec->setText(canExec || (tree && !m_planHasBlockedReasons) ? label : QString(I18n::T("✖  実行不可（上限超過／競合あり）")));
	m_nasExec->setCursor(m_planPending && canExec ? Qt::PointingHandCursor : Qt::ForbiddenCursor);
}

void Bubble::SetNasPlan(const QJsonObject& plan, const QString& state, const QString& opId, const QString& opSummary,
	const QString& refsState, int emptiedCount)
{
	if (!m_nasCard || !m_nasPlanTable) return;
	if (plan.isEmpty())
	{
		m_nasCard->setVisible(false);
		return;
	}
	m_nasCard->setVisible(true);

	const QString action{ plan.value("action").toString(plan.value("operation_type").toString()) };
	const QString actionLabel{ action == "copy" ? I18n::T("コピー計画")
		: action == "move" ? I18n::T("移動計画")
		: action == "create_folder" ? I18n::T("フォルダ作成計画")
		: action == "rename" ? I18n::T("名前変更計画")
		: action == "recycle" ? I18n::T("ごみ箱へ移動計画")
		: action == "archive" ? I18n::T("ZIP 圧縮計画")
		: action == "extract" ? I18n::T("ZIP 展開計画") : I18n::T("操作計画") };
	const int totalFiles{ plan.value("total_files").toInt() };
	const QString sizeStr{ plan.value("total_size_display").toString() };
	const QJsonArray items{ plan.value("items").toArray() };
	const int totalPlanned{ plan.value("total_planned_items").toInt((int)items.size()) };
	const bool itemsTruncated{ plan.value("items_truncated").toBool(false) || totalPlanned > items.size() };
	const bool canExec{ plan.value("can_execute").toBool() };

	QString header{ QString(I18n::T("📁 %1（全 %2 件")).arg(actionLabel).arg(totalPlanned) };
	// L2: the checkbox tree lists every row (all_items), so "showing the first 50" would be wrong there.
	// Copy plans without all_items are shown as the same tree, without checkboxes.
	const bool useTree{ !PlanRows(plan).isEmpty() };
	if (itemsTruncated && !useTree) header += QString(I18n::T("・先頭 %1 件を表示")).arg(items.size());
	if (totalFiles > 0) header += sizeStr.isEmpty() ? QString(I18n::T("・合計 %1 項目")).arg(totalFiles)
													: QString(I18n::T("・合計 %1 ファイル / %2")).arg(totalFiles).arg(sizeStr);
	header += I18n::Pick("）", ")");   // M12
	m_nasTitle->setText(header);

	QStringList warns;
	for (const QJsonValue& w : plan.value("warnings").toArray())
		if (const QString note{ w.toString().trimmed() }; !note.isEmpty()) warns << WithWarnMarker(note);
	// Move-impact check: what still points at the paths this plan moves or renames.
	const QJsonArray impact{ plan.value("impact").toArray() };
	if (!impact.isEmpty())
	{
		QStringList refs;
		for (int i{ 0 }; i < impact.size() && i < 8; i++)
		{
			const QJsonObject r{ impact[i].toObject() };
			const QString k{ r.value("kind").toString() };
			const QString kind{ k == "startup_shortcut" ? QString(I18n::T("スタートアップ")) : k == "shortcut" ? QString(I18n::T("ショートカット"))
				: k == "app_config" ? QString(I18n::T("アプリ設定")) : k == "app_setting" ? QString(I18n::T("このアプリの設定"))
				: k == "venv" ? QString("Python venv") : QString(I18n::T("ファイル")) };
			QString line{ QString(I18n::T("   ・[%1] %2")).arg(kind, r.value("location").toString()) };
			if (r.value("line").toInt() > 0) line += QString(I18n::T(" (%1 行目)")).arg(r.value("line").toInt());
			if (r.value("inside_moved_folder").toBool()) line += I18n::T("（移動対象内）");
			refs << line;
		}
		if (impact.size() > 8) refs << QString(I18n::T("   ・ほか %1 件")).arg(impact.size() - 8);
		warns << I18n::T("参照先 / References:\n") + refs.join("\n");
	}
	const int blockedCount{ plan.value("blocked_count").toInt() };
	// Not every item is listed: nothing can be left out, or the unlisted ones would run without having been shown as chosen.
	const qsizetype listed{ plan.value("all_items").toArray().size() };
	const bool readOnly{ listed == 0 || plan.value("total_planned_items").toInt() > listed };
	if (listed > 0 && !readOnly && blockedCount > 0 && plan.value("blocked_reasons").toArray().isEmpty())
		warns << QString(I18n::T("✖ 実行できない項目 %1 件は自動で除外されます（チェックした項目だけ実行します）。")).arg(blockedCount);
	else if (!canExec && warns.isEmpty())
		warns << I18n::T("⚠ 競合または保護対象のパスが含まれているため実行できません。");
	m_nasWarn->setText(warns.join("\n"));
	m_nasWarn->setVisible(!warns.isEmpty());

	m_nasPlanTable->setVisible(!useTree);
	m_nasPlanTree->setVisible(useTree);
	m_planPending = state == "pending";
	m_planServerCanExec = canExec;
	m_planHasBlockedReasons = !plan.value("blocked_reasons").toArray().isEmpty();
	if (useTree)
	{
		if (std::exchange(m_planTreeReadOnly, readOnly) != readOnly) m_treePlanId.clear();
		m_nasPlanTree->setColumnWidth(0, Theme::Px(readOnly ? 430 : 260));
		m_nasPlanTree->setColumnHidden(3, readOnly);   // the tree itself shows where each file goes
		m_nasPlanTree->headerItem()->setText(0, readOnly ? I18n::T("保存先のフォルダとファイル") : I18n::T("対象（チェックした項目だけ実行）"));
		m_nasPlanTree->setToolTip(readOnly ? I18n::T("ダブルクリックでエクスプローラーに表示。") : I18n::T("チェックを外した項目は実行しません。ダブルクリックでエクスプローラーに表示。"));
		if (m_treePlanId != plan.value("plan_id").toString() || m_nasPlanTree->topLevelItemCount() == 0) BuildPlanTree(plan);
		SetPlanTreeCheckable(m_planPending && !m_planTreeReadOnly);
	}
	else m_treePlanId.clear();

	m_nasPlanTable->setRowCount(useTree ? 0 : (int)items.size());
	for (int r{ 0 }; !useTree && r < items.size(); r++)
	{
		QJsonObject it{ items[r].toObject() };
		QString st{ it.value("status").toString() };
		bool ok{ st == "ok" };
		bool skipped{ st == "already_exists" || st == "skip" };
		QString stLabel{ ok ? I18n::T("✓ 可") : skipped ? I18n::T("・ スキップ") : I18n::T("✖ 不可") };
		QString src{ it.value("source").toString() };
		QString dst{ it.value("destination").toString() };
		QString msg{ it.value("message").toString(it.value("reason").toString()) };
		QString targetName{ action == "create_folder" ? LeafNameOf(dst) : LeafNameOf(src.isEmpty() ? dst : src) };
		if (action == "rename" && !src.isEmpty() && !dst.isEmpty()) targetName += " → " + LeafNameOf(dst);   // what the user agrees to
		QString srcParent{ action == "create_folder" ? "—" : ParentFolderOf(src) };
		QString itemSize{ FormatBytesJp(it.value("size_bytes").toInteger()) };
		if (it.value("kind").toString() == "folder" && it.value("file_count").toInt() > 0)
			itemSize = QString(I18n::T("%1件 / %2")).arg(it.value("file_count").toInt()).arg(itemSize);

		auto makeCell = [&](const QString& text, const QString& tip = QString(), Qt::Alignment align = Qt::AlignVCenter | Qt::AlignLeft)
			{
				auto* cell{ new QTableWidgetItem(text) };
				cell->setTextAlignment(align);
				if (!tip.isEmpty()) cell->setToolTip(tip);
				return cell;
			};

		auto* stCell{ makeCell(stLabel, msg, Qt::AlignCenter) };
		stCell->setForeground(QColor(ok ? "#6ec49c" : skipped ? "#8c9ab0" : "#e89ca3"));

		auto* nameCell{ makeCell(targetName, src.isEmpty() ? dst : src) };
		nameCell->setData(Qt::UserRole, src);
		nameCell->setData(Qt::UserRole + 1, dst);
		m_nasPlanTable->setItem(r, 0, stCell);
		m_nasPlanTable->setItem(r, 1, nameCell);
		m_nasPlanTable->setItem(r, 2, makeCell(itemSize.isEmpty() ? "—" : itemSize, {}, Qt::AlignRight | Qt::AlignVCenter));
		m_nasPlanTable->setItem(r, 3, makeCell(srcParent, src));
		m_nasPlanTable->setItem(r, 4, makeCell(dst, dst));
		m_nasPlanTable->setItem(r, 5, makeCell(msg, msg));
	}
	int headerH{ m_nasPlanTable->horizontalHeader()->height() };
	if (headerH < 30) headerH = 32;
	int visibleRows{ std::clamp((int)items.size(), 1, 7) };
	m_nasPlanTable->setProperty("zoomOwnHeight", true);
	m_nasPlanTable->setFixedHeight(headerH + visibleRows * Theme::Px(31) + 6);

	bool pending{ state == "pending" };
	bool running{ state == "running" };
	bool done{ state == "done" };
	bool undone{ state == "undone" };
	bool cancelled{ state == "cancelled" };
	bool err{ state == "error" };
	bool expired{ state == "expired" };

	m_nasExec->setVisible(pending || running);
	if (running) { m_nasExec->setEnabled(false); m_nasExec->setText(I18n::T("実行中…")); }
	else UpdateExecButton();

	m_nasCancel->setVisible(pending);
	m_nasCancel->setEnabled(pending);

	m_nasStop->setVisible(running);
	if (running)
	{
		m_nasStop->setEnabled(true);
		m_nasStop->setText(I18n::T("■  中止"));
	}

	// Partly failed operations (state "error") can also be undone when something was changed (op_id set).
	const bool canUndo{ (done || cancelled || err) && !opId.isEmpty() };
	m_nasUndo->setVisible(canUndo);
	m_nasUndo->setEnabled(canUndo && refsState != "running");

	// 参照を更新: after a finished move/rename whose plan found references that can be rewritten (not venvs).
	int fixable{ 0 };
	for (const QJsonValue& v : plan.value("impact").toArray())
		if (v.toObject().value("kind").toString() != "venv") fixable++;
	const bool refsRunning{ refsState == "running" };
	const bool showRefs{ done && !opId.isEmpty() && fixable > 0 && refsState != "done" };
	m_nasRefs->setVisible(showRefs);
	m_nasSweep->setVisible(done && emptiedCount > 0);
	// U7: an executed このPC move/copy (Local plans carry "impact") can become a saved rule.
	const QString planAct{ plan.value("action").toString(plan.value("operation_type").toString()) };
	m_nasSaveRule->setVisible(done && plan.contains("impact") && (planAct == "move" || planAct == "copy"));
	m_nasSweep->setText(QString(I18n::T("🗑  空になったフォルダ %1 件を整理…")).arg(emptiedCount));
	m_nasRefs->setEnabled(showRefs && !refsRunning);
	m_nasRefs->setText(refsRunning ? QString(I18n::T("参照を更新中…"))
		: refsState == "error" ? QString(I18n::T("🔗  参照の更新を再試行（%1 件）")).arg(fixable)
		: QString(I18n::T("🔗  参照を更新（%1 件）")).arg(fixable));

	QString stText;
	if (done) stText = "✓ " + (opSummary.isEmpty() ? QString(I18n::T("完了しました。")) : opSummary);
	else if (undone) stText = "↶ " + (opSummary.isEmpty() ? QString(I18n::T("元に戻しました。")) : opSummary);
	else if (cancelled) stText = opSummary.isEmpty()
		? QString(I18n::T("キャンセルしました（ファイルは変更されていません）。"))
		: QString("■ ") + opSummary;
	else if (err) stText = WithWarnMarker(opSummary.isEmpty() ? QString(I18n::T("実行できませんでした。")) : opSummary);
	else if (expired) stText = "⌛ " + (opSummary.isEmpty() ? QString(I18n::T("この計画は期限切れです。もう一度計画を作成してください。")) : opSummary);
	else if (running) stText = I18n::T("処理を実行しています…");

	if (m_nasStateError != err)
	{
		m_nasStateError = err;
		m_nasState->setProperty("error", err);
		m_nasState->style()->unpolish(m_nasState);
		m_nasState->style()->polish(m_nasState);
	}
	if (m_nasState->text() != stText) m_nasState->setText(stText);
	m_nasState->setVisible(!stText.isEmpty());

	if (!running)
	{
		if (m_nasProgress) m_nasProgress->setVisible(false);
		if (m_nasProgressText) m_nasProgressText->setVisible(false);
	}
	else if (m_nasProgress && !m_nasProgress->isVisible())
	{
		m_nasProgress->setRange(0, 0);
		m_nasProgress->setVisible(true);
		if (m_nasProgressText)
		{
			m_nasProgressText->setText(I18n::T("開始しています…"));
			m_nasProgressText->setVisible(true);
		}
	}
}

void Bubble::SetNasProgress(const QJsonObject& progress)
{
	if (!m_nasProgress || !m_nasProgressText || !m_nasCard || !m_nasCard->isVisible()) return;
	const QString phase{ progress.value("phase").toString() };
	const int cur{ progress.value("current").toInt() };
	const int total{ progress.value("total").toInt() };
	const qint64 bytesDone{ progress.value("bytes_done").toInteger() };
	const qint64 bytesTotal{ progress.value("bytes_total").toInteger() };
	const QString file{ progress.value("current_file").toString() };

	QString verb{ phase == "copy" ? I18n::T("コピー中")
		: phase == "move" ? I18n::T("移動中")
		: phase == "undo" ? I18n::T("元に戻しています")
		: phase == "create_folder" ? I18n::T("フォルダ作成中")
		: I18n::T("処理中") };

	int pct{ 0 };
	if (bytesTotal > 0)
	{
		double ratio{ std::clamp(double(bytesDone) / double(bytesTotal), 0.0, 1.0) };
		pct = int(ratio * 100.0 + 0.5);
		m_nasProgress->setRange(0, 1000);
		m_nasProgress->setValue(int(ratio * 1000.0));
	}
	else if (total > 0)
	{
		double ratio{ std::clamp(double(cur) / double(total), 0.0, 1.0) };
		pct = int(ratio * 100.0 + 0.5);
		m_nasProgress->setRange(0, total);
		m_nasProgress->setValue(std::clamp(cur, 0, total));
	}
	else
	{
		m_nasProgress->setRange(0, 0);
	}

	QString line{ QString(I18n::T("%1: %2 / %3 件 (%4%)")).arg(verb).arg(cur).arg(total).arg(pct) };
	if (bytesTotal > 0)
		line += QString(" · %1 / %2").arg(FormatBytesJp(std::max<qint64>(1, bytesDone)), FormatBytesJp(bytesTotal));
	if (!file.isEmpty())
		line += "  —  " + file;

	m_nasProgress->setVisible(true);
	m_nasProgressText->setText(line);
	m_nasProgressText->setToolTip(file);
	m_nasProgressText->setVisible(true);
	if (m_nasState) m_nasState->setVisible(false);
}

void Bubble::SetPlain(const QString& text)
{
	if (m_lastTextFormat == Qt::PlainText && m_lastRenderedText == text)
	{
		m_text->setVisible(!text.isEmpty());
		return;
	}
	m_lastTextFormat = Qt::PlainText;
	m_lastRenderedText = text;
	if (m_text->textFormat() != Qt::PlainText) m_text->setTextFormat(Qt::PlainText);
	m_text->setText(text);
	m_text->setVisible(!text.isEmpty());
}

void Bubble::SetText(const QString& markdown)
{
	const QString sanitized{ SanitizeMarkdownForQt(markdown) };
	if (m_lastTextFormat == Qt::MarkdownText && m_lastRenderedText == sanitized)
	{
		m_text->setVisible(!markdown.isEmpty());
		return;
	}
	m_lastTextFormat = Qt::MarkdownText;
	m_lastRenderedText = sanitized;
	if (m_text->textFormat() != Qt::RichText) m_text->setTextFormat(Qt::RichText);
	m_text->setText(sanitized.isEmpty() ? QString() : RenderStyledMarkdown(sanitized, m_isError));
	m_text->setVisible(!markdown.isEmpty());
}

void Bubble::SetRich(const QString& html)
{
	if (m_lastTextFormat == Qt::RichText && m_lastRenderedText == html)
	{
		m_text->setVisible(true);
		return;
	}
	m_lastTextFormat = Qt::RichText;
	m_lastRenderedText = html;
	if (m_text->textFormat() != Qt::RichText) m_text->setTextFormat(Qt::RichText);
	m_text->setText(html);
	m_text->setVisible(true);
}

void Bubble::SetStatus(const QString& status)
{
	if (!m_status) return;
	if (m_lastStatus != status)
	{
		m_lastStatus = status;
		m_status->setText(status);
	}
	m_status->setVisible(!status.isEmpty());
}

void Bubble::SetThinking(const QString& log, bool running)
{
	if (!m_toggle || !m_thinking) return;
	const QString text{ log.trimmed() };
	const bool has{ !text.isEmpty() };
	m_thinkingRunning = running && has;
	m_toggle->setVisible(has);
	const QString lbl{ QString(m_thinking->isVisible() ? I18n::T("▾  思考・動作ログ") : I18n::T("▸  思考・動作ログ")) + (m_thinkingRunning ? I18n::T("（実行中…）") : "") };
	if (m_toggle->text() != lbl) m_toggle->setText(lbl);
	if (!has)
	{
		m_thinkingText.clear();
		m_thinkingDirty = false;
		m_thinking->setVisible(false);
		if (!m_thinking->document()->isEmpty()) m_thinking->clear();
		return;
	}
	if (m_thinkingText == text) return;
	m_thinkingText = text;
	// Defer QPlainTextEdit layout work while collapsed (massive streaming speedup).
	if (!m_thinking->isVisible())
	{
		m_thinkingDirty = true;
		return;
	}
	m_thinkingDirty = false;
	QScrollBar* sb{ m_thinking->verticalScrollBar() };
	const bool atEnd{ sb->value() >= sb->maximum() - 4 };
	const int keep{ sb->value() };
	m_thinking->setPlainText(text);
	sb->setValue(atEnd ? sb->maximum() : keep);
}

void Bubble::SetSources(const QString& sources)
{
	if (!m_sources) return;
	if (m_sources->text() != sources) m_sources->setText(sources);
	m_sources->setVisible(!sources.isEmpty());
}

void Bubble::SetError(bool isError)
{
	if (m_isError == isError) return;
	m_isError = isError;
	m_text->setProperty("error", isError);
	m_text->style()->unpolish(m_text);
	m_text->style()->polish(m_text);
	if (m_lastTextFormat == Qt::MarkdownText && !m_lastRenderedText.isEmpty())
		m_text->setText(RenderStyledMarkdown(m_lastRenderedText, m_isError));
}

void Bubble::RefreshTypography()
{
	if (m_lastTextFormat == Qt::MarkdownText && !m_lastRenderedText.isEmpty())
		m_text->setText(RenderStyledMarkdown(m_lastRenderedText, m_isError));
}

// ---- Grouped duplicate view ------------------------------------------------------------------------------------

namespace
{
	// App databases / caches: identical copies, but deleting one can break the app that uses it. Shown unticked.
	bool LooksLikeAppData(const QString& path)
	{
		static const QRegularExpression rx{ R"((\.(db|sqlite|sqlite3|mdb|accdb|ldb|pst|ost|lock)$)|[\\/](chroma_db|\.git|node_modules|site-packages|__pycache__)[\\/])",
			QRegularExpression::CaseInsensitiveOption };
		return rx.match(path).hasMatch();
	}
}

void Bubble::BuildDuplicateTree(const QJsonArray& groups)
{
	m_dupUpdating = true;
	m_dupTree->clear();
	int rows{ 0 };
	for (int gi{ 0 }; gi < groups.size(); gi++)
	{
		const QJsonObject g{ groups[gi].toObject() };
		const QString keep{ g.value("recommended_keep").toString() };
		const QJsonArray dups{ g.value("duplicates").toArray() };
		if (keep.isEmpty() || dups.isEmpty()) continue;
		const qint64 sz{ g.value("size_bytes").toInteger() };
		auto* grp{ new QTreeWidgetItem };
		grp->setData(0, Qt::UserRole + 1, "group");
		grp->setData(0, Qt::UserRole + 2, sz);
		grp->setData(0, Qt::UserRole + 3, g.value("group_index").toInt(gi + 1));
		QFont bold{ grp->font(0) }; bold.setBold(true);
		grp->setFont(0, bold);
		grp->setFlags(grp->flags() | Qt::ItemIsUserCheckable | Qt::ItemIsAutoTristate);
		// Similar photos have a size of their own each: "sizes" and "pixels", the kept one first.
		const QJsonArray sizes{ g.value("sizes").toArray() }, pixels{ g.value("pixels").toArray() };
		auto facts = [&](QTreeWidgetItem* it, int i) { it->setData(0, Qt::UserRole + 2, sizes.at(i).toInteger(sz)); it->setData(0, Qt::UserRole + 4, pixels.at(i).toString()); };
		auto* k{ new QTreeWidgetItem(grp) };
		k->setData(0, Qt::UserRole + 1, "keep");
		k->setFlags(k->flags() & ~Qt::ItemIsUserCheckable);
		facts(k, 0);
		for (int i{ 0 }; i < dups.size(); i++)
		{
			const QString p{ dups[i].toString() };
			if (p.isEmpty()) continue;
			auto* c{ new QTreeWidgetItem(grp) };
			c->setData(0, Qt::UserRole + 1, "copy");
			c->setFlags(c->flags() | Qt::ItemIsUserCheckable);
			c->setData(0, Qt::UserRole, p);
			facts(c, i + 1);
			c->setCheckState(0, m_dupSimilar || LooksLikeAppData(p) ? Qt::Unchecked : Qt::Checked);
			rows++;
		}
		k->setData(0, Qt::UserRole, keep);
		m_dupTree->addTopLevelItem(grp);
		rows++;
	}
	// Labels (keep / copy / group header) are written in one place so a swap rewrites them the same way.
	for (int g{ 0 }; g < m_dupTree->topLevelItemCount(); g++)
	{
		QTreeWidgetItem* grp{ m_dupTree->topLevelItem(g) };
		const qint64 sz{ grp->data(0, Qt::UserRole + 2).toLongLong() };
		for (int c{ 0 }; c < grp->childCount(); c++)
		{
			QTreeWidgetItem* it{ grp->child(c) };
			const QString p{ QDir::toNativeSeparators(it->data(0, Qt::UserRole).toString()) };
			const bool isKeep{ it->data(0, Qt::UserRole + 1).toString() == "keep" };
			const QString pixels{ it->data(0, Qt::UserRole + 4).toString() };
			it->setText(0, (isKeep ? I18n::T("✓ 残す: ") : QString()) + LeafNameOf(p) + (pixels.isEmpty() ? QString() : "   " + pixels));
			it->setToolTip(0, p);
			it->setText(1, FormatBytesJp(it->data(0, Qt::UserRole + 2).toLongLong()));
			it->setTextAlignment(1, Qt::AlignRight | Qt::AlignVCenter);
			it->setText(2, ParentFolderOf(p));
			it->setToolTip(2, p);
			QFont f{ it->font(0) }; f.setBold(isKeep); it->setFont(0, f);
			if (isKeep) it->setForeground(0, QColor("#8fd19e"));
			else it->setData(0, Qt::ForegroundRole, QVariant());   // normal theme text colour (an empty QColor draws black)
			if (!isKeep && LooksLikeAppData(p))
			{
				it->setToolTip(0, p + "\n" + I18n::T("アプリのデータ（データベース等）の可能性: 削除するとアプリが壊れることがあるため、既定では選択しません。"));
				it->setForeground(0, QColor("#e8c07d"));
			}
		}
		const int copies{ grp->childCount() - 1 };
		const QString keepName{ LeafNameOf(QDir::toNativeSeparators(grp->child(0)->data(0, Qt::UserRole).toString())) };
		if (m_dupSimilar) grp->setText(0, QString(I18n::T("G%1  %2 · 似ている写真 %3 枚")).arg(grp->data(0, Qt::UserRole + 3).toInt()).arg(keepName).arg(copies + 1));
		else grp->setText(0, QString(I18n::T("G%1  %2 · コピー %3 件 · 最大 %4 節約"))
			.arg(grp->data(0, Qt::UserRole + 3).toInt()).arg(keepName).arg(copies).arg(FormatBytesJp(sz * copies)));
	}
	// Original → copies visible at once; group titles span the whole row so they are never cut off.
	for (int g{ 0 }; g < m_dupTree->topLevelItemCount(); g++)
		m_dupTree->setFirstColumnSpanned(g, QModelIndex(), true);
	if (rows <= 3000) m_dupTree->expandAll();
	m_dupUpdating = false;
	UpdateDuplicateSelectionUi();
}

void Bubble::SetDuplicateKeep(QTreeWidgetItem* copy)
{
	QTreeWidgetItem* grp{ copy ? copy->parent() : nullptr };
	if (!grp || grp->childCount() < 2) return;
	QTreeWidgetItem* keep{ grp->child(0) };
	m_dupUpdating = true;
	const QString newKeep{ copy->data(0, Qt::UserRole).toString() };
	const QString oldKeep{ keep->data(0, Qt::UserRole).toString() };
	keep->setData(0, Qt::UserRole, newKeep);
	copy->setData(0, Qt::UserRole, oldKeep);
	for (const int role : { Qt::UserRole + 2, Qt::UserRole + 4 })
	{
		const QVariant was{ keep->data(0, role) };
		keep->setData(0, role, copy->data(0, role));
		copy->setData(0, role, was);
	}
	copy->setCheckState(0, m_dupSimilar || LooksLikeAppData(oldKeep) ? Qt::Unchecked : Qt::Checked);   // the old original becomes a copy
	m_dupUpdating = false;
	// Rebuild the labels of this group (same code path as the first build).
	QMap<QString, Qt::CheckState> checks;
	QJsonArray all;
	for (int g{ 0 }; g < m_dupTree->topLevelItemCount(); g++)
	{
		QTreeWidgetItem* gi{ m_dupTree->topLevelItem(g) };
		QJsonArray d, sizes, pixels;
		for (int c{ 0 }; c < gi->childCount(); c++)
		{
			sizes.append(gi->child(c)->data(0, Qt::UserRole + 2).toLongLong());
			pixels.append(gi->child(c)->data(0, Qt::UserRole + 4).toString());
		}
		for (int c{ 1 }; c < gi->childCount(); c++)
		{
			d.append(gi->child(c)->data(0, Qt::UserRole).toString());
			checks.insert(gi->child(c)->data(0, Qt::UserRole).toString(), gi->child(c)->checkState(0));
		}
		all.append(QJsonObject{ { "recommended_keep", gi->child(0)->data(0, Qt::UserRole).toString() }, { "duplicates", d },
			{ "size_bytes", gi->data(0, Qt::UserRole + 2).toLongLong() }, { "group_index", gi->data(0, Qt::UserRole + 3).toInt() }, { "sizes", sizes }, { "pixels", pixels } });
	}
	QSet<int> expanded;
	for (int g{ 0 }; g < m_dupTree->topLevelItemCount(); g++) if (m_dupTree->topLevelItem(g)->isExpanded()) expanded.insert(g);
	BuildDuplicateTree(all);
	m_dupUpdating = true;
	for (int g{ 0 }; g < m_dupTree->topLevelItemCount(); g++)
	{
		QTreeWidgetItem* gi{ m_dupTree->topLevelItem(g) };
		gi->setExpanded(expanded.contains(g));
		for (int c{ 1 }; c < gi->childCount(); c++)
		{
			const QString p{ gi->child(c)->data(0, Qt::UserRole).toString() };
			if (checks.contains(p)) gi->child(c)->setCheckState(0, checks.value(p));
		}
	}
	m_dupUpdating = false;
	UpdateDuplicateSelectionUi();
}

void Bubble::UpdateDuplicateSelectionUi()
{
	int n{ 0 };
	qint64 bytes{ 0 };
	for (int g{ 0 }; g < m_dupTree->topLevelItemCount(); g++)
	{
		QTreeWidgetItem* grp{ m_dupTree->topLevelItem(g) };
		for (int c{ 0 }; c < grp->childCount(); c++)
			if (grp->child(c)->data(0, Qt::UserRole + 1).toString() == "copy" && grp->child(c)->checkState(0) == Qt::Checked)
			{
				n++;
				bytes += grp->child(c)->data(0, Qt::UserRole + 2).toLongLong();
			}
	}
	m_dupSelLabel->setText(n == 0 ? I18n::T("何も選択していません") : QString(m_dupSimilar ? I18n::T("%1 枚の写真を選択中（%2 節約）") : I18n::T("%1 件のコピーを選択中（%2 節約）")).arg(n).arg(FormatBytesJp(bytes)));
	m_dupRecycleBtn->setEnabled(n > 0);
}

void Bubble::ApplyOtherResultsVisibility()
{
	if (!m_nasResTable) return;
	if (m_otherSepRow < 0)
	{
		for (int r{ 0 }; r < m_nasResTable->rowCount(); r++) m_nasResTable->setRowHidden(r, false);
		return;
	}
	const int others{ m_nasResTable->rowCount() - m_otherSepRow - 1 };
	if (auto* sep{ m_nasResTable->item(m_otherSepRow, 0) })
		sep->setText(QString(m_showOtherResults ? I18n::T("▾ そのほかの一致 %1 件（クリックで閉じる）") : I18n::T("▸ そのほかの一致 %1 件（クリックで表示）")).arg(others));
	for (int r{ m_otherSepRow + 1 }; r < m_nasResTable->rowCount(); r++) m_nasResTable->setRowHidden(r, !m_showOtherResults);
	for (int r{ 0 }; r <= m_otherSepRow; r++) m_nasResTable->setRowHidden(r, false);
}
