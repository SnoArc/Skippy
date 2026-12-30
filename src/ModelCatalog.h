#pragma once
// The models each AI offers. The lists come from the AIs themselves (Google: `agy models`, Claude: the CLI's start
// message) and are kept in the settings, so new models appear without a new Skippy. The built-in lists are only used
// until the first answer.

#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QList>
#include <QRegularExpression>
#include <QSettings>
#include <QString>
#include <QStringList>
#include <QVersionNumber>
#include <algorithm>

namespace ModelCatalog
{
	struct Info
	{
		QString id;            // what is sent: Claude = alias ("opus" is always the newest Opus), Google = id without effort
		QString name;          // as the AI calls it
		QString note;          // its one-line description
		QStringList efforts;   // empty = no effort choice
		bool operator==(const Info&) const = default;
	};

	inline const QStringList& EffortOrder()
	{
		static const QStringList order{ "none", "minimal", "low", "medium", "high", "xhigh", "max" };
		return order;
	}

	inline QList<Info> Builtin(const QString& provider)
	{
		const QStringList upToXhigh{ "low", "medium", "high", "xhigh" };
		const QStringList upToMax{ "low", "medium", "high", "xhigh", "max" };
		if (provider == "claude")
			return { { "sonnet", "Sonnet", {}, upToMax }, { "haiku", "Haiku", {}, upToMax }, { "opus", "Opus", {}, upToMax } };
		if (provider == "google")
			return { { "gemini-4-hydrogen", "Gemini Hydrogen", {}, upToXhigh }, { "gemini-4-neon", "Gemini Neon", {}, upToXhigh },
				{ "gemini-4-carbon", "Gemini Carbon", {}, { "low", "medium", "high" } } };
		return {};
	}

	// Splits "gemini-4-neon-xhigh" into the model and its effort (empty when there is none).
	inline QString SplitEffort(const QString& id, QString* effort = nullptr)
	{
		static const QRegularExpression re{ R"(^(.+)-(none|minimal|low|medium|high|xhigh|max)$)" };
		const auto m{ re.match(id) };
		if (effort) *effort = m.hasMatch() ? m.captured(2) : QString();
		return m.hasMatch() ? m.captured(1) : id;
	}

	// `agy models`: one "id<TAB>Name (Effort)" line per model and effort.
	inline QList<Info> ParseGoogle(const QString& out)
	{
		static const QRegularExpression line{ R"(^([A-Za-z0-9][\w.\-]*)\t+(\S.*)$)" };
		static const QRegularExpression effortText{ R"(\s*\([^()]*\)\s*$)" };
		QList<Info> list;
		for (const QString& raw : out.split('\n'))
		{
			const auto m{ line.match(raw.trimmed()) };
			// Orchestrators start several working agents; Skippy only wants one text answer.
			if (!m.hasMatch() || m.captured(1).contains("orchestrator", Qt::CaseInsensitive)) continue;
			QString effort;
			const QString id{ SplitEffort(m.captured(1), &effort) };
			auto it{ std::find_if(list.begin(), list.end(), [&](const Info& x) { return x.id == id; }) };
			if (it == list.end())
			{
				QString name{ m.captured(2).trimmed() };
				if (!effort.isEmpty()) name.remove(effortText);
				list.append({ id, name, {}, {} });
				it = list.end() - 1;
			}
			if (!effort.isEmpty() && !it->efforts.contains(effort)) it->efforts << effort;
		}
		for (Info& x : list)
			std::sort(x.efforts.begin(), x.efforts.end(), [](const QString& a, const QString& b) { return EffortOrder().indexOf(a) < EffortOrder().indexOf(b); });
		return list;
	}

	// The "models" of the Claude CLI's initialize answer. Only the family aliases (opus, sonnet, …) are listed: each is the
	// newest of its family. Older versions, "default" and long-context variants ("sonnet[1m]") are left out.
	inline QList<Info> ParseClaude(const QJsonArray& models)
	{
		QList<Info> aliases, all;
		for (const QJsonValue& v : models)
		{
			const QJsonObject o{ v.toObject() };
			const QString id{ o.value("value").toString() };
			if (id.isEmpty() || id == "default" || id.contains('[')) continue;
			Info x{ id, o.value("displayName").toString(id), o.value("description").toString(), {} };
			for (const QJsonValue& e : o.value("supportedEffortLevels").toArray()) x.efforts << e.toString();
			all.append(x);
			if (!id.startsWith("claude-")) aliases.append(x);
		}
		return aliases.isEmpty() ? all : aliases;
	}

