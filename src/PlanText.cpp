#include "PlanText.h"
#include "I18n.h"
#include "PlanSummary.h"

using namespace PlanText;

bool PlanText::CanRun(const QJsonObject& plan)
{
	return plan.value("can_execute").toBool()
		|| (plan.value("blocked_reasons").toArray().isEmpty() && plan.value("actionable_count").toInt() > 0
			&& plan.value("all_items").isArray());
}

QString PlanText::Name(const QJsonObject& plan)
{
	const QString act{ plan.value("action").toString(plan.value("operation_type").toString()) };
	return act == "copy" ? I18n::T("コピー計画")
		: act == "move" ? I18n::T("移動計画")
		: act == "create_folder" ? I18n::T("フォルダ作成計画")
		: act == "rename" ? I18n::T("名前変更計画")
		: act == "recycle" ? I18n::T("ごみ箱へ移動計画")
		: act == "archive" ? I18n::T("ZIP 圧縮計画")
		: act == "extract" ? I18n::T("ZIP 展開計画") : I18n::T("操作計画");
}

QString PlanText::ChatAnswer(const QJsonObject& plan, bool english, const QJsonObject* listing, const QString& home)
{
	const QString act{ plan.value("action").toString(plan.value("operation_type").toString()) };
	const QString actJp{ Name(plan) };
	const QString actEn{ act == "copy" ? "copy plan"
		: act == "move" ? "move plan"
		: act == "create_folder" ? "folder creation plan"
		: act == "rename" ? "rename plan"
		: act == "recycle" ? "Recycle Bin plan"
		: act == "archive" ? "ZIP archive plan"
		: act == "extract" ? "ZIP extraction plan" : "operation plan" };
	const bool canExec{ CanRun(plan) };
	const int totalFiles{ plan.value("total_files").toInt(plan.value("actionable_count").toInt()) };
	const int totalItems{ plan.value("total_planned_items").toInt((int)plan.value("items").toArray().size()) };
	const QString sizeStr{ plan.value("total_size_display").toString() };

	QStringList lines;
	if (canExec)
	{
		const int count{ totalFiles > 0 ? totalFiles : totalItems };
		QString head{ english
			? QString("Created a **%1** (**%2 item%3**").arg(actEn).arg(count).arg(count == 1 ? "" : "s")
			: QString(I18n::T("**%1**を作成しました（対象: **%2 件**")).arg(actJp).arg(count) };
		if (!sizeStr.isEmpty() && totalFiles > 0)
			head += english ? QString(", **%1** total").arg(sizeStr) : QString(I18n::T("・合計 **%1**")).arg(sizeStr);
		head += english ? ")." : "）。";
		lines << head;
		// say what goes where (written by the app from the plan, never by the AI).
		lines << PlanSummary::DestinationLines(plan, english, home);
	}
	else
	{
		// BUG-06: say WHY — no match, blocked items (with reasons) or everything skipped.
		const QJsonArray planItems{ plan.value("items").toArray() };
		const int blockedCount{ plan.value("blocked_count").toInt() };
		const int skippedCount{ plan.value("skipped_count").toInt() };
		const int actionable{ plan.value("actionable_count").toInt() };
		const QJsonArray planBlocked{ plan.value("blocked_reasons").toArray() };
		auto topReasons = [&](const QString& status) {
			QStringList out;
			for (const QJsonValue& iv : planItems)
			{
				const QJsonObject io{ iv.toObject() };
				if (io.value("status").toString() != status) continue;
				const QString r{ io.value("reason").toString().trimmed() };
				if (!r.isEmpty() && !out.contains(r)) out << r;
				if (out.size() >= 3) break;
			}
			return out;
		};
		if (totalItems == 0 && planBlocked.isEmpty())
		{
			lines << (english ? QString("No matching items were found, so the **%1** is empty.").arg(actEn)
							  : QString(I18n::T("一致する項目が見つからなかったため、**%1**は空です。")).arg(actJp));
		}
		else if (blockedCount == 0 && planBlocked.isEmpty() && actionable == 0 && skippedCount > 0)
		{
			lines << (english ? QString("Nothing to do: all **%1** item(s) were skipped.").arg(skippedCount)
							  : QString(I18n::T("実行する項目がありません（**%1 件**すべてスキップされました）。")).arg(skippedCount));
			for (const QString& r : topReasons("skip")) lines << "- " + r;
		}
		else
		{
			// the real reasons and what to do next (no generic "safety limit or conflict" line).
			lines << (english ? QString("The **%1** can't run yet:").arg(actEn)
							  : QString(I18n::T("**%1**はまだ実行できません:")).arg(actJp));
			QStringList allReasons;
			for (const QJsonValue& bv : planBlocked)
				if (!bv.toString().trimmed().isEmpty()) { lines << "- " + bv.toString().trimmed(); allReasons << bv.toString(); }
			if (blockedCount > 0)
			{
				lines << (english ? QString("- **%1** item(s) blocked:").arg(blockedCount)
								  : QString(I18n::T("- ブロックされた項目: **%1 件**")).arg(blockedCount));
				for (const QString& r : topReasons("blocked")) { lines << "  - " + r; allReasons << r; }
			}
			if (skippedCount > 0)
				lines << (english ? QString("- %1 item(s) skipped.").arg(skippedCount)
								  : QString(I18n::T("- スキップ: %1 件")).arg(skippedCount));
			lines << (english ? QString("**What you can do:**") : QString(I18n::T("**次にできること:**")));
			for (const QString& step : PlanSummary::NextSteps(allReasons, english)) lines << "- " + step;
		}
	}

	for (const QJsonValue& w : plan.value("warnings").toArray())
		if (const QString note{ w.toString().trimmed() }; !note.isEmpty()) lines << "- " + note;

	// 4.1: the instant summary replaces the model's answer, so say what this plan does NOT cover: loose files
	// still in the folder the user had listed (this turn or an earlier one), and how many folders stay as they are.
	// Only applies to move/copy organization plans (never recycle/rename/archive/extract).
	if (canExec && listing && (act == "move" || act == "copy"))
	{
		{
			const PlanSummary::Leftovers left{ PlanSummary::Compute(listing->value("items").toArray(), plan) };
			QStringList leftFiles;
			for (const QString& n : left.files) leftFiles << "`" + n + "`";
			const int leftFolders{ left.folders };
			if (!leftFiles.isEmpty() || leftFolders > 0)
			{
				const QString folder{ listing->value("listed_folder").toString() };
				QString more{ leftFiles.size() > 15 ? (english ? QString(" … and %1 more").arg(leftFiles.size() - 15) : QString(I18n::T(" … ほか %1 件")).arg(leftFiles.size() - 15)) : QString() };
				if (leftFiles.size() > 15) leftFiles = leftFiles.mid(0, 15);
				lines << (english ? QString("\n**Not in this plan** (still in `%1`):").arg(folder)
					: QString(I18n::T("\n**この計画に含まれていないもの**（`%1` に残るもの）:")).arg(folder));
				if (!leftFiles.isEmpty())
					lines << (english ? "- Loose files: " : I18n::T("- ファイル: ")) + leftFiles.join(", ") + more;
				if (leftFolders > 0)
					lines << (english ? QString("- %1 folder(s) are left as they are.").arg(leftFolders)
						: QString(I18n::T("- フォルダ %1 個はそのままです。")).arg(leftFolders));
			}
		}
	}

	lines << (canExec
		? (english
			? I18n::T("\nPlease review the table below, then press **✓ Execute**.")
			: I18n::T("\n下のテーブルで内容をご確認のうえ、「**✓ 実行する**」ボタンを押してください。"))
		: act == "recycle"
			? (english
				? "\nPlease review the blocked reason above, or handle protected folders directly in File Explorer."
				: I18n::T("\n上記のブロック理由をご確認のうえ、保護対象フォルダはエクスプローラーから直接操作してください。"))
			: (act == "rename" || act == "create_folder")
				? (english
					? "\nPlease adjust the target or name and try again."
					: I18n::T("\n対象や名前を見直してもう一度お試しください。"))
				: (english
					? "\nPlease narrow the conditions or choose another destination and try again."
					: I18n::T("\n条件を絞り込むか、保存先を変更してもう一度お試しください。")));
	return lines.join("\n");
}

