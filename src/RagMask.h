#pragma once
#include <QList>
#include <QRegularExpression>
#include <QString>
#include <QStringList>

// 墨消し: hides the texts the user marked. They are marked in the rendered view, so the stored Markdown can hold the same
// text with ** marks, links, line breaks, table bars or a page mark in between: both sides are compared without them.
// Same rule as local_mcp/RagServer/RagMask.cs (what the AI gets); RagMaskTest checks them.
namespace RagMask
{
	// Parts of the Markdown that the reader does not see as text.
	inline const QRegularExpression& HiddenRx()
	{
		static const QRegularExpression rx{ QStringLiteral(
			R"(<!--[\s\S]*?-->)"                                       // page marks
			R"(|^[ \t]*(?:```|~~~).*$)"                                // code fences
			R"(|^[ \t]*\|?[ \t]*:?-{3,}:?[ \t]*(?:\|[ \t]*:?-{3,}:?[ \t]*)*\|?[ \t]*\r?$)"   // table separators, rules
			R"(|^[ \t]*(?:>[ \t]*)*(?:[-*+]|[0-9]{1,3}[.)])[ \t]+)"    // list markers
			R"rx(|\(p\.[0-9]{1,5}\))rx"                                // page marks as the preview shows them
			R"rx(|(?<=\])\([^)\r\n]*\))rx"),                           // link addresses
			QRegularExpression::MultilineOption };
		return rx;
	}

	inline const QRegularExpression& PageRx()
	{
		static const QRegularExpression rx{ QStringLiteral(R"rx(\(p\.[0-9]{1,5}\))rx") };
		return rx;
	}

	inline bool IsMark(QChar c)
	{
		static const QString marks{ QStringLiteral("*_`~#>|\\[]<") };
		const char16_t u{ c.unicode() };
		return c.isSpace() || marks.contains(c) || u == 0xFDD0 || u == 0xFDD1 || u == 0xFFFC || u == 0x200B || u == 0xFEFF;
	}

	struct Range { qsizetype from, to; };

	inline QList<Range> Find(const QString& text, const QRegularExpression& rx)
	{
		QList<Range> out;
		for (auto it{ rx.globalMatch(text) }; it.hasNext();)
		{
			const auto m{ it.next() };
			out.append({ m.capturedStart(), m.capturedEnd() });
		}
		return out;
	}

	// The text without layout; at[i] = position of character i in the original.
	inline QString Plain(const QString& text, const QList<Range>& hidden, QList<qsizetype>& at)
	{
		QString out;
		at.clear();
		qsizetype next{ 0 };
		for (qsizetype i{ 0 }; i < text.size(); i++)
		{
			while (next < hidden.size() && hidden[next].to <= i) next++;
			if (next < hidden.size() && hidden[next].from <= i) { i = hidden[next].to - 1; continue; }
			if (IsMark(text[i])) continue;
			if (text[i] == u'&')   // the reader sees "&", the stored Markdown can hold "&amp;"
			{
				static const QRegularExpression entity{ QStringLiteral("&(?:(amp)|(quot)|(apos|#39)|(lt|gt|nbsp));") };
				const auto e{ entity.match(text, i, QRegularExpression::NormalMatch, QRegularExpression::AnchorAtOffsetMatchOption) };
				if (e.hasMatch())
				{
					if (!e.hasCaptured(4))   // < > and the space are left out like other marks
					{
						out += e.hasCaptured(1) ? u'&' : e.hasCaptured(2) ? u'"' : u'\'';
						at.append(i);
					}
					i += e.capturedLength() - 1;
					continue;
				}
			}
			out += text[i];
			at.append(i);
		}
		return out;
	}

	// piece: the text is cut out of a longer one, so it can hold only a part of a hidden text.
	inline QString Apply(QString text, const QStringList& secrets, bool piece)
	{
		if (text.isEmpty() || secrets.isEmpty()) return text;
		QList<bool> hide(text.size(), false);
		const QList<Range> hidden{ Find(text, HiddenRx()) };
		QList<qsizetype> at, unused;
		const QString plain{ Plain(text, hidden, at) };
		auto cover = [&](qsizetype from, qsizetype n) { for (qsizetype k{ 0 }; k < n; k++) hide[at[from + k]] = true; };

		for (const QString& s : secrets)
		{
			if (s.isEmpty()) continue;
			for (qsizetype i{ text.indexOf(s) }; i >= 0; i = text.indexOf(s, i + 1))
				for (qsizetype k{ 0 }; k < s.size(); k++) hide[i + k] = true;

			const QString p{ Plain(s, Find(s, PageRx()), unused) };
			if (p.size() < 2) continue;
			for (qsizetype i{ plain.indexOf(p) }; i >= 0; i = plain.indexOf(p, i + 1)) cover(i, p.size());

			if (!piece) continue;
			// It can start or end in the middle of the hidden text, or lie inside it.
			const qsizetype least{ p.size() <= 6 ? 2 : 4 };
			if (plain.size() >= least && plain.size() < p.size() && p.contains(plain)) cover(0, plain.size());
			for (qsizetype n{ qMin(p.size() - 1, plain.size()) }; n >= least; n--)
				if (plain.startsWith(QStringView(p).right(n))) { cover(0, n); break; }
			for (qsizetype n{ qMin(p.size() - 1, plain.size()) }; n >= least; n--)
				if (plain.endsWith(QStringView(p).left(n))) { cover(plain.size() - n, n); break; }
		}

		// The address of a link whose text is hidden can tell the same (mailto:…).
		for (const Range& r : hidden)
		{
			if (text[r.from] != u'(' || r.from == 0 || text[r.from - 1] != u']') continue;
			bool any{ false };
			for (qsizetype i{ r.from - 2 }; i >= 0 && text[i] != u'[' && text[i] != u'\n' && !any; i--) any = hide[i];
			if (any) for (qsizetype i{ r.from + 1 }; i < r.to - 1; i++) hide[i] = true;
		}

		for (qsizetype i{ 0 }; i < text.size(); i++)
			if (hide[i] && text[i] != u'\n' && text[i] != u'\r') text[i] = QChar(0x25A0);
		return text;
	}
}
