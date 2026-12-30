#pragma once
#include <QImage>
#include <QString>

// What the preview beside the results shows of one file. Nothing is changed, and nothing is sent anywhere.
struct FilePreview
{
	enum class Kind { Nothing, Picture, Text, Document };   // Document: Word / Excel, read by DocReader

	Kind kind{ Kind::Nothing };
	QImage image;      // a picture, a PDF page, or what Explorer shows for the file (icon = true: only its symbol)
	QSize size;        // of the original picture
	bool icon{ false };
	int page{ 0 }, pages{ 0 };   // PDF: from 0
	QString text;
	bool cut{ false };           // only the beginning
	QString note;                // why there is nothing to see

	// Can take seconds: not on the window's thread. side: the longest side of the picture in pixels.
	static FilePreview Load(const QString& path, int page, int side);
	static bool OnlyInCloud(const QString& path);   // opening it would download it
	// The text in a picture or on the first page of a PDF, read by Windows on this PC. Empty: none, or no language for it. Not on the window's thread.
	static QString Recognize(const QString& path);
	static constexpr qint64 MaxText{ 64 * 1024 };
	static QString DecodeText(const QByteArray& start, bool& isText);   // MaxText bytes: more may follow
};
