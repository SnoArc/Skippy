#pragma once
// what a plan leaves out of a folder the user had listed. Header-only so PlanSummaryTest can check it.
#include <QDir>
#include <QRegularExpression>
#include <algorithm>
#include <QMap>
#include <QFileInfo>
#include <QJsonArray>
#include <QJsonObject>
#include <QSet>
#include <QStringList>

namespace PlanSummary
{
	struct Leftovers
	{
		QStringList files;   // names of loose files still in the folder and not in the plan
		int folders{ 0 };    // folders still in the folder (a move plan of loose files leaves them as they are)
	};

	// listingItems: rows of a list_folder result (path, name, is_folder). plan: the plan JSON (items / all_items with
	// "source" or compact "s"). Rows already gone from disk (moved by an earlier plan) are skipped.
	// Returns empty when the plan does not touch any item from listingItems (unrelated folder) or when an item
	// in the plan is an ancestor of the listed items (e.g. moving/recycling the listed folder itself).
	inline Leftovers Compute(const QJsonArray& listingItems, const QJsonObject& plan)
	{
		QSet<QString> inPlan;
		QStringList inPlanPrefixes;
		for (const char* key : { "all_items", "items" })
			for (const QJsonValue& v : plan.value(key).toArray())
			{
				const QJsonObject o{ v.toObject() };
				QString s{ QDir::toNativeSeparators(o.value("source").toString(o.value("s").toString())).toLower() };
				while (s.size() > 3 && s.endsWith('\\')) s.chop(1);
				if (!s.isEmpty() && !inPlan.contains(s))
				{
					inPlan.insert(s);
					inPlanPrefixes << (s.endsWith('\\') ? s : s + '\\');
				}
			}
		if (inPlan.isEmpty()) return {};

		bool anyDirectMatch{ false };
		Leftovers r;
		for (const QJsonValue& v : listingItems)
		{
			const QJsonObject o{ v.toObject() };
			QString path{ QDir::toNativeSeparators(o.value("path").toString()) };
			while (path.size() > 3 && path.endsWith('\\')) path.chop(1);
			if (path.isEmpty()) continue;
			const QString lower{ path.toLower() };
			if (inPlan.contains(lower))
			{
				anyDirectMatch = true;
				continue;
			}
			bool coveredByAncestor{ false };
			for (const QString& pref : inPlanPrefixes)
			{
				if (lower.startsWith(pref)) { coveredByAncestor = true; break; }
			}
			if (coveredByAncestor) continue;
			if (!QFileInfo::exists(path)) continue;
			const QString name{ o.value("name").toString(QFileInfo(path).fileName()) };
			if (name.compare("desktop.ini", Qt::CaseInsensitive) == 0) continue;
			if (o.value("is_folder").toBool()) r.folders++;
			else r.files << name;
		}
		if (!anyDirectMatch) return {};
		return r;
	}
}

