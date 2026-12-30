#include "ChatExport.h"
#include "Bubble.h"

#include <QPageLayout>
#include <QPageSize>
#include <QPdfWriter>
#include <QSaveFile>
#include <QTextBlockFormat>
#include <QTextCursor>
#include <QTextDocument>
#include <QTextTable>

namespace
{
	// An answer may name pictures or files: nothing is loaded into the document.
	class Page : public QTextDocument
	{
		QVariant loadResource(int, const QUrl&) override { return {}; }
	};
}

bool ChatExport::WritePdf(const QList<Part>& parts, const QString& path)
{
	Page doc;
	doc.setDefaultFont(QFont("Yu Gothic UI", 10));
	doc.setDocumentMargin(0);
	QTextCursor at(&doc);
	bool first{ true };
	for (const Part& p : parts)
	{
		QTextBlockFormat block;
		block.setTopMargin(p.kind == Kind::Head ? 16 : 5);
		QTextCharFormat text;
		text.setFont(doc.defaultFont());
		text.setForeground(QColor(p.kind == Kind::Info ? "#666666" : p.kind == Kind::Head ? "#1f4e9e" : "#111111"));
		if (p.kind == Kind::Title) text.setFontPointSize(16);
		if (p.kind == Kind::Head) text.setFontPointSize(11.5);
		if (p.kind == Kind::Title || p.kind == Kind::Head) text.setFontWeight(QFont::Bold);
		if (p.kind == Kind::Info) text.setFontPointSize(9);
		if (p.kind == Kind::Head) block.setPageBreakPolicy(QTextFormat::PageBreak_Auto);
		at.movePosition(QTextCursor::End);
		if (first) { at.setBlockFormat(block); at.setCharFormat(text); first = false; }
		else at.insertBlock(block, text);
		if (p.kind == Kind::Markdown) at.insertMarkdown(SanitizeMarkdownForQt(p.text));
		else at.insertText(p.text, text);
	}

	for (QTextFrame* frame : doc.rootFrame()->childFrames())
		if (auto* table{ qobject_cast<QTextTable*>(frame) })
		{
			QTextTableFormat t{ table->format() };
			t.setBorder(1);
			t.setBorderStyle(QTextFrameFormat::BorderStyle_Solid);
			t.setBorderBrush(QColor("#999999"));
			t.setBorderCollapse(true);
			table->setFormat(t);
		}

	QSaveFile file(path);   // an existing file is replaced only by a complete one
	if (!file.open(QIODevice::WriteOnly)) return false;
	{
		QPdfWriter pdf(&file);
		pdf.setPageSize(QPageSize(QPageSize::A4));
		pdf.setPageMargins(QMarginsF(0, 0, 0, 0));   // print() adds 2 cm on every side and the page number
		pdf.setTitle(parts.isEmpty() ? QString() : parts.first().text);
		doc.print(&pdf);
	}
	return file.commit();
}
