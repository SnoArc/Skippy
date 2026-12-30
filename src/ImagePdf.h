#pragma once
#include <QSize>
#include <QString>

class QImage;

// Puts a picture (every page of a TIFF) into a PDF, one picture per page, because DrawingOcr reads PDFs only.
// Reads what Windows can read (JPEG, PNG, BMP, TIFF, GIF, HEIC / WebP when installed) and turns phone photos upright.
// Can run in any thread. False with error: the file cannot be opened as a picture.
bool ImageToPdf(const QString& imagePath, const QString& pdfPath, QString& error);

// The first picture of the file, upright, its longest side at most maxSide. original: its size before that, upright.
bool ReadPicture(const QString& imagePath, int maxSide, QImage& out, QSize& original);
