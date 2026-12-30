#include "LlmClient.h"
#include "PromptText.h"
#include "TextParts.h"
#include "ModelCatalog.h"
#include "I18n.h"
#include "AppConfig.h"

#include <QDateTime>
#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QSaveFile>
#include <QSettings>
#include <QStandardPaths>
#include <QTimer>
#include <QCoreApplication>
#ifdef Q_OS_WIN
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <winsock2.h>
#include <windows.h>
#endif

namespace
{
	// H16: two Skippy windows must not share temp files or the llama-server port.
	QString TempName(const QString& stem, int id, const QString& ext)
	{
		return QStandardPaths::writableLocation(QStandardPaths::TempLocation)
			+ QString("/skippy_%1_%2_%3.%4").arg(stem).arg(QCoreApplication::applicationPid()).arg(id).arg(ext);
	}

	int PickFreeLocalPort(int preferred)
	{
#ifdef Q_OS_WIN
		WSADATA wsa;
		if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) return preferred;
		int port{ preferred };
		auto tryBind = [](int p) -> int
			{
				SOCKET s{ socket(AF_INET, SOCK_STREAM, IPPROTO_TCP) };
				if (s == INVALID_SOCKET) return -1;
				sockaddr_in a{};
				a.sin_family = AF_INET;
				a.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
				a.sin_port = htons((u_short)p);
				int got{ -1 };
				if (bind(s, (sockaddr*)&a, sizeof(a)) == 0)
				{
					int len{ sizeof(a) };
					if (getsockname(s, (sockaddr*)&a, &len) == 0) got = ntohs(a.sin_port);
				}
				closesocket(s);
				return got;
			};
		if (tryBind(preferred) < 0)              // the usual port is taken (another Skippy): let Windows pick one
		{
			const int any{ tryBind(0) };
			if (any > 0) port = any;
		}
		WSACleanup();
		return port;
#else
		return preferred;
#endif
	}
}

namespace
{
	QString CliWorkDir()
	{
		QString dir{ AppConfig::AppDataDir() + "/claude_work" };
		QDir().mkpath(dir);
		return dir;
	}

	QString GoogleWorkDir()
	{
		QString dir{ AppConfig::AppDataDir() + "/google_work" };
		QDir().mkpath(dir);
		return dir;
	}

	// A2: agy is a coding agent: started plainly it reads and writes files and runs commands on this PC without asking,
	// which would bypass content-blind and plan approval. Skippy only wants text from it, so it runs
	//   1. as our own agent, which has no tools (agy refuses to start when this agent file is missing), and
	//   2. with deny rules for every kind of access, in case a later version adds a tool anyway.
	// OnGoogleOutput stops the run if it still reports a tool. Returns the extra arguments; empty = do not start.
	QStringList GoogleLockdownArgs(const QString& workDir)
	{
		auto save = [](const QString& path, const QByteArray& data)
			{
				if (QFile f(path); f.open(QIODevice::ReadOnly) && f.readAll() == data) return true;
				if (!QDir().mkpath(QFileInfo(path).absolutePath())) return false;
				QSaveFile f(path);
				return f.open(QIODevice::WriteOnly) && f.write(data) == data.size() && f.commit();
			};
		const QByteArray agent{
			"---\n"
			"name: skippy\n"
			"description: Text-only answers for a chat app. Has no tools.\n"
			"mainAgent: true\n"
			"subagent: false\n"
			"tools: []\n"
			"inheritMcp: false\n"
			"---\n\n"
			"# System\n\n"
			"Answer in text only and follow the instructions in the message exactly. When they ask for a JSON tool request, "
			"write that JSON as your answer: the app runs it and sends you the result.\n" };
		const QByteArray settings{ R"j({"agentMode":"","toolPermission":"strict","permissions":{"allow":[],"ask":[],"deny":[)j"
			R"j("command(*)","unsandboxed(*)","read_file(*)","write_file(*)","edit_file(*)","read_url(*)","execute_url(*)","mcp(*)"]}})j" };
		const QString settingsPath{ workDir + "/skippy-settings.json" };
		if (!save(workDir + "/.agents/agents/skippy.md", agent) || !save(settingsPath, settings)) return {};
		return { "--agent", "skippy", "--settings", QDir::toNativeSeparators(settingsPath), "--no-server" };
	}

	// "gemini-4-neon" + the wanted effort -> the id agy knows ("gemini-4-neon-high").
	QString ResolveGoogleModelId(const QString& baseModel, const QString& effort)
	{
		QString own;   // an id that already names its effort keeps it when no other is wanted
		ModelCatalog::SplitEffort(baseModel, &own);
		const ModelCatalog::Info m{ ModelCatalog::Resolve("google", baseModel) };
		const QString e{ ModelCatalog::EffortFor(m, effort.isEmpty() ? own : effort.trimmed().toLower()) };
		return e.isEmpty() ? m.id : m.id + "-" + e;
	}
}

LlmClient::LlmClient(QObject* parent) : QObject(parent) {}


QStringList LlmClient::Models(const QString& provider)
{
	if (provider == "llama") return LlamaModels();
	QStringList ids;
	for (const ModelCatalog::Info& m : ModelCatalog::List(provider)) ids << m.id;
	return ids;
}

QStringList LlmClient::Efforts(const QString& provider, const QString& model)
{
	if (provider == "llama") return { "fast", "think" };
	return ModelCatalog::Resolve(provider, model).efforts;
}

void LlmClient::FetchModels(const QString& provider, QObject* owner, const std::function<void(bool changed)>& done)
{
	const QString exe{ provider == "google" ? GoogleCli() : provider == "claude" ? ClaudeCli() : QString() };
	if (exe.isEmpty()) return;
	auto* p{ new QProcess(owner) };
	p->setProgram(exe);
	if (provider == "google") p->setArguments({ "models" });
	else
	{
		// The CLI answers "initialize" with its model list before any question: nothing is sent to a model.
		p->setArguments({ "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
			"--safe-mode", "--no-session-persistence", "--tools", "" });
		p->setWorkingDirectory(CliWorkDir());
		p->setProcessEnvironment(CliEnvironment());
		QObject::connect(p, &QProcess::started, p, [p]
			{ p->write("{\"type\":\"control_request\",\"request_id\":\"models\",\"request\":{\"subtype\":\"initialize\"}}\n"); });
		QObject::connect(p, &QProcess::readyReadStandardOutput, p, [p]
			{ if (p->peek(p->bytesAvailable()).contains("\"control_response\"")) p->closeWriteChannel(); });
	}
	// Context = owner: ~ChatWindow cuts these connections before it goes away.
	QObject::connect(p, &QProcess::finished, owner, [p, provider, done](int, QProcess::ExitStatus)
		{
			const QByteArray out{ p->readAllStandardOutput() };
			p->deleteLater();
			QList<ModelCatalog::Info> list;
			if (provider == "google") list = ModelCatalog::ParseGoogle(QString::fromUtf8(out));
			else
				for (const QByteArray& line : out.split('\n'))
				{
					const QJsonObject o{ QJsonDocument::fromJson(line).object() };
					if (o.value("type").toString() == "control_response")
						list = ModelCatalog::ParseClaude(o.value("response").toObject().value("response").toObject().value("models").toArray());
				}
			const bool changed{ ModelCatalog::Save(provider, list) };
			AppConfig::AppendNasDebugLog("MODELS", QString("%1: %2 models%3").arg(provider).arg(list.size()).arg(changed ? ", list updated" : ""));
			done(changed);
		});
	QObject::connect(p, &QProcess::errorOccurred, p, [p](QProcess::ProcessError e) { if (e == QProcess::FailedToStart) p->deleteLater(); });
	QTimer::singleShot(45000, p, [p] { p->kill(); });
	p->start();
}

