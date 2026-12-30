#pragma once
#include <QHash>
#include <QList>
#include <QObject>
#include <QProcess>

class QThread;

// Reads a file into text. PDFs and pictures: DrawingOcr.exe (text layer + PaddleOCR ONNX), page by page in reading order.
// Word, Excel and text files: RagServer.exe extract, the same reader as the knowledge base.
class DocReader : public QObject
{
	Q_OBJECT
public:
	explicit DocReader(QObject* parent = nullptr);
	~DocReader() override;

	void Read(const QString& path, const QString& drawingOcrExe);
	void Cancel();
	void SetForceOcr(bool on) { m_forceOcr = on; }

	static bool CanRead(const QString& path);
	static QString FileFilter();   // for the file dialog

	struct Result
	{
		QString file;
		QString cachePath;   // DrawingOcr's result file; empty for Word, Excel and text
		int pages{ 0 };      // 0: the file has no pages
		int ocrPages{ 0 };
		int lines{ 0 };
		QString text;
	};
	static bool FromJson(const QString& jsonPath, Result& out, QString& error);
	static bool FromExtract(const QByteArray& output, Result& out, QString& error);

signals:
	void Progress(const QString& text);
	void Done(const DocReader::Result& result);
	void Failed(const QString& error);

private:
	void StartOcr(const QString& pdfPath);
	void StartExtract();
	void RemovePicturePdf();

	QProcess m_proc;
	QThread* m_convert{};       // picture → PDF, the one still wanted
	QHash<QThread*, QString> m_threads;   // all that still run, and the PDF each one writes
	int m_run{ 0 };             // counts Read and Cancel: a late report of an earlier program is not about this file
	QString m_path, m_exe, m_json, m_picturePdf;
	QByteArray m_buf;
	bool m_forceOcr{ false };
	bool m_extract{ false };    // RagServer is running, not DrawingOcr
};