namespace PlanSummary
{
	// plan answers said only "Created a move plan (1 item)". These lines say what goes where, written by
	// the app from the plan itself (never by the AI): one line per destination folder (largest first, at most maxLines),
	// then what was left out and why. homeDir is shown as "~". Recycle plans group by the folder the items come from.
	inline QStringList DestinationLines(const QJsonObject& plan, bool english, const QString& homeDir = QString(), int maxLines = 5)
	{
		struct Group { int files{ 0 }; int folders{ 0 }; QMap<QString, int> exts; QMap<QString, int> from; };
		QMap<QString, Group> groups;
		QMap<QString, int> leftOut;   // reason -> count
		int leftOutTotal{ 0 };
		const QString op{ plan.value("operation_type").toString(plan.value("action").toString()) };
		const bool fromSource{ op == "recycle" };
		const QString home{ QDir::toNativeSeparators(homeDir).toLower() };
		auto shortPath = [&](QString path) {
			path = QDir::toNativeSeparators(path);
			if (!home.isEmpty() && path.toLower().startsWith(home + "\\")) path = "~" + path.mid(home.size());
			return path;
		};
		const QJsonArray all{ plan.value("all_items").toArray() };
		const bool compact{ !all.isEmpty() };
		for (const QJsonValue& v : compact ? all : plan.value("items").toArray())
		{
			const QJsonObject o{ v.toObject() };
			const QString st{ o.value(compact ? "st" : "status").toString() };
			if (st != "ok")
			{
				const QString r{ o.value(compact ? "r" : "reason").toString().trimmed() };
				leftOut[r.isEmpty() ? QString("-") : r.left(120)]++;
				leftOutTotal++;
				continue;
			}
			const QString src{ o.value(compact ? "s" : "source").toString() };
			const QString dst{ o.value(compact ? "d" : "destination").toString() };
			const QString key{ QFileInfo(QDir::fromNativeSeparators(fromSource || dst.isEmpty() ? src : dst)).path() };
			if (key.isEmpty() || key == ".") continue;
			Group& g{ groups[key] };
			if (!fromSource && !src.isEmpty()) g.from[QFileInfo(QDir::fromNativeSeparators(src)).path()]++;   // fix C: where they come from
			if (o.value("dir").toBool() || o.value("is_folder").toBool()) g.folders++;
			else
			{
				g.files++;
				const QString ext{ QFileInfo(src).suffix().toUpper() };
				g.exts[ext.isEmpty() ? QString("-") : ext]++;
			}
		}
		QList<QPair<QString, Group>> ordered;
		for (auto it{ groups.begin() }; it != groups.end(); ++it) ordered.append({ it.key(), it.value() });
		std::sort(ordered.begin(), ordered.end(), [](const auto& a, const auto& b) {
			return a.second.files + a.second.folders > b.second.files + b.second.folders; });
		QStringList lines;
		// More files than are listed (a plan of a reloaded chat): counting the listed rows gave wrong numbers (100 of 569),
		// so only the folder that all listed files share is named.
		if (!compact && !fromSource && plan.value("items_truncated").toBool())
		{
			QString root;
			for (const auto& g : ordered)
			{
				const QString dir{ QDir::toNativeSeparators(g.first) };
				if (root.isEmpty()) root = dir;
				while (!root.isEmpty() && !(dir + "\\").startsWith(root + "\\", Qt::CaseInsensitive))
					root = root.left(std::max<qsizetype>(0, root.lastIndexOf('\\')));
			}
			if (!root.isEmpty()) lines << QString(english ? "- Saved in `%1`." : "- 保存先: `%1`").arg(shortPath(root));
			ordered.clear();
		}
		const QString arrow{ fromSource ? (english ? QString(" from ") : QString(" ← ")) : QString(" → ") };
		for (int i{ 0 }; i < ordered.size() && i < maxLines; i++)
		{
			const Group& g{ ordered[i].second };
			QList<QPair<QString, int>> ex;
			for (auto e{ g.exts.begin() }; e != g.exts.end(); ++e) ex.append({ e.key(), e.value() });
			std::sort(ex.begin(), ex.end(), [](const auto& a, const auto& b) { return a.second > b.second; });
			QStringList exParts;
			for (int k{ 0 }; k < ex.size() && k < 3; k++) exParts << QString("%1 %2").arg(ex[k].first).arg(ex[k].second);
			QStringList what;
			if (g.files > 0) what << (english ? QString("%1 file%2").arg(g.files).arg(g.files == 1 ? "" : "s") : QString("%1 ファイル").arg(g.files));
			if (g.folders > 0) what << (english ? QString("%1 folder%2").arg(g.folders).arg(g.folders == 1 ? "" : "s") : QString("%1 フォルダ").arg(g.folders));
			QString line{ "- " + what.join(english ? ", " : "・") };
			if (!exParts.isEmpty() && g.files > 0) line += english ? " (" + exParts.join(", ") + ")" : "（" + exParts.join("・") + "）";
			// Fix C: say where the files come from, so a plan that breaks up a folder is visible before Execute.
			if (g.from.size() == 1) line += ": `" + shortPath(g.from.firstKey()) + "`";
			else if (g.from.size() > 1)
			{
				QString top; int topN{ 0 };
				for (auto f{ g.from.begin() }; f != g.from.end(); ++f) if (f.value() > topN) { top = f.key(); topN = f.value(); }
				line += english ? QString(" from %1 folders (most from `%2`)").arg(g.from.size()).arg(shortPath(top))
								: QString("（%1 か所から。主に `%2`）").arg(g.from.size()).arg(shortPath(top));
			}
			line += arrow + "`" + shortPath(ordered[i].first) + "`";
			lines << line;
		}
		if (ordered.size() > maxLines)
		{
			int rest{ 0 };
			for (int i{ maxLines }; i < ordered.size(); i++) rest += ordered[i].second.files + ordered[i].second.folders;
			lines << (english ? QString("- and %1 more folder(s) (%2 items)").arg(ordered.size() - maxLines).arg(rest)
							  : QString("- ほか %1 フォルダ（%2 件）").arg(ordered.size() - maxLines).arg(rest));
		}
		if (leftOutTotal > 0)
		{
			QList<QPair<QString, int>> rs;
			for (auto it{ leftOut.begin() }; it != leftOut.end(); ++it) rs.append({ it.key(), it.value() });
			std::sort(rs.begin(), rs.end(), [](const auto& a, const auto& b) { return a.second > b.second; });
			lines << (english ? QString("- Not included: %1 item(s)").arg(leftOutTotal) : QString("- 対象外: %1 件").arg(leftOutTotal));
			for (int k{ 0 }; k < rs.size() && k < 3; k++)
				if (rs[k].first != "-") lines << QString("  - %1 × %2").arg(rs[k].second).arg(rs[k].first);
		}
		return lines;
	}
}