QString LlmClient::EffortDisplayName(const QString& effort)
{
	if (effort == "fast") return I18n::T("高速 (思考オフ)");
	if (effort == "think") return I18n::T("思考オン");
	if (effort == "low") return I18n::T("推論: 低");
	if (effort == "high") return I18n::T("推論: 高");
	if (effort == "xhigh") return I18n::T("推論: 超高");
	if (effort == "max") return I18n::T("推論: 最大");
	return I18n::T("推論: 中");
}

QString LlmClient::ModelDisplayName(const QString& provider, const QString& apiModel)
{
	if (provider == "llama") return apiModel;
	const ModelCatalog::Info m{ ModelCatalog::Resolve(provider, apiModel) };
	const QString family{ ModelCatalog::Family(provider, m.id) };
	if (provider == "claude")
		return m.name + (family == "haiku" ? I18n::T(" (最速)") : family == "opus" ? I18n::T(" (高精度)")
			: family == "sonnet" ? I18n::T(" (標準)") : family == "fable" ? I18n::T(" (最上位)") : QString());
	return m.name + (family == "hydrogen" ? I18n::T(" (推奨)") : QString());
}

QString LlmClient::ClaudeCli()
{
	QString p{ QSettings().value("claudeCli").toString().trimmed() };
	if (!p.isEmpty() && QFileInfo::exists(p)) return p;
	QString local{ QDir::homePath() + "/.local/bin/claude.exe" };
	if (QFileInfo::exists(local)) return local;
	return QStandardPaths::findExecutable("claude");
}

QString LlmClient::GoogleCli()
{
	QString p{ QSettings().value("googleCli").toString().trimmed() };
	if (!p.isEmpty() && QFileInfo::exists(p)) return p;
	QString localAppData{ qEnvironmentVariable("LOCALAPPDATA") };
	if (!localAppData.isEmpty())
	{
		QString agy{ localAppData + "/agy/bin/agy.exe" };
		if (QFileInfo::exists(agy)) return QDir::toNativeSeparators(QFileInfo(agy).absoluteFilePath());
	}
	return QStandardPaths::findExecutable("agy");
}

QString LlmClient::LlamaServerExe()
{
	QString p{ QSettings().value("llamaServerExe").toString().trimmed() };
	if (!p.isEmpty() && QFileInfo::exists(p)) return p;
	const QString appDir{ QCoreApplication::applicationDirPath() };
	for (const QString& c : { appDir + "/llama-server/llama-server.exe", appDir + "/llama-server.exe",
		appDir + "/../../../tools/llama-server/llama-server.exe" })
		if (QFileInfo::exists(c)) return QDir::toNativeSeparators(QFileInfo(c).absoluteFilePath());
	return QStandardPaths::findExecutable("llama-server");
}

QString LlmClient::LlamaModelDir()
{
	QString d{ QSettings().value("llamaModelDir").toString().trimmed() };
	return d.isEmpty() ? QDir::homePath() + "/llm-models" : d;
}

QStringList LlmClient::LlamaModels()
{
	QStringList out;
	for (const QFileInfo& fi : QDir(LlamaModelDir()).entryInfoList({ "*.gguf" }, QDir::Files, QDir::Name))
		if (!fi.fileName().startsWith("mmproj", Qt::CaseInsensitive)) out << fi.completeBaseName();
	return out;
}

int LlmClient::LlamaIdleSeconds()
{
	int v{ QSettings().value("llamaIdleSeconds", 120).toInt() };
	return (v >= 10 && v <= 86400) ? v : 120;
}

int LlmClient::LlamaNumCtx()
{
	int v{ QSettings().value("llamaNumCtx", 12288).toInt() };
	return (v >= 2048 && v <= 131072) ? v : 12288;
}

QProcessEnvironment LlmClient::CliEnvironment()
{
	QProcessEnvironment env{ QProcessEnvironment::systemEnvironment() };
	env.remove("ANTHROPIC_API_KEY");
	env.remove("ANTHROPIC_AUTH_TOKEN");
	return env;
}

QString LlmClient::Transcript(const LlmRequest& req, bool withSystem)
{
	QString s;
	if (withSystem && !req.system.isEmpty())
		s += I18n::T("=== システム指示 ===\n") + req.system + "\n\n";
	if (!withSystem && req.messages.size() == 1) return req.messages.first().text;
	for (int i{ 0 }; i < req.messages.size(); i++)
	{
		const ChatMessage& m{ req.messages[i] };
		bool last{ i == req.messages.size() - 1 };
		s += (last && !withSystem ? QString(I18n::T("=== user（最新のメッセージ） ===\n")) : "=== " + m.role + " ===\n") + PromptText::OneMessage(m.text) + "\n\n";
	}
	s += withSystem
		? I18n::T("\n=== 指示 ===\n上記のシステム指示に厳密に従って、最後の user メッセージに回答してください。"
		  "JSON ブロック（```json ... ```）の出力が求められている場合は、形式どおりに出力してください。\n")
		: I18n::T("上記がこれまでの会話です。最後の user メッセージに回答してください。\n");
	return s;
}

#if !defined(NDEBUG) || defined(SKIPPY_DEV_TOOLS)
std::function<void(int, const LlmRequest&)> LlmClient::s_testSend;
#endif

void LlmClient::Send(int id, const LlmRequest& req)
{
#if !defined(NDEBUG) || defined(SKIPPY_DEV_TOOLS)
	if (s_testSend) { s_testSend(id, req); return; }
#endif
	const QString prov{ req.provider == "google" || req.provider == "llama" ? req.provider : QString("claude") };
	if (m_jobs.contains(id)) Cancel(id);
	m_jobs[id] = Job{};
	m_jobs[id].provider = prov;
	m_jobs[id].purpose = req.purpose;
	if (prov == "google") SendGoogle(id, req);
	else if (prov == "llama") SendLlama(id, req);
	else SendClaude(id, req);
}

