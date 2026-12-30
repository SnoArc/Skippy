#include <windows.h>
#include <shcore.h>
#include <shobjidl.h>
#include <winrt/Windows.Data.Pdf.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.Globalization.h>
#include <winrt/Windows.Graphics.Imaging.h>
#include <winrt/Windows.Media.Ocr.h>
#include <winrt/Windows.Storage.Streams.h>

#include "FilePreview.h"
#include "I18n.h"
#include "ImagePdf.h"

#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QStringDecoder>
#include <algorithm>

namespace
{
	constexpr int MaxNames{ 200 };

	const wchar_t* Native(const QString& nativePath) { return reinterpret_cast<const wchar_t*>(nativePath.utf16()); }

	struct Com   // each load runs in a thread of its own
	{
		HRESULT hr;
		explicit Com(DWORD model) : hr(CoInitializeEx(nullptr, model)) {}
		~Com() { if (SUCCEEDED(hr)) CoUninitialize(); }
	};

	void PdfPage(const QString& path, int page, int side, FilePreview& out)
	{
		namespace pdf = winrt::Windows::Data::Pdf;
		namespace streams = winrt::Windows::Storage::Streams;
		try
		{
			streams::IRandomAccessStream file{ nullptr };
			winrt::check_hresult(CreateRandomAccessStreamOnFile(Native(QDir::toNativeSeparators(path)), GENERIC_READ,
				winrt::guid_of<streams::IRandomAccessStream>(), winrt::put_abi(file)));
			const pdf::PdfDocument doc{ pdf::PdfDocument::LoadFromStreamAsync(file).get() };
			out.pages = (int)doc.PageCount();
			if (out.pages == 0) { out.note = I18n::T("ページがありません。"); return; }
			out.page = std::clamp(page, 0, out.pages - 1);
			const pdf::PdfPage p{ doc.GetPage((uint32_t)out.page) };
			const auto size{ p.Size() };
			const double f{ side / std::max(1.0, (double)std::max(size.Width, size.Height)) };
			pdf::PdfPageRenderOptions options;
			options.DestinationWidth(std::max(1u, (uint32_t)(size.Width * f)));
			options.DestinationHeight(std::max(1u, (uint32_t)(size.Height * f)));
			streams::InMemoryRandomAccessStream png;
			p.RenderToStreamAsync(png, options).get();
			const uint32_t bytes{ (uint32_t)png.Size() };
			streams::DataReader reader(png.GetInputStreamAt(0));
			reader.LoadAsync(bytes).get();
			QByteArray data((qsizetype)bytes, Qt::Uninitialized);
			reader.ReadBytes(winrt::array_view<uint8_t>(reinterpret_cast<uint8_t*>(data.data()), bytes));
			file.Close();
			const QImage img{ QImage::fromData(data) };
			if (img.isNull()) { out.note = I18n::T("このページを表示できません。"); return; }
			out.image = img;
			out.kind = FilePreview::Kind::Picture;
		}
		catch (const winrt::hresult_error& e)
		{
			out.pages = 0;
			out.note = e.code() == HRESULT_FROM_WIN32(ERROR_WRONG_PASSWORD) ? I18n::T("パスワード付きの PDF のため、表示できません。")
				: I18n::T("この PDF を開けません。壊れているか、別のアプリが使っています。");
		}
		catch (const std::exception&) { out.pages = 0; out.note = I18n::T("このページを表示できません。"); }   // no memory
	}

	// As Explorer shows it: the first picture of a video, a slide, or only the symbol of the file type.
	void FromExplorer(const QString& path, int side, FilePreview& out)
	{
		const Com com(COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE);
		IShellItemImageFactory* f{};
		if (FAILED(SHCreateItemFromParsingName(Native(QDir::toNativeSeparators(path)), nullptr, IID_PPV_ARGS(&f)))) return;
		HBITMAP bmp{};
		out.icon = FAILED(f->GetImage(SIZE{ side, side }, SIIGBF_THUMBNAILONLY, &bmp));
		if (out.icon && FAILED(f->GetImage(SIZE{ 128, 128 }, SIIGBF_ICONONLY, &bmp))) bmp = nullptr;
		if (bmp)
		{
			out.image = QImage::fromHBITMAP(bmp);
			DeleteObject(bmp);
			out.kind = FilePreview::Kind::Picture;
		}
		f->Release();
	}
}

bool FilePreview::OnlyInCloud(const QString& path)
{
	const DWORD a{ GetFileAttributesW(Native(QDir::toNativeSeparators(path))) };
	return a != INVALID_FILE_ATTRIBUTES && (a & (FILE_ATTRIBUTE_OFFLINE | FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS | FILE_ATTRIBUTE_RECALL_ON_OPEN));
}