namespace PlanSummary
{
	// a blocked plan must say what the user can do next. One concrete step per kind of reason
	// (at most 3), matched on the server's Japanese / English reason text.
	inline QStringList NextSteps(const QStringList& reasons, bool english)
	{
		struct Rule { const char* match; const char* en; const char* jp; };
		static const Rule rules[] = {
			{ "存在しません|does not exist|not found|見つかりません", "Choose a folder that exists (one new folder level is created automatically).", "存在するフォルダを指定してください（新しいフォルダは 1 階層まで自動作成されます）。" },
			{ "ビルド出力|build output|allow_build_outputs", "If this build output can be rebuilt, say \"yes, recycle the build output\".", "再ビルドできる出力なら「ビルド出力を削除してよい」と伝えてください。" },
			{ "スクリプト群|script folder", "Move the whole script folder instead of single files.", "個別ファイルではなく、スクリプトのフォルダごと移動してください。" },
			{ "OneDrive|クラウド|cloud", "Copy instead of move, so the cloud copy stays.", "移動ではなくコピーにしてください（クラウド側が残ります）。" },
			{ "プロジェクト|project|アプリ|app|ゲーム|game|toolchain|ツールチェーン", "Leave project / app folders as they are, or move the whole project folder.", "プロジェクトやアプリのフォルダはそのままにするか、フォルダごと移動してください。" },
			{ "非公開|private", "Private folders are never touched; pick files outside them.", "非公開フォルダは対象外です。その外のファイルを選んでください。" },
			{ "上限|limit|too many|多すぎ", "Narrow it down: one folder or one file type at a time.", "対象を絞ってください（フォルダや種類を 1 つずつ）。" },
			{ "既に|already|同じ|same", "Nothing to change for those: they are already in place.", "それらは既に整理済みのため変更不要です。" },
		};
		QStringList out;
		QSet<int> used;
		for (const QString& r : reasons)
			for (int i{ 0 }; i < int(sizeof(rules) / sizeof(rules[0])); i++)
			{
				if (used.contains(i)) continue;
				if (QRegularExpression(QString::fromUtf8(rules[i].match), QRegularExpression::CaseInsensitiveOption).match(r).hasMatch())
				{
					used.insert(i);
					out << QString::fromUtf8(english ? rules[i].en : rules[i].jp);
					break;
				}
			}
		if (out.isEmpty())
			out << (english ? QString("Choose another destination, or narrow the folder or file types.")
							: QString::fromUtf8("保存先を変えるか、対象のフォルダや種類を絞ってください。"));
		while (out.size() > 3) out.removeLast();
		return out;
	}
}