void LlmClient::SendClaude(int id, const LlmRequest& req)
{
	QString exe{ ClaudeCli() };
	if (exe.isEmpty())
	{
		emit Failed(id, I18n::T("Claude Code CLI (claude.exe) が見つかりません。「設定」からパスを確認してください。"));
		Done(id);
		return;
	}

	const ModelCatalog::Info info{ ModelCatalog::Resolve("claude", req.model) };
	const QString model{ info.id }, effort{ req.effort.isEmpty() ? QString() : ModelCatalog::EffortFor(info, req.effort) };
	QString tmp{ QStandardPaths::writableLocation(QStandardPaths::TempLocation) };
	QString sysPath{ TempName("claude_sys", id, "txt") };
	QStringList args{ "-p", "--output-format", "stream-json", "--verbose", "--include-partial-messages",
		"--safe-mode", "--no-session-persistence", "--permission-prompts", "none",
		"--model", model, "--tools", "" };
	if (!effort.isEmpty()) args << "--effort" << effort;

	if (!req.system.isEmpty())
	{
		QFile f(sysPath);
		if (!f.open(QIODevice::WriteOnly))
		{
			emit Failed(id, I18n::T("システムプロンプトの一時ファイルを作成できませんでした: ") + sysPath);
			Done(id);
			return;
		}
		f.write(req.system.toUtf8());
		m_jobs[id].tempFiles << sysPath;
		args << "--system-prompt-file" << QDir::toNativeSeparators(sysPath);
	}

	auto* proc{ new QProcess(this) };
	m_jobs[id].process = proc;
	m_jobs[id].model = info.name;
	m_jobs[id].label = "Claude · " + ModelDisplayName("claude", model)
		+ (effort.isEmpty() ? QString() : " · " + EffortDisplayName(effort));
	m_jobs[id].started = QDateTime::currentMSecsSinceEpoch();

	proc->setProgram(exe);
	proc->setArguments(args);
	proc->setWorkingDirectory(CliWorkDir());
	proc->setProcessEnvironment(CliEnvironment());

	connect(proc, &QProcess::readyReadStandardOutput, this, [this, id, proc] { OnClaudeOutput(id, proc, false); });
	connect(proc, &QProcess::finished, this, [this, id, proc](int code, QProcess::ExitStatus)
		{
			if (m_jobs.contains(id)) OnClaudeOutput(id, proc, true);
			QByteArray err{ proc->readAllStandardError() };
			proc->deleteLater();
			if (!m_jobs.contains(id)) return;
			QJsonObject o{ m_jobs[id].result };
			QString result{ o.value("result").toString() };
			if (result.isEmpty() && !o.value("is_error").toBool()) result = m_jobs[id].text;
			if (o.isEmpty() || o.value("is_error").toBool())
			{
				QString msg{ !result.isEmpty() ? result : QString::fromUtf8(err).right(600).trimmed() };
				if (msg.isEmpty()) msg = QString(I18n::T("claude.exe が終了コード %1 で終了しました")).arg(code);
				if (msg.contains("OAuth", Qt::CaseInsensitive)
					|| msg.contains("authenticate", Qt::CaseInsensitive)
					|| msg.contains("Not logged in", Qt::CaseInsensitive)
					|| msg.contains("/login", Qt::CaseInsensitive))
					msg += I18n::T("\n「設定」→「Claude Code CLI」→「Claude にサインイン… / 再サインイン…」からログインし直してください。");
				else if (msg.contains("hit your limit", Qt::CaseInsensitive)
					|| msg.contains("usage limit", Qt::CaseInsensitive)
					|| msg.contains("rate limit", Qt::CaseInsensitive)
					|| msg.contains("quota", Qt::CaseInsensitive)
					|| msg.contains("overloaded", Qt::CaseInsensitive)
					|| msg.contains("429")
					|| msg.contains("529"))
					msg += I18n::T("\n利用上限またはレート制限に達しました。時間をおいて再試行するか、上部メニューから別の AI に切り替えてください。");
				Done(id);
				emit Failed(id, I18n::T("Claude エラー: ") + msg);
				return;
			}
			double secs{ o.value("duration_ms").toDouble() / 1000.0 };
			QString info{ QString(I18n::T("Claude · %1 · %2秒")).arg(m_jobs[id].model).arg(secs, 0, 'f', 1) };
			Done(id);
			emit Finished(id, result.trimmed(), {}, info);
		});
	connect(proc, &QProcess::errorOccurred, this, [this, id, proc, exe](QProcess::ProcessError e)
		{
			if (e != QProcess::FailedToStart) return;
			emit Failed(id, I18n::T("Claude Code CLI を起動できませんでした: ") + exe);
			proc->deleteLater();
			Done(id);
		});

	auto* tick{ new QTimer(proc) };
	tick->setInterval(1000);
	connect(tick, &QTimer::timeout, this, [this, id] { EmitClaudeStatus(id); });
	tick->start();
	EmitClaudeStatus(id);

	proc->start();
	proc->write(Transcript(req, false).toUtf8());
	proc->closeWriteChannel();
}

void LlmClient::OnClaudeOutput(int id, QProcess* proc, bool flush)
{
	if (!m_jobs.contains(id)) return;
	Job& j{ m_jobs[id] };
	j.buf += proc->readAllStandardOutput();
	if (flush && !j.buf.endsWith('\n')) j.buf += '\n';
	int nl;
	while ((nl = (int)j.buf.indexOf('\n')) >= 0)
	{
		QByteArray line{ j.buf.left(nl).trimmed() };
		j.buf.remove(0, nl + 1);
		if (line.isEmpty()) continue;
		QJsonObject o{ QJsonDocument::fromJson(line).object() };
		QString type{ o.value("type").toString() };
		if (type == "result") { j.result = o; continue; }
		if (type != "stream_event") continue;
		QJsonObject ev{ o.value("event").toObject() };
		if (ev.value("type").toString() != "content_block_delta") continue;
		QJsonObject d{ ev.value("delta").toObject() };
		if (d.value("type").toString() == "text_delta") j.text += d.value("text").toString();
	}
}

void LlmClient::EmitClaudeStatus(int id)
{
	if (!m_jobs.contains(id)) return;
	const Job& j{ m_jobs[id] };
	qint64 s{ (QDateTime::currentMSecsSinceEpoch() - j.started) / 1000 };
	QString phase{ j.text.isEmpty() ? QString(I18n::T("思考中…")) : QString(I18n::T("回答生成中… %1文字")).arg(j.text.size()) };
	emit Status(id, QString(I18n::T("%1 · %2秒 · %3")).arg(j.label).arg(s).arg(phase));
	emit Partial(id, j.thinking, j.text);
}