QString PlanText::ButtonAnswer(const QJsonObject& plan, bool en, const QString& intro, const QString& home)
{
	const QString act{ plan.value("action").toString(plan.value("operation_type").toString()) };
	const bool canExec{ CanRun(plan) };
	const int totalFiles{ plan.value("total_files").toInt() };
	const int n{ totalFiles > 0 ? totalFiles : plan.value("actionable_count").toInt(plan.value("total_planned_items").toInt()) };
	const QString sizeStr{ plan.value("total_size_display").toString() };
	const QString actEn{ act == "move" ? "move plan" : act == "copy" ? "copy plan" : act == "recycle" ? "Recycle Bin plan" : "plan" };
	const QString actJp{ act == "move" ? I18n::T("ファイル移動計画") : act == "copy" ? I18n::T("ファイルコピー計画") : act == "recycle" ? I18n::T("ごみ箱へ移動する計画") : I18n::T("操作計画") };
	if (canExec)
	{
		const QString sizePartEn{ !sizeStr.isEmpty() && totalFiles > 0 ? QString(", **%1** total").arg(sizeStr) : QString() };
		const QString sizePartJp{ !sizeStr.isEmpty() && totalFiles > 0 ? QString(I18n::T("・合計 **%1**")).arg(sizeStr) : QString() };
		QString answer{ en
			? QString("Created a **%1** (**%2 item%3**%4). Please review the table below, then press **✓ Execute**.")
				.arg(actEn).arg(n).arg(n == 1 ? "" : "s").arg(sizePartEn)
			: QString(I18n::T("**%1**を作成しました（対象: **%2 件**%3）。下のテーブルで内容をご確認のうえ、「**✓ 実行する**」ボタンを押してください。"))
				.arg(actJp).arg(n).arg(sizePartJp) };
		// what goes where, from the plan itself.
		const QStringList dest{ PlanSummary::DestinationLines(plan, en, home) };
		if (!dest.isEmpty()) answer += "\n\n" + dest.join("\n");
		return intro.isEmpty() ? answer : intro + "\n\n" + answer;   // fix D
	}
	else
	{
		QStringList lines;
		lines << (en
			? QString("The **%1** cannot be executed as is; see the table below for blocked or skipped items.").arg(actEn)
			: QString(I18n::T("**%1**はこのままでは実行できません。下のテーブルでブロック／スキップされた項目をご確認ください。")).arg(actJp));
		for (const QJsonValue& bv : plan.value("blocked_reasons").toArray())
			if (!bv.toString().trimmed().isEmpty()) lines << "- " + bv.toString().trimmed();
		QStringList itemReasons;
		for (const QJsonValue& iv : plan.value("items").toArray())
		{
			const QJsonObject io{ iv.toObject() };
			if (io.value("status").toString() != "blocked") continue;
			const QString r{ io.value("reason").toString().trimmed() };
			if (!r.isEmpty() && !itemReasons.contains(r)) itemReasons << r;
			if (itemReasons.size() >= 3) break;
		}
		for (const QString& r : itemReasons) lines << "- " + r;
		// what to do next.
		QStringList allReasons{ itemReasons };
		for (const QJsonValue& bv : plan.value("blocked_reasons").toArray()) allReasons << bv.toString();
		lines << (en ? QString("**What you can do:**") : QString(I18n::T("**次にできること:**")));
		for (const QString& step : PlanSummary::NextSteps(allReasons, en)) lines << "- " + step;
		return (intro.isEmpty() ? QString() : intro + "\n\n") + lines.join("\n");
	}
}
