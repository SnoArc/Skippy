#include "DocReader.h"
#include "AppConfig.h"
#include "I18n.h"
#include "ImagePdf.h"

#include <QDateTime>
#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QProcessEnvironment>
#include <QRegularExpression>
#include <QThread>
#include <QUuid>
#include <algorithm>
#include <cmath>
#include <memory>

namespace
{
	const QStringList Pictures{ "jpg", "jpeg", "png", "bmp", "tif", "tiff", "gif", "webp", "heic" };
	const QStringList Office{ "xlsx", "xlsm", "xls", "docx", "docm" };
	const QStringList Texts{ "txt", "md", "csv", "json", "html", "htm" };

	QString Suffix(const QString& path) { return QFileInfo(path).suffix().toLower(); }
	QString Patterns(const QStringList& suffixes) { return "*." + suffixes.join(" *."); }
}

bool DocReader::CanRead(const QString& path)
{
	const QString s{ Suffix(path) };
	return s == "pdf" || Pictures.contains(s) || Office.contains(s) || Texts.contains(s);
}

QString DocReader::FileFilter()
{
	return I18n::T("読める資料") + " (*.pdf " + Patterns(Office) + " " + Patterns(Pictures) + " " + Patterns(Texts) + ");;PDF (*.pdf);;"
		+ "Excel / Word (" + Patterns(Office) + ");;" + I18n::T("画像") + " (" + Patterns(Pictures) + ");;"
		+ I18n::T("テキスト") + " (" + Patterns(Texts) + ")";
}

DocReader::DocReader(QObject* parent) : QObject(parent)
{
	connect(&m_proc, &QProcess::readyReadStandardOutput, this, [this]
		{
			m_buf += m_proc.readAllStandardOutput();
			if (m_extract) return;   // one JSON, read when it is finished
			int nl;
			while ((nl = m_buf.indexOf('\n')) >= 0)
			{
				QString line{ QString::fromUtf8(m_buf.left(nl)).trimmed() };
				m_buf.remove(0, nl + 1);
				static const QRegularExpression page{ R"(^Page (\d+)/(\d+):)" };
				QRegularExpressionMatch m{ page.match(line) };
				if (m.hasMatch())
				{
					QString how{ line.contains("text layer") && !line.contains("rendering") ? I18n::T("文字データ") : "OCR" };
					emit Progress(QString(I18n::T("%1/%2 ページを読み込み中（%3）…")).arg(m.captured(1), m.captured(2), how));
				}
				else if (line.startsWith("OCR models loaded")) emit Progress(I18n::T("文字の読み取りを準備中…"));
			}
		});
	connect(&m_proc, &QProcess::finished, this, [this](int code, QProcess::ExitStatus st)
		{
			const bool picture{ !m_picturePdf.isEmpty() };
			RemovePicturePdf();
			Result r;
			QString err;
			if (m_extract)
			{
				if (!FromExtract(m_buf + m_proc.readAllStandardOutput(), r, err))
				{
					emit Failed(err.isEmpty() ? QString(I18n::T("ファイルを読み込めませんでした（コード %1）。")).arg(code)
						+ "\n" + QString::fromUtf8(m_proc.readAllStandardError()).trimmed().right(400) : err);
					return;
				}
				r.file = QFileInfo(m_path).fileName();
				emit Done(r);
				return;
			}
			if (st != QProcess::NormalExit || code != 0)
			{
				err = QString::fromUtf8(m_proc.readAllStandardError()).trimmed().right(600);
				emit Failed(QString(I18n::T("ファイルを読み込めませんでした（コード %1）。")).arg(code) + (err.isEmpty() ? QString() : "\n" + err));
				return;
			}
			if (!FromJson(m_json, r, err))
			{
				QFile::remove(m_json);
				emit Failed(err + (picture ? I18n::T("\n画像は、写っている文字だけを読み取ります。") : QString()));
				return;
			}
			r.file = QFileInfo(m_path).fileName();
			r.cachePath = QFileInfo(m_json).absoluteFilePath();
			emit Done(r);
		});
	connect(&m_proc, &QProcess::errorOccurred, this, [this](QProcess::ProcessError e)
		{
			if (e != QProcess::FailedToStart) return;
			const QString why{ m_extract ? AppConfig::RagStartError(m_proc.program(), m_proc.errorString())
				: I18n::T("PDF・画像を読むプログラム（DrawingOcr.exe）を起動できません。「設定」の「PDF OCR ツール」を確認してください。\n") + m_proc.errorString() };
			QMetaObject::invokeMethod(this, [this, why, run = m_run]
				{
					if (run != m_run) return;
					RemovePicturePdf();
					emit Failed(why);
				}, Qt::QueuedConnection);
		});
}