void LlmClient::SendGoogle(int id, const LlmRequest& req)
{
	QString exe{ GoogleCli() };
	if (exe.isEmpty())
	{
		emit Failed(id, I18n::T("Google CLI (agy.exe) が見つかりません。「設定」→「Google CLI (Antigravity)」からパスを確認してください。"));
		Done(id);
		return;
	}

	const QString baseModel{ ModelCatalog::Resolve("google", req.model).id };
	const QString agyModel{ ResolveGoogleModelId(req.model, req.effort) };
	QString effort;
	ModelCatalog::SplitEffort(agyModel, &effort);
	const QString workDir{ GoogleWorkDir() };
	const QStringList lockdown{ GoogleLockdownArgs(workDir) };
	if (lockdown.isEmpty())
	{
		emit Failed(id, I18n::T("Google CLI の安全設定ファイルを保存できないため、送信を中止しました: ") + QDir::toNativeSeparators(workDir));
		Done(id);
		return;
	}
	QStringList args{ "--output-format", "stream-json", "--model", agyModel, "--disable-slash-commands" };
	args << lockdown;

	// The tools are switched off by GoogleLockdownArgs; this only keeps the model from trying (and explaining why it cannot).
	LlmRequest guarded{ req };
	const QString noToolsGuard{
		I18n::T("\n【重要】CLI 組み込みツール（run_command, view_file, grep_search, write_to_file, list_dir, search_web 等）は"
		"絶対に使用せず、必ず上のシステム指示のテキストまたは JSON 形式のみで直接回答してください。\n")
	};
	guarded.system = req.system.isEmpty() ? noToolsGuard : (req.system + noToolsGuard);

	// agy cuts every message at about 192,000 bytes without an error (seen with 1.6.4): two drawings are longer, and the
	// instructions at the end were lost. A longer text goes in several messages of one conversation.
	constexpr qsizetype MaxMessageBytes{ 180000 };
	const QString text{ Transcript(guarded, true) };
	QByteArray input{ text.toUtf8() };
	int partCount{ 1 };
	if (input.size() > MaxMessageBytes)
	{
		// Quotes and line breaks get longer in JSON: smaller parts until each message fits as it is sent.
		QStringList parts;
		for (qsizetype limit{ MaxMessageBytes - 1000 }; ; limit = limit * 4 / 5)
		{
			parts = SplitByBytes(text, limit);
			const bool fit{ std::all_of(parts.begin(), parts.end(), [](const QString& p) { return QJsonDocument(QJsonArray{ p }).toJson(QJsonDocument::Compact).size() < 188000; }) };
			if (fit || limit < 40000) break;
		}
		partCount = (int)parts.size();
		args << "--input-format" << "stream-json";
		input.clear();
		for (int i{ 0 }; i < partCount; i++)
		{
			const QString head{ QString("[パート %1/%2] ").arg(i + 1).arg(partCount) + (i + 1 < partCount
				? "長いメッセージを分けて送っています。まだ続きがあります。このパートには「OK」とだけ返してください。\n\n"
				: "これで全部です。全パートを順につなげて 1 つのメッセージとして読み、その指示に従って回答してください。\n\n") };
			input += QJsonDocument(QJsonObject{ { "event", "user" }, { "message", QJsonObject{ { "content", head + parts[i] } } } }).toJson(QJsonDocument::Compact) + '\n';
		}
	}

	auto* proc{ new QProcess(this) };
	m_jobs[id].process = proc;
	m_jobs[id].parts = partCount;
	m_jobs[id].model = agyModel;
	m_jobs[id].label = "Google · " + ModelDisplayName("google", baseModel)
		+ (effort.isEmpty() ? QString() : " · " + EffortDisplayName(effort));
	m_jobs[id].started = QDateTime::currentMSecsSinceEpoch();

	proc->setProgram(exe);
	proc->setArguments(args);
	proc->setWorkingDirectory(workDir);
	proc->setProcessEnvironment(QProcessEnvironment::systemEnvironment());

	connect(proc, &QProcess::readyReadStandardOutput, this, [this, id, proc] { OnGoogleOutput(id, proc, false); });
	connect(proc, &QProcess::finished, this, [this, id, proc](int code, QProcess::ExitStatus)
		{
			if (m_jobs.contains(id)) OnGoogleOutput(id, proc, true);
			QByteArray err{ proc->readAllStandardError() };
			proc->deleteLater();
			if (!m_jobs.contains(id)) return;
			QJsonObject o{ m_jobs[id].result };
			QString status{ o.value("status").toString() };
			QString response{ o.value("response").toString() };
			if (response.isEmpty() && status == "SUCCESS") response = m_jobs[id].text;
			const bool ok{ !o.isEmpty() && status == "SUCCESS" && !response.trimmed().isEmpty() };
			if (!ok)
			{
				QString msg{ o.value("error").toString().trimmed() };
				if (msg.isEmpty()) msg = QString::fromUtf8(err).right(600).trimmed();
				if (msg.isEmpty() && !response.trimmed().isEmpty()) msg = response.trimmed();
				if (msg.isEmpty()) msg = QString(I18n::T("agy.exe が終了コード %1 で終了しました")).arg(code);
				if (msg.contains("auth", Qt::CaseInsensitive)
					|| msg.contains("login", Qt::CaseInsensitive)
					|| msg.contains("unauthenticated", Qt::CaseInsensitive)
					|| msg.contains("credential", Qt::CaseInsensitive))
					msg += I18n::T("\n「設定」→「Google CLI (Antigravity)」→「サインイン…」からログインし直してください。");
				else if (msg.contains("unknown agent", Qt::CaseInsensitive)
					|| msg.contains("flag provided but not defined", Qt::CaseInsensitive)
					|| msg.contains("unknown flag", Qt::CaseInsensitive))
					msg += I18n::T("\nGoogle CLI のバージョンが安全設定に対応していない可能性があります。Google CLI を更新してください。");
				else if (msg.contains("quota", Qt::CaseInsensitive)
					|| msg.contains("limit", Qt::CaseInsensitive)
					|| msg.contains("exhausted", Qt::CaseInsensitive)
					|| msg.contains("capacity", Qt::CaseInsensitive)
					|| msg.contains("429")
					|| msg.contains("529"))
					msg += I18n::T("\n利用上限またはレート制限に達しました。時間をおいて再試行するか、別のモデル／プロバイダーに切り替えてください。");
				Done(id);
				emit Failed(id, I18n::T("Google CLI エラー: ") + msg);
				return;
			}
			double secs{ o.value("duration_seconds").toDouble() };
			if (secs <= 0.0) secs = (QDateTime::currentMSecsSinceEpoch() - m_jobs[id].started) / 1000.0;
			QString info{ QString(I18n::T("Google · %1 · %2秒")).arg(m_jobs[id].model).arg(secs, 0, 'f', 1) };
			Done(id);
			emit Finished(id, response.trimmed(), {}, info);
		});
	connect(proc, &QProcess::errorOccurred, this, [this, id, proc, exe](QProcess::ProcessError e)
		{
			if (e != QProcess::FailedToStart) return;
			emit Failed(id, I18n::T("Google CLI (agy.exe) を起動できませんでした: ") + exe);
			proc->deleteLater();
			Done(id);
		});

	auto* tick{ new QTimer(proc) };
	tick->setInterval(1000);
	connect(tick, &QTimer::timeout, this, [this, id] { EmitGoogleStatus(id); });
	tick->start();
	EmitGoogleStatus(id);

	proc->start();
	proc->write(input);
	proc->closeWriteChannel();
}