	// The Claude CLI only knows the models of its own time, and nothing updates it when only Skippy uses it. New versions
	// come out almost daily, so an update is offered only when the installed one is two weeks old. installed = the text of
	// `claude --version`, newest = the published version number.
	inline constexpr int ClaudeUpdateDays{ 14 };
	inline bool ClaudeUpdateDue(const QString& installed, const QString& newest, qint64 ageDays)
	{
		const QVersionNumber have{ QVersionNumber::fromString(installed.trimmed()) }, now{ QVersionNumber::fromString(newest.trimmed()) };
		return have.segmentCount() >= 3 && now.segmentCount() >= 3 && now > have && ageDays >= ClaudeUpdateDays;
	}

	inline QJsonArray ToJson(const QList<Info>& list)
	{
		QJsonArray a;
		for (const Info& x : list)
			a.append(QJsonObject{ { "id", x.id }, { "name", x.name }, { "note", x.note }, { "efforts", QJsonArray::fromStringList(x.efforts) } });
		return a;
	}

	inline QList<Info> List(const QString& provider)
	{
		QList<Info> list;
		for (const QJsonValue& v : QJsonDocument::fromJson(QSettings().value("models_" + provider).toByteArray()).array())
		{
			const QJsonObject o{ v.toObject() };
			Info x{ o.value("id").toString(), o.value("name").toString(), o.value("note").toString(), {} };
			for (const QJsonValue& e : o.value("efforts").toArray()) x.efforts << e.toString();
			if (!x.id.isEmpty()) list.append(x);
		}
		return list.isEmpty() ? Builtin(provider) : list;
	}

	// Keeps a fresh list; an empty one (no network, unknown format) never replaces the last good list. True = changed.
	inline bool Save(const QString& provider, const QList<Info>& list)
	{
		if (list.isEmpty() || list == List(provider)) return false;
		QSettings().setValue("models_" + provider, QJsonDocument(ToJson(list)).toJson(QJsonDocument::Compact));
		return true;
	}

	// The model family: "claude-opus-5-5" / "opus" -> opus, "gemini-4-neon" -> neon.
	inline QString Family(const QString& provider, const QString& id)
	{
		if (provider != "google" && provider != "claude") return id.toLower();
		static const QRegularExpression word{ R"([a-z]{3,})", QRegularExpression::CaseInsensitiveOption };
		QString last{ id.toLower() };
		for (auto it{ word.globalMatch(SplitEffort(id)) }; it.hasNext(); ) last = it.next().captured(0).toLower();
		return last;
	}

	// The listed model for a saved or requested id: itself, else the same family (a newer version), else the default.
	inline Info Resolve(const QString& provider, const QString& id, const QList<Info>& list)
	{
		if (list.isEmpty()) return { id, id, {}, {} };
		const QString base{ provider == "google" ? SplitEffort(id) : id };
		for (const Info& x : list) if (x.id == base) return x;
		if (!base.isEmpty())
			for (const Info& x : list) if (Family(provider, x.id) == Family(provider, base)) return x;
		const QString def{ provider == "google" ? "hydrogen" : "sonnet" };
		for (const Info& x : list) if (Family(provider, x.id) == def) return x;
		return list.first();
	}
	inline Info Resolve(const QString& provider, const QString& id) { return Resolve(provider, id, List(provider)); }

	// The wanted effort, or the nearest lower one the model has (else its lowest). No wish = its highest.
	inline QString EffortFor(const Info& model, const QString& wanted)
	{
		if (model.efforts.isEmpty() || model.efforts.contains(wanted)) return model.efforts.isEmpty() ? QString() : wanted;
		if (wanted.isEmpty()) return model.efforts.last();
		QString best{ model.efforts.first() };
		for (const QString& e : model.efforts)
			if (EffortOrder().indexOf(e) <= EffortOrder().indexOf(wanted)) best = e;
		return best;
	}
}