DocReader::~DocReader()
{
	Cancel();
	for (auto it{ m_threads.cbegin() }; it != m_threads.cend(); ++it)
	{
		it.key()->wait();   // a second at most
		delete it.key();
		QFile::remove(*it);
	}
}

void DocReader::Read(const QString& path, const QString& exe)
{
	Cancel();
	m_path = path;
	m_exe = exe;
	m_buf.clear();
	const QString kind{ Suffix(path) };
	if (!CanRead(path))
	{
		emit Failed(kind == "doc" ? I18n::T("古い Word 形式（.doc）は読めません。Word で開き、「.docx」として保存し直してください。")
			: QString(I18n::T("この形式のファイルは読めません（.%1）。\n読める形式: PDF、Excel、Word（.docx）、画像、テキスト")).arg(kind));
		return;
	}
	if (Office.contains(kind) || Texts.contains(kind)) { StartExtract(); return; }
	if (exe.isEmpty() || !QFileInfo::exists(exe))
	{
		emit Failed(I18n::T("PDF・画像を読むプログラム（DrawingOcr.exe）が見つかりません。「設定」の「PDF OCR ツール」を確認してください。"));
		return;
	}
	if (!Pictures.contains(kind)) { StartOcr(path); return; }

	emit Progress(I18n::T("画像を開いています…"));
	const QString pdf{ QDir::tempPath() + "/skippy_img_" + QUuid::createUuid().toString(QUuid::Id128) + ".pdf" };
	auto error{ std::make_shared<QString>() };
	QThread* thread{ QThread::create([path, pdf, error] { ImageToPdf(path, pdf, *error); }) };
	m_convert = thread;
	m_threads.insert(thread, pdf);
	connect(thread, &QThread::finished, this, [this, thread, pdf, error]
		{
			m_threads.remove(thread);
			thread->deleteLater();
			if (m_convert != thread) { QFile::remove(pdf); return; }   // cancelled meanwhile
			m_convert = nullptr;
			m_picturePdf = pdf;
			if (error->isEmpty()) { StartOcr(pdf); return; }
			RemovePicturePdf();
			emit Failed(*error);
		});
	thread->start();
}

void DocReader::StartOcr(const QString& pdfPath)
{
	m_extract = false;
	QString dir{ AppConfig::AppDataDir() + "/docs" };
	QDir().mkpath(dir);
	m_json = dir + QString("/%1_%2.ocr.json").arg(QFileInfo(m_path).completeBaseName().left(40)).arg(QDateTime::currentMSecsSinceEpoch());
	m_proc.setWorkingDirectory(QFileInfo(m_exe).absolutePath());
	QStringList args{ QDir::toNativeSeparators(pdfPath), "--out", QDir::toNativeSeparators(m_json) };
	if (m_forceOcr) args << "--force-ocr";
	m_proc.start(m_exe, args);
	emit Progress(I18n::T("ファイルを開いています…"));
}

void DocReader::StartExtract()
{
	m_extract = true;
	m_json.clear();
	const QString exe{ AppConfig::RagServerExe() };
	QProcessEnvironment env{ QProcessEnvironment::systemEnvironment() };
	env.insert("PRAG_LANG", I18n::English() ? "en" : "ja");
	m_proc.setProcessEnvironment(env);
	m_proc.setWorkingDirectory(QFileInfo(exe).absolutePath());
	m_proc.start(exe, { "extract", "--file", QDir::toNativeSeparators(m_path) });
	emit Progress(I18n::T("ファイルを開いています…"));
}