void LlmClient::OnGoogleOutput(int id, QProcess* proc, bool flush)
{
	if (!m_jobs.contains(id)) return;
	Job& j{ m_jobs[id] };
	j.buf += proc->readAllStandardOutput();
	if (flush && !j.buf.endsWith('\n')) j.buf += '\n';
	int nl;
	while ((nl = (int)j.buf.indexOf('\n')) >= 0)
	{
		QByteArray line{ j.buf.left(nl).trimmed() };
		j.buf.remove(0, nl + 1);
		if (line.isEmpty() || !line.startsWith('{')) continue;
		QJsonObject o{ QJsonDocument::fromJson(line).object() };
		QString ev{ o.value("event").toString() };
		if (ev == "result")
		{
			j.result = o.value("result").toObject();
			if (++j.partsDone < j.parts)
			{
				if (j.result.value("status").toString() != "SUCCESS") { proc->kill(); return; }   // told by "finished"
				j.result = {};   // only "OK" to a part
			}
			continue;
		}
		if (ev != "step_update") continue;
		QJsonObject su{ o.value("step_update").toObject() };
		if (su.value("step_type").toString() == "agent_response")
		{
			if (j.partsDone + 1 >= j.parts) j.text += su.value("text_delta").toString();
		}
		else if (const QString tool{ su.value("tool_name").toString() };
			su.value("step_type").toString() == "tool" && tool != "manage_task") // manage_task: only its own (non-existent) background tasks
		{
			// A2: must not happen (no tools, everything denied). An updated CLI may behave differently: stop at once.
			AppConfig::AppendNasDebugLog("GOOGLE", "stopped: the CLI used its own tool " + tool);
			Cancel(id);
			emit Failed(id, I18n::T("安全のため停止しました。Google CLI がこのアプリを通さずに PC の機能を使おうとしました: ") + tool);
			return;
		}
	}
}

void LlmClient::EmitGoogleStatus(int id)
{
	if (!m_jobs.contains(id)) return;
	const Job& j{ m_jobs[id] };
	qint64 s{ (QDateTime::currentMSecsSinceEpoch() - j.started) / 1000 };
	QString phase{ j.text.isEmpty() ? QString(I18n::T("思考中…")) : QString(I18n::T("回答生成中… %1文字")).arg(j.text.size()) };
	if (j.partsDone + 1 < j.parts) phase = QString(I18n::T("長い資料を分けて送信中（%1/%2）…")).arg(j.partsDone + 1).arg(j.parts);
	emit Status(id, QString(I18n::T("%1 · %2秒 · %3")).arg(j.label).arg(s).arg(phase));
	emit Partial(id, j.thinking, j.text);
}

double LlmClient::EstimateTokensRaw(const QString& s)
{
	qsizetype ascii{ 0 }, other{ 0 };
	for (const QChar c : s) (c.unicode() < 128 ? ascii : other)++;
	return ascii / 3.5 + other * 1.0;
}

QString LlmClient::FitMessages(const QString& system, QList<QPair<QString, QString>>& msgs, int budgetTokens, double scale)
{
	auto total = [&] {
		double t{ EstimateTokensRaw(system) };
		for (const auto& m : msgs) t += EstimateTokensRaw(m.second) + 6;
		return t * scale;
	};
	const double before{ total() };
	if (before <= budgetTokens || msgs.isEmpty()) return {};
	auto left = [](const QString& s, qsizetype n) { return s.left(n > 0 && n < s.size() && s[n - 1].isHighSurrogate() ? n - 1 : n); };
	const QString cut{ QString::fromUtf8("\n…（ローカルモデルのコンテキスト長のため省略 / shortened to fit the local model's context）") };
	// 1. Shorten long messages between the question (0) and the last two, oldest first.
	for (int i{ 1 }; i + 2 < msgs.size() && total() > budgetTokens; i++)
		if (msgs[i].second.size() > 1500) msgs[i].second = left(msgs[i].second, 1200) + cut;
	// 2. Drop the oldest assistant + user pairs after the question (keeps the user / assistant order).
	int dropped{ 0 };
	while (total() > budgetTokens && msgs.size() > 3)
	{
		msgs.removeAt(1);
		if (msgs.size() > 3) msgs.removeAt(1);
		dropped++;
	}
	if (dropped > 0 && !msgs.isEmpty())
		msgs[0].second += QString::fromUtf8("\n\n（途中の %1 ステップはコンテキスト長のため省略しました / %1 earlier steps omitted to fit the context）").arg(dropped);
	// 3. Still too long: shorten the latest message (usually a big tool result), then the answer before it, then the question.
	for (int k : { (int)msgs.size() - 1, msgs.size() == 3 ? 1 : -1, 0 })
	{
		if (k < 0) continue;
		const double over{ total() - budgetTokens };
		if (over <= 0) break;
		QString& text{ msgs[k].second };
		const double per{ EstimateTokensRaw(text) * scale / qMax<qsizetype>(1, text.size()) };   // tokens per char
		const qsizetype keep{ qMax<qsizetype>(400, text.size() - (qsizetype)(over / qMax(0.01, per)) - 200) };
		if (keep < text.size()) text = left(text, keep) + cut;
	}
	return QString("context %1→%2 tokens (est.)").arg((int)before).arg((int)total());
}

