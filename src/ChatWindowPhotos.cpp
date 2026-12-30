// ChatWindow: "/photos" (photos into folders by date). "/similar" is a tool turn like "/dupes" (ChatWindowCommands.cpp).
#include "ChatWindow.h"
#include "I18n.h"
#include "PhotosDialog.h"

#include <QDir>
#include <QLocale>
#include <QMessageBox>

void ChatWindow::OpenPhotos(const QString& folder)
{
	if (Busy()) { QMessageBox::information(this, I18n::T("写真を撮影日で整理"), I18n::T("別の処理を実行中です。終わってからもう一度お試しください。")); return; }
	PhotosDialog dlg(folder, this);
	if (dlg.exec() != QDialog::Accepted) return;
	const QJsonObject args{ dlg.Arguments() };
	StartPlanTurn(QString(I18n::T("（写真）%1 の写真を撮影日で %2 に整理する計画")).arg(args.value("folder").toString(), args.value("destination").toString()),
		I18n::T("写真の撮影日を調べています…"), "plan_photos", args);
}

// What the plan of "/photos" is based on: the first lines of its answer.
QString ChatWindow::PhotosSummary(const QJsonObject& photos)
{
	const QLocale l;
	auto n = [&](const char* key) { return photos.value(key).toInteger(); };
	QStringList lines;
	if (n("files") > 0)
	{
		QStringList from;
		if (n("from_camera")) from << QString(I18n::T("カメラの記録 %1 件")).arg(l.toString(n("from_camera")));
		if (n("from_name")) from << QString(I18n::T("名前の中の日付 %1 件")).arg(l.toString(n("from_name")));
		if (n("from_file_date")) from << QString(I18n::T("ファイルの日付 %1 件（保存した日のことがあります）")).arg(l.toString(n("from_file_date")));
		lines << QString(I18n::T("**%1 件**の写真と動画を **%2 個**のフォルダに分けます。日付のもと: %3。")).arg(l.toString(n("files")), l.toString(n("folders")), from.join(I18n::T("、")));
	}
	else lines << I18n::T("整理する写真はありませんでした。");
	if (n("not_in_this_plan")) lines << QString(I18n::T("1 回の上限のため、残りの %1 件は入っていません。実行してから、もう一度「/写真」を使ってください。")).arg(l.toString(n("not_in_this_plan")));
	if (n("already_there")) lines << QString(I18n::T("%1 件は、もう正しいフォルダにあります。")).arg(l.toString(n("already_there")));
	if (n("skipped_cloud_only")) lines << QString(I18n::T("クラウドにだけある %1 件は、ダウンロードが必要なので入れていません。")).arg(l.toString(n("skipped_cloud_only")));
	if (const qint64 kept{ n("skipped_never_organize") + n("skipped_project_or_app") })
		lines << QString(I18n::T("整理しないフォルダ、プロジェクト、アプリの中の %1 件は入れていません。")).arg(l.toString(kept));
	return lines.join("\n\n");
}