void DocReader::RemovePicturePdf()
{
	if (!m_picturePdf.isEmpty()) QFile::remove(m_picturePdf);
	m_picturePdf.clear();
}

void DocReader::Cancel()
{
	m_run++;
	m_convert = nullptr;   // the thread ends by itself and its PDF is removed
	if (m_proc.state() != QProcess::NotRunning)
	{
		m_proc.blockSignals(true);
		m_proc.kill();
		m_proc.waitForFinished(1500);
		m_proc.blockSignals(false);
		if (!m_json.isEmpty()) QFile::remove(m_json);
	}
	RemovePicturePdf();
}

bool DocReader::FromExtract(const QByteArray& output, Result& r, QString& error)
{
	const int start{ (int)output.lastIndexOf("\n{") };
	const QJsonObject o{ QJsonDocument::fromJson(output.mid(start < 0 ? output.indexOf('{') : start + 1)).object() };
	if (!o.value("ok").toBool())
	{
		static const QRegularExpression type{ R"(^\w+Exception: )" };   // the reason only
		error = o.value("error").toString().remove(type);
		return false;
	}
	r.text = o.value("markdown").toString().trimmed();
	if (r.text.isEmpty())
	{
		error = I18n::T("このファイルから文字を取り出せませんでした。");
		return false;
	}
	r.lines = (int)r.text.count('\n') + 1;
	return true;
}

bool DocReader::FromJson(const QString& jsonPath, Result& r, QString& error)
{
	QFile f(jsonPath);
	if (!f.open(QIODevice::ReadOnly))
	{
		error = I18n::T("読み取り結果を開けません: ") + jsonPath;
		return false;
	}
	QJsonObject doc{ QJsonDocument::fromJson(f.readAll()).object() };
	if (!doc.value("pages").isArray())   // cut off or damaged: not the same as "no text"
	{
		error = I18n::T("読み取り結果が壊れています。もう一度お試しください: ") + jsonPath;
		return false;
	}
	r.pages = doc.value("page_count").toInt();
	int totalLines{ 0 };
	for (const QJsonValue& pv : doc.value("pages").toArray())
	{
		QJsonObject p{ pv.toObject() };
		QString src{ p.value("source").toString() };
		struct L { double x0, y0, x1, y1; QString t; };
		QList<L> ls;
		for (const QJsonValue& lv : p.value("lines").toArray())
		{
			QJsonObject l{ lv.toObject() };
			QJsonArray b{ l.value("bbox_pt").toArray() };
			QString t{ l.value("text").toString().trimmed() };
			if (t.isEmpty() || b.size() < 4) continue;
			ls.append({ b[0].toDouble(), b[1].toDouble(), b[2].toDouble(), b[3].toDouble(), t });
		}
		std::sort(ls.begin(), ls.end(), [](const L& a, const L& b) { return (a.y0 + a.y1) < (b.y0 + b.y1); });
		QStringList rows;
		QList<L> row;
		auto flush = [&]
			{
				if (row.isEmpty()) return;
				std::sort(row.begin(), row.end(), [](const L& a, const L& b) { return a.x0 < b.x0; });
				QStringList parts;
				for (const L& l : row) parts << l.t;
				rows << parts.join("  ");
				row.clear();
			};
		for (const L& l : ls)
		{
			if (!row.isEmpty())
			{
				const L& f0{ row.first() };
				double h{ std::max(4.0, std::min(f0.y1 - f0.y0, l.y1 - l.y0)) };
				if (std::abs((l.y0 + l.y1) / 2 - (f0.y0 + f0.y1) / 2) > 0.6 * h) flush();
			}
			row.append(l);
		}
		flush();
		QString label{ src == "pdf_text" ? "text" : src == "ocr" ? "OCR" : "text+OCR" };
		if (src != "pdf_text") r.ocrPages++;
		totalLines += (int)ls.size();
		r.lines += (int)ls.size();
		r.text += QString("=== p.%1 (%2) ===\n%3\n\n").arg(p.value("page").toInt()).arg(label, rows.join('\n'));
	}
	if (totalLines == 0)
	{
		error = I18n::T("このファイルから文字を取り出せませんでした。");
		return false;
	}
	return true;
}
