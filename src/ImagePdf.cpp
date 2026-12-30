#include "ImagePdf.h"
#include "I18n.h"

#include <QDir>
#include <QImage>
#include <QPageLayout>
#include <QPageSize>
#include <QPainter>
#include <QPdfWriter>
#include <algorithm>
#include <Windows.h>
#include <wincodec.h>
#include <wrl/client.h>

using Microsoft::WRL::ComPtr;

namespace
{
	constexpr double Dpi{ 300.0 };         // DrawingOcr draws a page at 300 dpi: one picture pixel stays one pixel
	constexpr UINT MaxSide{ 10000 };       // A3 at 600 dpi
	constexpr UINT MaxFrames{ 200 };

	// How the camera was held (EXIF 274; TIFF keeps it one level higher): turn clockwise first, then mirror left-right.
	struct Turning { int angle{ 0 }; bool mirror{ false }; };

	Turning Upright(IWICBitmapFrameDecode* frame)
	{
		static constexpr Turning ByExif[]{ {}, {}, { 0, true }, { 180, false }, { 180, true }, { 90, true }, { 90, false }, { 270, true }, { 270, false } };
		ComPtr<IWICMetadataQueryReader> meta;
		if (FAILED(frame->GetMetadataQueryReader(&meta))) return {};
		for (const wchar_t* key : { L"/app1/ifd/{ushort=274}", L"/ifd/{ushort=274}" })
		{
			PROPVARIANT v;
			PropVariantInit(&v);
			const int exif{ SUCCEEDED(meta->GetMetadataByName(key, &v)) && v.vt == VT_UI2 ? v.uiVal : 0 };
			PropVariantClear(&v);
			if (exif >= 1 && exif <= 8) return ByExif[exif];
		}
		return {};
	}

	bool ReadFrame(IWICImagingFactory* wic, IWICBitmapDecoder* decoder, UINT index, QImage& out, UINT maxSide = MaxSide, QSize* original = nullptr)
	{
		ComPtr<IWICBitmapFrameDecode> frame;
		if (FAILED(decoder->GetFrame(index, &frame))) return false;
		ComPtr<IWICBitmapSource> src{ frame };
		UINT w{ 0 }, h{ 0 };
		if (FAILED(src->GetSize(&w, &h)) || w == 0 || h == 0) return false;
		const Turning turn{ Upright(frame.Get()) };
		if (original) *original = turn.angle % 180 ? QSize((int)h, (int)w) : QSize((int)w, (int)h);
		if (const UINT side{ std::max(w, h) }; side > maxSide)
		{
			const double f{ (double)maxSide / side };
			ComPtr<IWICBitmapScaler> scaler;
			if (FAILED(wic->CreateBitmapScaler(&scaler))
				|| FAILED(scaler->Initialize(src.Get(), std::max(1u, (UINT)(w * f)), std::max(1u, (UINT)(h * f)), WICBitmapInterpolationModeFant))) return false;
			src = scaler;
		}
		ComPtr<IWICFormatConverter> bgra;
		if (FAILED(wic->CreateFormatConverter(&bgra))
			|| FAILED(bgra->Initialize(src.Get(), GUID_WICPixelFormat32bppBGRA, WICBitmapDitherTypeNone, nullptr, 0, WICBitmapPaletteTypeCustom))) return false;
		if (FAILED(bgra->GetSize(&w, &h))) return false;
		QImage pixels((int)w, (int)h, QImage::Format_ARGB32);
		if (pixels.isNull() || FAILED(bgra->CopyPixels(nullptr, (UINT)pixels.bytesPerLine(), (UINT)pixels.sizeInBytes(), pixels.bits()))) return false;

		if (turn.angle) pixels = pixels.transformed(QTransform().rotate(turn.angle));
		if (turn.mirror) pixels = pixels.flipped(Qt::Horizontal);
		if (pixels.isNull()) return false;   // no memory for the turned one
		out = QImage(pixels.size(), QImage::Format_RGB32);
		if (out.isNull()) return false;
		out.fill(Qt::white);   // a transparent picture is read on white
		QPainter(&out).drawImage(0, 0, pixels);
		return true;
	}

	bool Convert(const QString& imagePath, const QString& pdfPath)
	{
		ComPtr<IWICImagingFactory> wic;
		ComPtr<IWICBitmapDecoder> decoder;
		UINT count{ 0 };
		if (FAILED(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&wic)))
			|| FAILED(wic->CreateDecoderFromFilename((LPCWSTR)QDir::toNativeSeparators(imagePath).utf16(), nullptr, GENERIC_READ, WICDecodeMetadataCacheOnDemand, &decoder))
			|| FAILED(decoder->GetFrameCount(&count)) || count == 0) return false;
		GUID format{};
		(void)decoder->GetContainerFormat(&format);
		count = format == GUID_ContainerFormatTiff ? std::min(count, MaxFrames) : 1;   // the other frames of a GIF are the animation

		QPdfWriter pdf(pdfPath);
		pdf.setResolution((int)Dpi);
		QPainter painter;
		for (UINT i{ 0 }; i < count; i++)
		{
			QImage img;
			if (!ReadFrame(wic.Get(), decoder.Get(), i, img)) return false;
			const QSizeF points(img.width() * 72.0 / Dpi, img.height() * 72.0 / Dpi);
			pdf.setPageLayout(QPageLayout(QPageSize(points, QPageSize::Point, {}, QPageSize::ExactMatch), QPageLayout::Portrait, {}));
			if (i == 0 ? !painter.begin(&pdf) : !pdf.newPage()) return false;
			painter.drawImage(QRectF(0, 0, img.width(), img.height()), img);
		}
		return painter.end();
	}
}

bool ReadPicture(const QString& imagePath, int maxSide, QImage& out, QSize& original)
{
	const HRESULT com{ CoInitializeEx(nullptr, COINIT_MULTITHREADED) };
	bool ok{ false };
	{
		ComPtr<IWICImagingFactory> wic;
		ComPtr<IWICBitmapDecoder> decoder;
		ok = SUCCEEDED(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&wic)))
			&& SUCCEEDED(wic->CreateDecoderFromFilename((LPCWSTR)QDir::toNativeSeparators(imagePath).utf16(), nullptr, GENERIC_READ, WICDecodeMetadataCacheOnDemand, &decoder))
			&& ReadFrame(wic.Get(), decoder.Get(), 0, out, (UINT)maxSide, &original);
	}
	if (SUCCEEDED(com)) CoUninitialize();
	return ok;
}

bool ImageToPdf(const QString& imagePath, const QString& pdfPath, QString& error)
{
	const HRESULT com{ CoInitializeEx(nullptr, COINIT_MULTITHREADED) };
	const bool ok{ Convert(imagePath, pdfPath) };
	if (SUCCEEDED(com)) CoUninitialize();
	if (!ok) error = I18n::T("この画像を開けません。ファイルが壊れているか、Windows が読めない形式です。\nJPEG または PNG で保存し直してからお試しください。");
	return ok;
}