void LlmClient::SendLlama(int id, const LlmRequest& req)
{
	const QString model{ req.model.trimmed() };
	const QString exe{ LlamaServerExe() };
	const QString modelPath{ LlamaModelDir() + "/" + model + ".gguf" };
	if (exe.isEmpty())
	{
		emit Failed(id, I18n::T("llama-server.exe が見つかりません。「設定」→ ローカル LLM でパスを指定してください。"));
		Done(id);
		return;
	}
	if (model.isEmpty() || !QFileInfo::exists(modelPath))
	{
		emit Failed(id, I18n::T("モデルファイルが見つかりません: ") + QDir::toNativeSeparators(modelPath) +
			I18n::T("\n「設定」→ ローカル LLM のモデルフォルダに .gguf ファイルを置いてください。"));
		Done(id);
		return;
	}

	// 8.13: the request must fit in the context (default 12,288) with room left for the answer — and for the
	// thinking, which can be thousands of tokens. A longer request made llama-server stop mid-answer, leaving a
	// half-written ```json tool call. Shorten old tool results / steps first (never the question or the latest step).
	QList<QPair<QString, QString>> fit;
	for (const ChatMessage& m : req.messages) fit.append({ m.role, m.text });
	const int ctx{ LlamaNumCtx() };
	const bool thinks{ model.startsWith("qwen3", Qt::CaseInsensitive) && req.effort == "think" };
	int reserve{ thinks ? qMax(3072, ctx * 3 / 10) : qMax(1536, ctx * 15 / 100) };
	if (req.maxOutputTokens > 0)
		reserve = qMax(reserve, qMin(req.maxOutputTokens, ctx * 55 / 100));
	const QString fitNote{ FitMessages(req.system, fit, ctx - reserve, m_llamaTokenScale) };
	double raw{ EstimateTokensRaw(req.system) };
	for (const auto& m : fit) raw += EstimateTokensRaw(m.second) + 6;
	m_llamaLastRawEstimate = raw;

	QJsonArray msgs;
	if (!req.system.isEmpty())
		msgs.append(QJsonObject{ { "role", "system" }, { "content", req.system } });
	for (const auto& m : fit)
		msgs.append(QJsonObject{ { "role", m.first }, { "content", m.second } });
	QJsonObject body{
		{ "messages", msgs },
		{ "stream", true },
		{ "stream_options", QJsonObject{ { "include_usage", true } } },
		{ "temperature", 0.1 },
		{ "cache_prompt", true },
		// a cap on what one answer may generate (the room FitMessages left), so a model that
		// loops stops instead of running until the context is full.
		{ "max_tokens", reserve },
	};
	// Qwen3 / Qwen3.5 thinking toggle: fast mode turns thinking off for instant tool JSON.
	if (model.startsWith("qwen3", Qt::CaseInsensitive))
	{
		body.insert("chat_template_kwargs", QJsonObject{ { "enable_thinking", req.effort == "think" } });
		// Qwen's guidance: no greedy / near-greedy decoding with thinking on (it repeats itself endlessly, seen with
		// temperature 0.1: 7,000+ tokens of thinking for one step). Thinking: 0.6 / top_p 0.95 / top_k 20;
		// non-thinking: 0.7 / 0.8 / 20. presence_penalty 1.0 against repetition in quantized models.
		const bool thinkOn{ req.effort == "think" };
		body.insert("temperature", thinkOn ? 0.6 : 0.7);
		body.insert("top_p", thinkOn ? 0.95 : 0.8);
		body.insert("top_k", 20);
		body.insert("min_p", 0.0);
		body.insert("presence_penalty", 1.0);
	}

	const QString reqPath{ TempName("llama", id, "json") };
	QFile f(reqPath);
	if (!f.open(QIODevice::WriteOnly))
	{
		emit Failed(id, I18n::T("リクエストファイルを作成できませんでした: ") + reqPath);
		Done(id);
		return;
	}
	f.write(QJsonDocument(body).toJson(QJsonDocument::Compact));
	f.close();

	Job& j{ m_jobs[id] };
	j.tempFiles << reqPath;
	j.model = model;
	j.label = "llama.cpp · " + model;
	j.contextNote = fitNote;
	j.started = QDateTime::currentMSecsSinceEpoch();

	// M16: settings changed (context size, idle time, exe / model folder) need a restart; reuse only an identical server.
	const QString sig{ exe + "|" + modelPath + "|" + QString::number(LlamaNumCtx()) + "|" + QString::number(LlamaIdleSeconds()) };
	if (m_llamaServer && m_llamaServer->state() != QProcess::NotRunning && m_llamaServerModel == model && m_llamaServerSig == sig)
	{
		if (m_llamaReady) StartLlamaRequest(id);
		else m_llamaPending << id;
		return;
	}

	// (Re)start the server with this model. Other requests waiting on the old one fail cleanly.
	const QList<int> stale{ m_llamaPending };
	StopLlamaServer();
	for (int sid : stale)
		if (m_jobs.contains(sid)) { emit Failed(sid, I18n::T("別のモデルに切り替えたため中断しました。")); Done(sid); }
	m_llamaPending = { id };
	m_llamaServerModel = model;
	m_llamaServerSig = sig;
	m_llamaReady = false;
	m_llamaLog.clear();

	m_llamaPort = PickFreeLocalPort(LlamaDefaultPort);   // H16
	auto* srv{ new QProcess(this) };
	m_llamaServer = srv;
	srv->setProcessChannelMode(QProcess::MergedChannels);
	srv->setWorkingDirectory(QFileInfo(exe).absolutePath());
	srv->setProgram(exe);
	srv->setArguments({ "-m", QDir::toNativeSeparators(modelPath), "--host", "127.0.0.1", "--port", QString::number(m_llamaPort),
		"-c", QString::number(LlamaNumCtx()), "--fit", "on", "-np", "1", "--jinja",
		"--sleep-idle-seconds", QString::number(LlamaIdleSeconds()) });
	connect(srv, &QProcess::readyRead, this, [this, srv]
		{
			if (srv != m_llamaServer) return;
			m_llamaLog += srv->readAll();
			if (m_llamaLog.size() > 16384) m_llamaLog = m_llamaLog.right(16384);
			if (!m_llamaReady && m_llamaLog.contains("listening on")) OnLlamaServerReady();
		});
	connect(srv, &QProcess::errorOccurred, this, [this, srv](QProcess::ProcessError e)
		{
			if (e == QProcess::FailedToStart && srv == m_llamaServer) OnLlamaServerFailed(I18n::T("llama-server を起動できませんでした: ") + srv->errorString());
		});
	connect(srv, &QProcess::finished, this, [this, srv](int code, QProcess::ExitStatus)
		{
			if (srv != m_llamaServer) return;
			OnLlamaServerFailed(QString(I18n::T("llama-server が終了しました (コード %1)")).arg(code));
		});
	// C13: waitForStarted() can fire FailedToStart synchronously, which stops the server and removes job `id`
	// (so `j` dangles). Copy what is needed first and re-check afterwards.
	// F15: computed locally: Done(sid) above removed other jobs from the QHash, which can move `j`.
	const QString label{ "llama.cpp · " + model };
	srv->start();
#ifdef Q_OS_WIN
	if (srv->waitForStarted(5000) && srv == m_llamaServer)
	{
		if (!m_llamaJob)
		{
			HANDLE job{ CreateJobObjectW(nullptr, nullptr) };
			JOBOBJECT_EXTENDED_LIMIT_INFORMATION li{};
			li.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
			if (job && SetInformationJobObject(job, JobObjectExtendedLimitInformation, &li, sizeof(li))) m_llamaJob = job;
			else if (job) CloseHandle(job);
		}
		if (m_llamaJob)
			if (HANDLE h{ OpenProcess(PROCESS_SET_QUOTA | PROCESS_TERMINATE, FALSE, (DWORD)srv->processId()) })
			{
				AssignProcessToJobObject((HANDLE)m_llamaJob, h);
				CloseHandle(h);
			}
	}
#endif
	if (srv != m_llamaServer || !m_jobs.contains(id)) return; // C13: start failed and the job was already failed
	auto* tick{ new QTimer(srv) };
	tick->setInterval(500);
	connect(tick, &QTimer::timeout, this, [this, srv, tick]
		{
			for (int pid : m_llamaPending) EmitLlamaStatus(pid);
			if (!m_llamaReady && m_jobs.contains(m_llamaPending.value(0, -1)) &&
				QDateTime::currentMSecsSinceEpoch() - m_jobs[m_llamaPending.value(0)].started > 300000 && srv == m_llamaServer)
				OnLlamaServerFailed(I18n::T("モデルの読み込みが 5 分以内に終わりませんでした。"));
			if (m_llamaReady) tick->stop();
		});
	tick->start();
	emit Status(id, label + I18n::T(" · モデルを読み込んでいます…"));
}

