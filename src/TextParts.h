#pragma once
#include <QByteArray>
#include <QString>
#include <QStringList>

// Cuts a long text into parts of at most maxBytes (UTF-8), between lines where possible. Joined, they are the text again.
inline QStringList SplitByBytes(const QString& text, qsizetype maxBytes)
{
	QStringList parts;
	QString part;
	qsizetype used{ 0 };
	auto add = [&](const QString& piece)
		{
			const qsizetype size{ piece.toUtf8().size() };
			if (used > 0 && used + size > maxBytes)
			{
				parts << part;
				part.clear();
				used = 0;
			}
			part += piece;
			used += size;
		};
	for (qsizetype from{ 0 }; from < text.size();)
	{
		const qsizetype nl{ text.indexOf('\n', from) };
		const QString line{ text.mid(from, nl < 0 ? -1 : nl + 1 - from) };
		from += line.size();
		if (line.toUtf8().size() <= maxBytes) { add(line); continue; }
		// one line longer than a part: cut inside it, never within a character
		for (qsizetype i{ 0 }; i < line.size();)
		{
			qsizetype n{ std::min<qsizetype>(std::max<qsizetype>(1, maxBytes / 4), line.size() - i) };
			if (i + n < line.size() && line[i + n - 1].isHighSurrogate()) n++;
			add(line.mid(i, n));
			i += n;
		}
	}
	if (!part.isEmpty()) parts << part;
	return parts;
}