// UTF-8 / UTF-16 with a mark, UTF-8, Shift_JIS, or the code page of this PC. Zero bytes: not a text.
QString FilePreview::DecodeText(const QByteArray& start, bool& isText)
{
	isText = true;
	if (const auto bom{ QStringConverter::encodingForData(start) }; bom)
		return QStringDecoder(*bom).decode(start);
	isText = !start.contains('\0');
	if (!isText) return {};
	QByteArray whole{ start };   // the last character can be cut in half, but only when the file goes on
	const bool more{ start.size() >= MaxText };
	for (int cut{ 0 }; cut < (more ? 4 : 1) && !whole.isEmpty(); cut++, whole.chop(1))
	{
		QStringDecoder utf8(QStringConverter::Utf8, QStringConverter::Flag::Stateless);
		if (const QString s{ utf8.decode(whole) }; !utf8.hasError()) return s;
	}
	whole = start;
	for (const auto& [page, strict] : { std::pair<UINT, bool>{ 932, true }, { 932, true }, { CP_ACP, false } })
	{
		const int n{ MultiByteToWideChar(page, strict ? MB_ERR_INVALID_CHARS : 0, whole.constData(), (int)whole.size(), nullptr, 0) };
		if (n <= 0) { if (more && whole.size() == start.size()) whole.chop(1); else whole = start; continue; }
		QString s(n, Qt::Uninitialized);
		MultiByteToWideChar(page, 0, whole.constData(), (int)whole.size(), reinterpret_cast<wchar_t*>(s.data()), n);
		return s;
	}
	return {};
}

QString FilePreview::Recognize(const QString& path)
{
	namespace ocr = winrt::Windows::Media::Ocr;
	namespace imaging = winrt::Windows::Graphics::Imaging;
	const FilePreview shown{ Load(path, 0, 2400) };
	if (shown.icon) return {};   // only the symbol of the file type: its letters are not the picture's
	const QImage img{ shown.image.convertToFormat(QImage::Format_Grayscale8) };
	if (img.width() < 40 || img.height() < 40) return {};
	const Com com(COINIT_MULTITHREADED);
	try
	{
		winrt::Windows::Storage::Streams::Buffer pixels((uint32_t)(img.width() * img.height()));
		for (int y{ 0 }; y < img.height(); y++) memcpy(pixels.data() + (size_t)y * img.width(), img.constScanLine(y), img.width());
		pixels.Length(pixels.Capacity());
		const auto bitmap{ imaging::SoftwareBitmap::CreateCopyFromBuffer(pixels, imaging::BitmapPixelFormat::Gray8, img.width(), img.height()) };
		// Every language Windows can read here; the one that finds the most letters is right.
		QString best;
		for (const auto& language : ocr::OcrEngine::AvailableRecognizerLanguages())
		{
			const auto engine{ ocr::OcrEngine::TryCreateFromLanguage(language) };
			if (!engine) continue;
			QStringList lines;
			for (const auto& line : engine.RecognizeAsync(bitmap).get().Lines()) lines << QString::fromWCharArray(line.Text().c_str(), line.Text().size());
			const QString text{ lines.join('\n').simplified() };
			auto letters = [](const QString& s) { return std::count_if(s.begin(), s.end(), [](QChar c) { return c.isLetterOrNumber(); }); };
			if (letters(text) > letters(best)) best = text;
		}
		return best;
	}
	catch (const winrt::hresult_error&) { return {}; }
	catch (const std::exception&) { return {}; }   // no memory
}

FilePreview FilePreview::Load(const QString& path, int page, int side)
{
	FilePreview out;
	const QFileInfo fi(path);
	if (!fi.exists()) { out.note = I18n::T("このファイルは、もうここにありません。"); return out; }
	if (fi.isDir())
	{
		QStringList names;
		for (const QFileInfo& f : QDir(path).entryInfoList(QDir::AllEntries | QDir::NoDotAndDotDot, QDir::DirsFirst | QDir::Name | QDir::IgnoreCase))
		{
			if (names.size() >= MaxNames) { out.cut = true; break; }
			names << (f.isDir() ? "📁 " : "") + f.fileName();
		}
		out.kind = Kind::Text;
		out.text = names.isEmpty() ? I18n::T("（空のフォルダ）") : names.join('\n');
		return out;
	}
	if (OnlyInCloud(path)) { out.note = I18n::T("このファイルはクラウドにだけあります。表示するとダウンロードされるため、開いていません。"); return out; }

	const QString s{ fi.suffix().toLower() };
	if (s == "pdf")
	{
		const Com com(COINIT_MULTITHREADED);
		PdfPage(path, page, side, out);
		return out;
	}
	static const QStringList pictures{ "jpg", "jpeg", "jpe", "jfif", "png", "bmp", "dib", "gif", "tif", "tiff", "webp", "heic", "heif", "avif", "ico", "jxr",
		"dng", "cr2", "cr3", "nef", "arw", "raf", "orf", "rw2" };
	if (pictures.contains(s))
	{
		if (ReadPicture(path, side, out.image, out.size)) { out.kind = Kind::Picture; return out; }
	}
	else if (s == "docx" || s == "docm" || s == "xlsx" || s == "xlsm" || s == "xls") { out.kind = Kind::Document; return out; }
	else
	{
		QFile f(path);
		if (!f.open(QIODevice::ReadOnly)) { out.note = I18n::T("このファイルを開けません。別のアプリが使っているか、権限がありません。"); return out; }
		const QByteArray start{ f.read(MaxText) };
		if (start.isEmpty()) { out.note = I18n::T("空のファイルです。"); return out; }
		bool isText{ false };
		const QString text{ DecodeText(start, isText) };
		if (isText && !start.startsWith("%!PS") && !start.startsWith("{\\rtf")) { out.kind = Kind::Text; out.text = text; out.cut = f.size() > MaxText; return out; }
	}
	FromExplorer(path, side, out);
	if (out.icon || out.image.isNull()) out.note = I18n::T("この形式の中身は表示できません。");
	return out;
}