void LlmClient::OnLlamaServerReady()
{
	m_llamaReady = true;
	const QList<int> pending{ m_llamaPending };
	m_llamaPending.clear();
	for (int id : pending)
		if (m_jobs.contains(id)) StartLlamaRequest(id);
}

void LlmClient::OnLlamaServerFailed(const QString& why)
{
	// Last meaningful log lines (out-of-memory, bad model file, ...) make the error actionable.
	QStringList lines;
	for (const QByteArray& l : m_llamaLog.split('\n'))
	{
		const QString t{ QString::fromUtf8(l).trimmed() };
		if (t.contains("error", Qt::CaseInsensitive) || t.contains("failed", Qt::CaseInsensitive) || t.contains("out of memory", Qt::CaseInsensitive))
			lines << t;
	}
	const QString detail{ lines.isEmpty() ? QString() : "\n" + lines.mid(qMax(0, (int)lines.size() - 4)).join("\n") };
	const QList<int> pending{ m_llamaPending };
	StopLlamaServer();
	for (int id : pending)
		if (m_jobs.contains(id)) { emit Failed(id, why + detail); Done(id); }
}

void LlmClient::StartLlamaRequest(int id)
{
	if (!m_jobs.contains(id)) return;
	Job& j{ m_jobs[id] };
	auto* proc{ new QProcess(this) };
	j.process = proc;
	proc->setProgram("curl.exe");
	// Never through a proxy (HTTP_PROXY, .curlrc): the text must not leave this PC.
	proc->setArguments({ "-q", "-sS", "-N", "--noproxy", "*", "--connect-timeout", "5", "-X", "POST",
		QString("http://127.0.0.1:%1/v1/chat/completions").arg(m_llamaPort),
		"-H", "Content-Type: application/json", "--data-binary", "@" + j.tempFiles.value(0) });

	auto* tick{ new QTimer(proc) };
	tick->setInterval(500);
	connect(tick, &QTimer::timeout, this, [this, id] { EmitLlamaStatus(id); });
	tick->start();

	connect(proc, &QProcess::readyReadStandardOutput, this, [this, id, proc]
		{
			OnLlamaOutput(id, proc, false);
			EmitLlamaStatus(id);
		});
	connect(proc, &QProcess::errorOccurred, this, [this, id, proc](QProcess::ProcessError e)
		{
			if (e != QProcess::FailedToStart) return;
			proc->deleteLater();
			if (!m_jobs.contains(id)) return;
			emit Failed(id, I18n::T("curl.exe を起動できませんでした: ") + proc->errorString());
			Done(id);
		});
	connect(proc, &QProcess::finished, this, [this, id, proc](int code, QProcess::ExitStatus)
		{
			OnLlamaOutput(id, proc, true);
			const QString errText{ QString::fromUtf8(proc->readAllStandardError()).trimmed() };
			proc->deleteLater();
			if (!m_jobs.contains(id)) return;
			Job job{ m_jobs[id] };
			if (code != 0)
			{
				emit Failed(id, I18n::T("llama-server に接続できませんでした。\n") + errText);
				Done(id);
				return;
			}
			if (job.result.contains("error"))
			{
				const QJsonValue e{ job.result.value("error") };
				// M16: "listening on" can come before the model is loaded; the server then answers 503 "Loading model".
				const QString emsg{ e.isObject() ? e.toObject().value("message").toString() : e.toString() };
				if (emsg.contains("Loading model", Qt::CaseInsensitive) && m_jobs[id].loadRetries < 120)
				{
					m_jobs[id].loadRetries++;
					m_jobs[id].result = QJsonObject{};
					m_jobs[id].text.clear();
					m_jobs[id].thinking.clear();
					m_jobs[id].buf.clear();
					QTimer::singleShot(1000, this, [this, id] { if (m_jobs.contains(id)) StartLlamaRequest(id); });
					return;
				}
				emit Failed(id, I18n::T("llama-server エラー: ") + (e.isObject() ? e.toObject().value("message").toString() : e.toString()));
				Done(id);
				return;
			}
			const QString answer{ job.text.trimmed() };
			if (answer.isEmpty() && job.finishReason == "length")
			{
				// The cap was reached while still thinking: the model was going round in circles.
				emit Failed(id, QString(I18n::T("ローカルモデルが考え続けて回答を出せませんでした（%1 トークンで打ち切り）。もう一度試すか、思考オフ（高速）にするか、クラウドのモデルを使ってください。"))
					.arg(job.predictedTokens));
				Done(id);
				return;
			}
			if (answer.isEmpty())
			{
				emit Failed(id, I18n::T("llama-server からの応答が空でした（コンテキスト長が足りない可能性があります）。"));
				Done(id);
				return;
			}
			const double sec{ (QDateTime::currentMSecsSinceEpoch() - job.started) / 1000.0 };
			QString info{ QString(I18n::T("%1 · %2秒（ローカル実行）")).arg(job.label).arg(sec, 0, 'f', 1) };
			// 8.13: token use against the context, and a note when the request was shortened or the output cut off.
			if (job.promptTokens >= 0)
				info += QString(" · %1+%2/%3 tokens").arg(job.promptTokens).arg(qMax(0, job.predictedTokens)).arg(LlamaNumCtx());
			// Learn how far the estimate is off for this model (with prompt caching prompt_n can be only the new part,
			// so only a count close to the whole request is used).
			if (job.promptTokens > 0 && m_llamaLastRawEstimate > 500)
			{
				const double r{ job.promptTokens / m_llamaLastRawEstimate };
				if (r > 0.6 && r < 3.0) m_llamaTokenScale = qMax(m_llamaTokenScale * 0.5 + r * 1.1 * 0.5, r * 1.05);
			}
			if (!job.contextNote.isEmpty()) info += " · " + job.contextNote;
			AppConfig::AppendNasDebugLog("LLAMA", QString("prompt=%1 predicted=%2 ctx=%3 finish=%4 note=%5")
				.arg(job.promptTokens).arg(job.predictedTokens).arg(LlamaNumCtx()).arg(job.finishReason, job.contextNote));
			if (job.finishReason == "length")
			{
				// Out of context while writing: a tool call is then cut off mid-JSON, and asking the model to
				// "fix the JSON" only makes the next request longer. Say what happened instead.
				if (answer.contains("tool_calls"))
				{
					emit Failed(id, QString(I18n::T("ローカルモデルのコンテキスト長（%1 トークン）が足りず、ツール呼び出しが途中で切れました（入力 %2 + 出力 %3 トークン）。"
						"「設定」→ ローカル LLM のコンテキスト長を増やすか、新しいチャットで質問するか、クラウドモデルを使ってください。"))
						.arg(LlamaNumCtx()).arg(job.promptTokens).arg(job.predictedTokens));
					Done(id);
					return;
				}
				info += I18n::T(" · ⚠ コンテキスト上限で回答が途切れました");
			}
			Done(id);
			emit Finished(id, answer, job.thinking.trimmed(), info);
		});

	emit Status(id, QString(I18n::T("%1 に送信しています…")).arg(j.label));   // word order differs by language
	proc->start();
}

void LlmClient::OnLlamaOutput(int id, QProcess* proc, bool flush)
{
	if (!m_jobs.contains(id)) return;
	Job& j{ m_jobs[id] };
	j.buf += proc->readAllStandardOutput();
	if (flush && !j.buf.endsWith('\n')) j.buf += '\n';
	qsizetype nl;
	while ((nl = j.buf.indexOf('\n')) >= 0)
	{
		QByteArray line{ j.buf.left(nl).trimmed() };
		j.buf.remove(0, nl + 1);
		if (line.startsWith("data:")) line = line.mid(5).trimmed();
		if (line.isEmpty() || line == "[DONE]" || !line.startsWith('{')) continue;
		const QJsonObject o{ QJsonDocument::fromJson(line).object() };
		if (o.contains("error")) { j.result = o; continue; }
		const QJsonObject choice{ o.value("choices").toArray().at(0).toObject() };
		if (choice.value("finish_reason").isString()) j.finishReason = choice.value("finish_reason").toString();
		if (o.value("timings").isObject())
		{
			j.promptTokens = o.value("timings").toObject().value("prompt_n").toInt(j.promptTokens);
			j.predictedTokens = o.value("timings").toObject().value("predicted_n").toInt(j.predictedTokens);
		}
		if (o.value("usage").isObject())
		{
			const QJsonObject u{ o.value("usage").toObject() };
			if (u.contains("prompt_tokens")) j.promptTokens = u.value("prompt_tokens").toInt();
			if (u.contains("completion_tokens")) j.predictedTokens = u.value("completion_tokens").toInt();
		}
		const QJsonObject delta{ choice.value("delta").toObject() };
		j.text += delta.value("content").toString();
		j.thinking += delta.value("reasoning_content").toString();
	}
}

void LlmClient::EmitLlamaStatus(int id)
{
	if (!m_jobs.contains(id)) return;
	const Job& j{ m_jobs[id] };
	const qint64 s{ (QDateTime::currentMSecsSinceEpoch() - j.started) / 1000 };
	const QString phase{ !j.text.isEmpty() ? QString(I18n::T("生成中… %1文字")).arg(j.text.size())
		: !j.thinking.isEmpty() ? QString(I18n::T("思考中… %1文字")).arg(j.thinking.size())
		: !m_llamaReady ? QString(I18n::T("モデル読込中…"))
		: QString(I18n::T("処理中…")) };
	emit Status(id, QString(I18n::T("%1 · %2秒 · %3")).arg(j.label).arg(s).arg(phase));
	emit Partial(id, j.thinking, j.text);
}

void LlmClient::Cancel(int id)
{
	if (!m_jobs.contains(id)) return;
	Job j{ m_jobs.take(id) };
	if (j.process)
	{
		j.process->disconnect(this);
		j.process->kill();
		j.process->waitForFinished(1000);
		j.process->deleteLater();
	}
	for (const QString& p : j.tempFiles) QFile::remove(p);
	if (j.provider == "llama")
	{
		m_llamaPending.removeAll(id); // the server keeps running; killing curl stops the generation
		// M16: cancelled while the model was still loading and nothing else waits: stop the server (frees VRAM;
		// its status timer is a child of the process and goes with it).
		if (!m_llamaReady && m_llamaPending.isEmpty() && m_llamaServer) StopLlamaServer();
	}
}

void LlmClient::StopLlamaServer()
{
	m_llamaPending.clear();
	m_llamaReady = false;
	m_llamaServerModel.clear();
	if (QProcess* srv{ m_llamaServer })
	{
		m_llamaServer = nullptr;
		srv->disconnect(this);
		srv->kill();
		srv->waitForFinished(3000);
		srv->deleteLater();
	}
}

LlmClient::~LlmClient()
{
	// L6: stop every running CLI / curl child and remove its temp files (only llama-server was stopped).
	for (auto it{ m_jobs.begin() }; it != m_jobs.end(); ++it)
	{
		if (QProcess* p{ it.value().process })
		{
			p->disconnect(this);
			p->kill();
			p->waitForFinished(1000);
		}
		for (const QString& f : it.value().tempFiles) QFile::remove(f);
	}
	m_jobs.clear();
	StopLlamaServer();
#ifdef Q_OS_WIN
	if (m_llamaJob) CloseHandle((HANDLE)m_llamaJob);
#endif
}

void LlmClient::Done(int id)
{
	if (!m_jobs.contains(id)) return;
	for (const QString& p : m_jobs[id].tempFiles) QFile::remove(p);
	m_jobs.remove(id);
}
