#include "AiSetup.h"
#include "I18n.h"
#include "LlmClient.h"
#include "ModelCatalog.h"
#include "AppConfig.h"
#include <QCoreApplication>
#include <QDateTime>
#include <QDesktopServices>
#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QProcessEnvironment>
#include <QRegularExpression>
#include <QSettings>
#include <QStandardPaths>
#include <QStorageInfo>
#include <QUrl>
#include <windows.h>

namespace
{
	const char* ClaudeScript{ "https://claude.ai/install.ps1" };                // official (code.claude.com/docs/en/setup)
	const char* ClaudeNewest{ "https://downloads.claude.ai/claude-code-releases/latest" };   // where that script looks
	const char* AntigravityScript{ "https://antigravity.google/cli/install.ps1" }; // official (antigravity.google/docs/cli/install)
	const char* LlamaReleases{ "https://api.github.com/repos/ggml-org/llama.cpp/releases?per_page=8" };

	QString Curl()
	{
		const QString sys{ QDir(qEnvironmentVariable("SystemRoot", "C:/Windows")).filePath("System32/curl.exe") };
		return QFileInfo::exists(sys) ? QDir::toNativeSeparators(sys) : QString("curl.exe");
	}

	QString FormatGb(qint64 bytes) { return QString::number(bytes / 1073741824.0, 'f', 1) + " GB"; }
}

AiSetup& AiSetup::Instance()
{
	static AiSetup* inst{ new AiSetup(qApp) };
	return *inst;
}

AiSetup::AiSetup(QObject* parent) : QObject(parent)
{
	m_poll.setInterval(700);
}

// ---- PC and model choice --------------------------------------------------------------------------------------------

AiSetup::PcInfo AiSetup::DetectPc()
{
	static bool measured{ false };
	static PcInfo cached;
	if (measured) return cached;   // review fix 5: nvidia-smi can take seconds; Settings must not wait every time
	measured = true;
	PcInfo& pc{ cached };
	MEMORYSTATUSEX ms{};
	ms.dwLength = sizeof(ms);
	if (GlobalMemoryStatusEx(&ms)) pc.ramGb = ms.ullTotalPhys / 1073741824.0;
	QProcess p;
	p.start("nvidia-smi", { "--query-gpu=name,memory.total", "--format=csv,noheader,nounits" });
	if (p.waitForFinished(6000) && p.exitCode() == 0)
	{
		const QString line{ QString::fromLocal8Bit(p.readAllStandardOutput()).split('\n').value(0).trimmed() };
		const QStringList parts{ line.split(',') };
		if (parts.size() >= 2) { pc.gpuName = parts[0].trimmed(); pc.vramGb = parts[1].trimmed().toDouble() / 1024.0; }
		QProcess h;
		h.start("nvidia-smi", {});
		if (h.waitForFinished(6000))
		{
			// "CUDA Version: 13.0" (older drivers) or "CUDA UMD Version: 13.5" (newer drivers).
			const auto m{ QRegularExpression(R"(CUDA\s+(?:UMD\s+)?Version\s*:\s*(\d+))", QRegularExpression::CaseInsensitiveOption)
				.match(QString::fromLocal8Bit(h.readAllStandardOutput())) };
			if (m.hasMatch()) pc.cudaMajor = m.captured(1).toInt();
		}
	}
	return pc;
}

QList<AiSetup::ModelChoice> AiSetup::Models()
{
	return {
		{ "4b", I18n::T("小（4B・約 2.7 GB）— 古い PC・メモリ 8 GB 向け"), "unsloth/Qwen3.5-4B-GGUF", "Qwen3.5-4B-Q4_K_M.gguf", 2.7 },
		{ "9b", I18n::T("中（9B・約 5.7 GB）— メモリ 16 GB または GPU 8 GB 向け"), "unsloth/Qwen3.5-9B-GGUF", "Qwen3.5-9B-Q4_K_M.gguf", 5.7 },
		{ "35b", I18n::T("大（35B・約 21 GB）— メモリ 32 GB 以上と GPU 16 GB 以上向け"), "unsloth/Qwen3.5-35B-A3B-GGUF", "Qwen3.5-35B-A3B-Q4_K_M.gguf", 21.2 },
	};
}

QString AiSetup::SuggestedModelKey(const PcInfo& pc)
{
	if (pc.vramGb >= 16 && pc.ramGb >= 31) return "35b";
	if (pc.vramGb >= 7.5 || pc.ramGb >= 15) return "9b";
	return "4b";
}

QString AiSetup::PcSummary(const PcInfo& pc)
{
	QString s{ QString(I18n::T("この PC: メモリ %1 GB")).arg(qRound(pc.ramGb)) };
	if (!pc.gpuName.isEmpty()) s += QString(I18n::T("・%1（%2 GB）")).arg(pc.gpuName).arg(qRound(pc.vramGb));
	else s += I18n::T("・NVIDIA の GPU なし（CPU で動作）");
	return s;
}

QString AiSetup::ClaudeExePath() { return QDir::toNativeSeparators(QDir::homePath() + "/.local/bin/claude.exe"); }
QString AiSetup::AntigravityExePath() { return QDir::toNativeSeparators(qEnvironmentVariable("LOCALAPPDATA") + "/agy/bin/agy.exe"); }
QString AiSetup::LlamaInstallDir() { return QDir::toNativeSeparators(qEnvironmentVariable("LOCALAPPDATA") + "/Skippy/llama-server"); }

// ---- state -------------------------------------------------------------------------------------------------------------

void AiSetup::Begin(Tool t, const QString& text)
{
	m_running = true;
	m_cancelled = false;
	m_busy = t;
	Report(text);
}

void AiSetup::Report(const QString& text, int percent)
{
	m_status = text;
	emit Progress(m_busy, text, percent);
}

void AiSetup::Done(bool ok, const QString& message)
{
	m_poll.stop();
	disconnect(&m_poll, nullptr, nullptr, nullptr);
	m_running = false;
	m_status.clear();
	const QString next{ ok && m_busy == Tool::LlamaServer ? m_thenModel : QString() };
	m_thenModel.clear();
	emit Finished(m_busy, ok, message);
	if (!next.isEmpty()) InstallModel(next);
}

void AiSetup::Cancel()
{
	if (!m_running) return;
	m_cancelled = true;
	if (m_proc) m_proc->kill();
}

void AiSetup::WatchStart(QProcess* p, std::function<void(const QString& err)> onFail)
{
	connect(p, &QProcess::errorOccurred, this, [this, p, onFail](QProcess::ProcessError e)
		{
			if (e != QProcess::FailedToStart) return;   // FailedToStart is the one error without a finished signal
			p->deleteLater();
			m_poll.stop();
			onFail(QString(I18n::T("%1 を起動できませんでした。")).arg(QFileInfo(p->program()).fileName()));
		});
}

QString AiSetup::FindInstalledExe(const QString& expected, const QString& exeName)
{
	if (QFileInfo::exists(expected)) return expected;
	// Review fix 8: the script may install elsewhere and only add its folder to PATH; this process still has the old
	// PATH, so read the current user and machine PATH from the registry.
	QStringList dirs;
	dirs << QSettings("HKEY_CURRENT_USER\\Environment", QSettings::NativeFormat).value("Path").toString().split(';', Qt::SkipEmptyParts);
	dirs << QSettings("HKEY_LOCAL_MACHINE\\SYSTEM\\CurrentControlSet\\Control\\Session Manager\\Environment", QSettings::NativeFormat)
		.value("Path").toString().split(';', Qt::SkipEmptyParts);
	auto expand = [](const QString& in) -> QString   // %LOCALAPPDATA%\x -> C:\Users\…\x (PATH entries may use variables)
		{
			wchar_t buf[4096];
			const DWORD n{ ExpandEnvironmentStringsW(reinterpret_cast<LPCWSTR>(in.utf16()), buf, 4096) };
			return n > 0 && n <= 4096 ? QString::fromWCharArray(buf, int(n) - 1) : in;
		};
	for (const QString& raw : dirs)
	{
		const QString d{ expand(raw.trimmed()) };
		const QString c{ QDir(d).filePath(exeName) };
		if (!d.isEmpty() && QFileInfo::exists(c)) return QDir::toNativeSeparators(c);
	}
	const QString onPath{ QStandardPaths::findExecutable(QFileInfo(exeName).completeBaseName()) };
	return onPath.isEmpty() ? QString() : QDir::toNativeSeparators(onPath);
}

// ---- Claude / Antigravity: official PowerShell scripts (per user, no administrator) -------------------------------------

void AiSetup::InstallClaude()
{
	RunScript(Tool::Claude, ClaudeScript, ClaudeExePath(), "claudeCli", "Claude CLI");
}

void AiSetup::InstallAntigravity()
{
	RunScript(Tool::Antigravity, AntigravityScript, AntigravityExePath(), "googleCli", "Antigravity CLI");
}

void AiSetup::CheckClaudeUpdate(std::function<void(const QString& version)> found)
{
	const QString exe{ LlmClient::ClaudeCli() };
	const qint64 age{ QFileInfo(exe).lastModified().daysTo(QDateTime::currentDateTime()) };
	if (exe.isEmpty() || age < ModelCatalog::ClaudeUpdateDays) return;
	auto run = [this](const QString& program, const QStringList& args, std::function<void(const QString&)> then)
		{
			auto* p{ new QProcess(this) };
			p->setProcessEnvironment(LlmClient::CliEnvironment());
			connect(p, &QProcess::finished, this, [p, then](int code, QProcess::ExitStatus)
				{
					p->deleteLater();
					if (code == 0) then(QString::fromUtf8(p->readAllStandardOutput()).trimmed());
				});
			connect(p, &QProcess::errorOccurred, p, [p](QProcess::ProcessError e) { if (e == QProcess::FailedToStart) p->deleteLater(); });
			QTimer::singleShot(30000, p, [p] { p->kill(); });
			p->start(program, args);
		};
	run(Curl(), { "-L", "--fail", "-sS", "--max-time", "20", ClaudeNewest }, [=](const QString& newest)
		{
			run(exe, { "--version" }, [=](const QString& installed)
				{
					if (ModelCatalog::ClaudeUpdateDue(installed, newest, age)) found(newest);
				});
		});
}

void AiSetup::RunScript(Tool t, const QString& url, const QString& expectedExe, const QString& settingsKey, const QString& name)
{
	if (m_running) return;
	Begin(t, QString(I18n::T("%1 をダウンロードしてインストールしています…（数分かかることがあります）")).arg(name));
	// An update that failed leaves the old exe on disk: it must not count as installed.
	const QFileInfo old{ FindInstalledExe(expectedExe, QFileInfo(expectedExe).fileName()) };
	const bool update{ old.isFile() };
	const QDateTime oldTime{ old.lastModified() };
	auto* p{ new QProcess(this) };
	m_proc = p;
	p->setProcessEnvironment(LlmClient::CliEnvironment());
	p->setProcessChannelMode(QProcess::MergedChannels);
	connect(p, &QProcess::readyRead, this, [this, p]
		{
			const QStringList lines{ QString::fromLocal8Bit(p->readAll()).split(QRegularExpression("[\r\n]+"), Qt::SkipEmptyParts) };
			if (!lines.isEmpty()) Report(lines.last().trimmed().left(160));
		});
	connect(p, &QProcess::finished, this, [=](int code, QProcess::ExitStatus)
		{
			p->deleteLater();
			if (m_cancelled) { Done(false, I18n::T("中止しました。")); return; }
			// The scripts can report success when they failed: trust only the exe on disk.
			const QString found{ FindInstalledExe(expectedExe, QFileInfo(expectedExe).fileName()) };
			if (code != 0 && update && QFileInfo(found).lastModified() == oldTime)
				Done(false, QString(I18n::T("%1 を更新できませんでした（終了コード %2）。今の版はそのまま使えます。ネットワークを確認して、もう一度お試しください。")).arg(name).arg(code));
			else if (!found.isEmpty())
			{
				QSettings().setValue(settingsKey, found);
				Done(true, QString(I18n::T("%1 をインストールしました: %2")).arg(name, found));
			}
			else Done(false, QString(I18n::T("%1 のインストールに失敗しました（終了コード %2）。ネットワークやセキュリティソフトの制限がないか確認してください。")).arg(name).arg(code));
		});
	connect(p, &QProcess::errorOccurred, this, [this, p](QProcess::ProcessError e)
		{
			if (e != QProcess::FailedToStart) return;
			p->deleteLater();
			Done(false, I18n::T("PowerShell を起動できませんでした。"));
		});
	p->start("powershell.exe", { "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", QString("irm %1 | iex").arg(url) });
}

// ---- downloads (curl.exe ships with Windows 10 / 11) ------------------------------------------------------------------------

void AiSetup::Download(const QString& url, const QString& target, qint64 expectedSize, const QString& label,
	std::function<void(bool ok, const QString& err)> then)
{
	const QString part{ target + ".part" };
	QDir().mkpath(QFileInfo(target).absolutePath());
	// Review fix 6: a .part that is already complete (the rename failed last time) would make curl ask for a range past
	// the end (HTTP 416) on every try. Finish it without downloading; a .part larger than expected starts over.
	if (expectedSize > 0 && QFileInfo(part).size() >= expectedSize)
	{
		if (QFileInfo(part).size() > expectedSize) QFile::remove(part);
		else
		{
			QTimer::singleShot(0, this, [=]
				{
					QFile::remove(target);
					if (QFile::rename(part, target)) then(true, QString());
					else then(false, I18n::T("ダウンロードしたファイルを保存できませんでした。"));
				});
			return;
		}
	}
	auto* p{ new QProcess(this) };
	m_proc = p;
	disconnect(&m_poll, nullptr, nullptr, nullptr);
	connect(&m_poll, &QTimer::timeout, this, [=]
		{
			const qint64 have{ QFileInfo(part).size() };
			const int pct{ expectedSize > 0 ? int(have * 100 / expectedSize) : -1 };
			Report(QString("%1  %2%3").arg(label, FormatGb(have), expectedSize > 0 ? " / " + FormatGb(expectedSize) : QString()),
				std::clamp(pct, -1, 100));
		});
	m_poll.start();
	connect(p, &QProcess::finished, this, [=](int code, QProcess::ExitStatus)
		{
			p->deleteLater();
			m_poll.stop();
			if (m_cancelled) { then(false, I18n::T("中止しました（続きから再開できます）。")); return; }
			if (code != 0 || !QFileInfo::exists(part)) { then(false, QString(I18n::T("ダウンロードに失敗しました（curl %1）。")).arg(code)); return; }
			if (expectedSize > 0 && QFileInfo(part).size() != expectedSize)
			{
				then(false, I18n::T("ダウンロードしたファイルのサイズが一致しません。もう一度お試しください（続きから再開します）。"));
				return;
			}
			QFile::remove(target);
			if (!QFile::rename(part, target)) { then(false, I18n::T("ダウンロードしたファイルを保存できませんでした。")); return; }
			then(true, QString());
		});
	WatchStart(p, [then](const QString& err) { then(false, err); });
	// -C - resumes an interrupted .part file; --fail turns HTTP errors into a non-zero exit code.
	p->start(Curl(), { "-L", "--fail", "--retry", "3", "-C", "-", "-sS", "-o", QDir::toNativeSeparators(part), url });
}

void AiSetup::ExtractZip(const QString& zip, const QString& dest, std::function<void(bool ok, const QString& err)> then)
{
	auto* p{ new QProcess(this) };
	m_proc = p;
	connect(p, &QProcess::finished, this, [=](int code, QProcess::ExitStatus)
		{
			p->deleteLater();
			QFile::remove(zip);
			if (m_cancelled) { then(false, I18n::T("中止しました。")); return; }
			then(code == 0, code == 0 ? QString() : I18n::T("ZIP を展開できませんでした。"));
		});
	WatchStart(p, [then](const QString& err) { then(false, err); });
	// Review fix 9: single quotes in a path (a user name like O'Brien) are doubled inside a PowerShell '…' string.
	auto ps = [](QString s) { return QDir::toNativeSeparators(s).replace("'", "''"); };
	p->start("powershell.exe", { "-NoProfile", "-Command",
		QString("Expand-Archive -LiteralPath '%1' -DestinationPath '%2' -Force").arg(ps(zip), ps(dest)) });
}

// ---- llama-server ---------------------------------------------------------------------------------------------------------

void AiSetup::InstallLlamaServer()
{
	if (m_running) return;
	Begin(Tool::LlamaServer, I18n::T("ローカル AI エンジン（llama-server）の最新版を確認しています…"));
	const PcInfo pc{ DetectPc() };
	// NVIDIA driver for CUDA 13 -> CUDA 13 build; CUDA 12 -> CUDA 12 build; no NVIDIA card -> CPU build. An NVIDIA card
	// whose CUDA version could not be read tries the CUDA 13 build: the GPU check falls back to the CPU build if needed.
	const QString flavor{ pc.cudaMajor >= 13 ? "cuda-13" : pc.cudaMajor == 12 ? "cuda-12"
		: !pc.gpuName.isEmpty() && pc.cudaMajor == 0 ? "cuda-13" : "cpu" };
	InstallLlamaFlavor(flavor);
}

void AiSetup::InstallLlamaFlavor(const QString& flavor)
{
	auto* p{ new QProcess(this) };
	m_proc = p;
	WatchStart(p, [this](const QString& err) { Done(false, err); });
	connect(p, &QProcess::finished, this, [=](int, QProcess::ExitStatus)
		{
			const QJsonArray releases{ QJsonDocument::fromJson(p->readAllStandardOutput()).array() };
			p->deleteLater();
			if (m_cancelled) { Done(false, I18n::T("中止しました。")); return; }
			QString mainUrl, runtimeUrl, tag;
			qint64 mainSize{ 0 }, runtimeSize{ 0 };
			for (const QJsonValue& rv : releases)
			{
				mainUrl.clear(); runtimeUrl.clear();
				tag = rv.toObject().value("tag_name").toString();
				for (const QJsonValue& av : rv.toObject().value("assets").toArray())
				{
					const QJsonObject a{ av.toObject() };
					const QString n{ a.value("name").toString() };
					if (!n.endsWith("-x64.zip")) continue;
					if (flavor == "cpu" && n.startsWith("llama-") && n.contains("-bin-win-cpu-")) { mainUrl = a.value("browser_download_url").toString(); mainSize = a.value("size").toInteger(); }
					if (flavor != "cpu")
					{
						const QString ver{ flavor == "cuda-13" ? "cuda-13." : "cuda-12." };
						if (n.startsWith("llama-") && n.contains("-bin-win-" + ver)) { mainUrl = a.value("browser_download_url").toString(); mainSize = a.value("size").toInteger(); }
						if (n.startsWith("cudart-llama-bin-win-" + ver)) { runtimeUrl = a.value("browser_download_url").toString(); runtimeSize = a.value("size").toInteger(); }
					}
				}
				if (!mainUrl.isEmpty() && (flavor == "cpu" || !runtimeUrl.isEmpty())) break;
			}
			if (mainUrl.isEmpty() || (flavor != "cpu" && runtimeUrl.isEmpty()))
			{
				Done(false, I18n::T("llama.cpp のリリース情報を取得できませんでした。ネットワークを確認してください。"));
				return;
			}
			// Review fix 3: every version in its own folder, so an update never overwrites a llama-server that is running.
			const QString base{ LlamaInstallDir() };
			const QString dest{ QDir(base).filePath(QString("%1-%2").arg(tag.isEmpty() ? QString("latest") : tag, flavor)) };
			const QString tmp{ QDir(QStandardPaths::writableLocation(QStandardPaths::TempLocation)).filePath("skippy_llama") };
			const QString label{ flavor == "cpu" ? I18n::T("llama-server（CPU 版）") : I18n::T("llama-server（NVIDIA GPU 版）") };
			auto activate = [=](const QString& exe)
				{
					QSettings().setValue("llamaServerExe", QDir::toNativeSeparators(exe));
					// Remove older versions that are not in use (a running one is locked and stays until next time).
					for (const QFileInfo& old : QDir(base).entryInfoList(QDir::Dirs | QDir::NoDotAndDotDot))
						if (QDir::cleanPath(old.absoluteFilePath()).compare(QDir::cleanPath(dest), Qt::CaseInsensitive) != 0)
							QDir(old.absoluteFilePath()).removeRecursively();
					Done(true, QString(I18n::T("%1 をインストールしました: %2")).arg(label, QDir::toNativeSeparators(exe)));
				};
			auto finish = [=]
				{
					const QString exe{ QDir(dest).filePath("llama-server.exe") };
					if (!QFileInfo::exists(exe)) { Done(false, I18n::T("llama-server.exe が見つかりません。")); return; }
					if (flavor == "cpu") { activate(exe); return; }
					// Review fix 4: a new driver can report CUDA 13 for a card the CUDA 13 build no longer supports.
					// Only use the GPU build when llama-server really sees the NVIDIA GPU; otherwise install the CPU build.
					Report(I18n::T("GPU で動くか確認しています…"));
					auto* check{ new QProcess(this) };
					m_proc = check;
					check->setProcessChannelMode(QProcess::MergedChannels);
					WatchStart(check, [this](const QString& err) { Done(false, err); });
					connect(check, &QProcess::finished, this, [=](int, QProcess::ExitStatus)
						{
							const QString out{ QString::fromLocal8Bit(check->readAll()) };
							check->deleteLater();
							if (m_cancelled) { Done(false, I18n::T("中止しました。")); return; }
							// A device in the list ("  CUDA0: NVIDIA …"), not a message such as "failed to initialize CUDA".
							static const QRegularExpression device{ R"(^\s*CUDA\d+\s*:)", QRegularExpression::MultilineOption | QRegularExpression::CaseInsensitiveOption };
							if (out.contains(device)) { activate(exe); return; }
							QDir(dest).removeRecursively();
							Report(I18n::T("この PC の GPU では GPU 版が動かないため、CPU 版をインストールします…"));
							InstallLlamaFlavor("cpu");
						});
					check->start(exe, { "--list-devices" });
					// A hanging GPU driver must not leave the install running: after 60 s it counts as "no GPU" (CPU build).
					QTimer::singleShot(60000, check, [check] { if (check->state() != QProcess::NotRunning) check->kill(); });
				};
			auto extractMain = [=]
				{
					const QString zip{ tmp + "/" + QUrl(mainUrl).fileName() };   // named by version: a download that was cut off is never continued with another one
					Download(mainUrl, zip, mainSize, label, [=](bool ok, const QString& err)
						{
							if (!ok) { Done(false, err); return; }
							Report(I18n::T("展開しています…"));
							ExtractZip(zip, dest, [=](bool ok2, const QString& err2) { if (ok2) finish(); else Done(false, err2); });
						});
				};
			if (runtimeUrl.isEmpty()) { extractMain(); return; }
			const QString runtimeZip{ tmp + "/" + tag + "-" + QUrl(runtimeUrl).fileName() };
			Download(runtimeUrl, runtimeZip, runtimeSize, I18n::T("CUDA ランタイム"), [=](bool ok, const QString& err)
				{
					if (!ok) { Done(false, err); return; }
					ExtractZip(runtimeZip, dest, [=](bool ok2, const QString& err2) { if (ok2) extractMain(); else Done(false, err2); });
				});
		});
	p->start(Curl(), { "-sS", "-L", "-H", "Accept: application/vnd.github+json", LlamaReleases });
}

// ---- model ----------------------------------------------------------------------------------------------------------------

void AiSetup::InstallModel(const QString& key)
{
	if (m_running) return;
	ModelChoice m;
	for (const ModelChoice& c : Models()) if (c.key == key) m = c;
	if (m.key.isEmpty()) return;
	Begin(Tool::Model, QString(I18n::T("モデル %1 のサイズを確認しています…")).arg(m.file));
	const QString dir{ LlmClient::LlamaModelDir() };
	const QString target{ QDir(dir).filePath(m.file) };
	QDir().mkpath(dir);
	const qint64 need{ qint64(m.sizeGb * 1073741824.0 * 1.05) - QFileInfo(target + ".part").size() };
	const QStorageInfo disk(dir);
	if (!QFileInfo::exists(target) && disk.isValid() && disk.bytesAvailable() < need)
	{
		Done(false, QString(I18n::T("空き容量が足りません（必要: %1、空き: %2）。")).arg(FormatGb(need), FormatGb(disk.bytesAvailable())));
		return;
	}
	// Exact size from the Hugging Face file list, so the progress bar and the final check are right.
	auto* p{ new QProcess(this) };
	m_proc = p;
	connect(p, &QProcess::finished, this, [=](int, QProcess::ExitStatus)
		{
			qint64 size{ 0 };
			for (const QJsonValue& v : QJsonDocument::fromJson(p->readAllStandardOutput()).array())
			{
				const QJsonObject o{ v.toObject() };
				if (o.value("path").toString() == m.file)
					size = o.value("lfs").toObject().value("size").toInteger(o.value("size").toInteger());
			}
			p->deleteLater();
			if (m_cancelled) { Done(false, I18n::T("中止しました。")); return; }
			if (size > 0 && QFileInfo(target).size() == size)   // here already: several GB need not be loaded again
			{
				QSettings().setValue("llamaModelDir", QDir::toNativeSeparators(dir));
				Done(true, QString(I18n::T("モデルを保存しました: %1")).arg(QDir::toNativeSeparators(target)));
				return;
			}
			const QString url{ QString("https://huggingface.co/%1/resolve/main/%2").arg(m.repo, m.file) };
			Download(url, target, size, QString(I18n::T("モデル %1")).arg(m.file), [=](bool ok, const QString& err)
				{
					if (!ok) { Done(false, err); return; }
					QSettings().setValue("llamaModelDir", QDir::toNativeSeparators(dir));
					Done(true, QString(I18n::T("モデルを保存しました: %1")).arg(QDir::toNativeSeparators(target)));
				});
		});
	WatchStart(p, [this](const QString& err) { Done(false, err); });
	p->start(Curl(), { "-sS", "-L", QString("https://huggingface.co/api/models/%1/tree/main").arg(m.repo) });
}

void AiSetup::InstallLocalAi(const QString& modelKey)
{
	if (m_running) return;
	if (!LlmClient::LlamaServerExe().isEmpty()) { InstallModel(modelKey); return; }
	m_thenModel = modelKey;
	InstallLlamaServer();
}

// ---- sign-in ----------------------------------------------------------------------------------------------------------------

bool AiSetup::IsSigningIn(const QString& provider) const
{
	const auto it{ m_signIns.constFind(provider) };
	return it != m_signIns.constEnd() && it->proc && it->proc->state() != QProcess::NotRunning;
}

void AiSetup::SignIn(const QString& provider, const QString& program)
{
	if (IsSigningIn(provider)) return;
	QString exe;
	QStringList args;
	QProcessEnvironment env{ LlmClient::CliEnvironment() };
	if (provider == "claude") { exe = LlmClient::ClaudeCli(); args = { "auth", "login", "--claudeai" }; }
	else if (provider == "google") { exe = LlmClient::GoogleCli(); args = { "login" }; }
	if (!program.isEmpty()) exe = program;
	if (exe.isEmpty())
	{
		emit SignInFinished(provider, false, I18n::T("サインインに必要なプログラムが見つかりません。"));
		return;
	}
	auto* p{ new QProcess(this) };
	m_signIns[provider] = SignInJob{ p, {} };
	p->setProcessEnvironment(env);
	p->setProcessChannelMode(QProcess::MergedChannels);
	connect(p, &QProcess::readyRead, this, [this, p, provider]
		{
			QByteArray& out{ m_signIns[provider].out };
			out = (out + p->readAll()).right(64 * 1024);
		});
	connect(p, &QProcess::finished, this, [this, p, provider](int code, QProcess::ExitStatus st)
		{
			const QByteArray out{ m_signIns.value(provider).out + p->readAll() };
			const bool cancelled{ p->property("cancelled").toBool() }, timedOut{ p->property("timedOut").toBool() };
			p->deleteLater();
			m_signIns.remove(provider);
			if (cancelled) { emit SignInFinished(provider, false, QString()); return; }
			if (timedOut) { emit SignInFinished(provider, false, I18n::T("時間切れです。もう一度サインインしてください。")); return; }
			if (st == QProcess::NormalExit && code == 0) { emit SignInFinished(provider, true, I18n::T("サインインしました。")); return; }
			// The last non-empty line says why.
			QString why;
			for (const QByteArray& line : out.split('\n'))
			{
				const QByteArray t{ line.trimmed() };
				if (t.isEmpty()) continue;
				const QJsonObject o{ QJsonDocument::fromJson(t).object() };
				why = o.contains("error") ? o.value("error").toString() : QString::fromUtf8(t);
			}
			AppConfig::AppendNasDebugLog("SIGN_IN", QString("%1 exit %2").arg(provider).arg(code));
			emit SignInFinished(provider, false, I18n::T("サインインできませんでした。") + (why.isEmpty() ? QString() : " " + why.left(200)));
		});
	connect(p, &QProcess::errorOccurred, this, [this, p, provider](QProcess::ProcessError e)
		{
			if (e != QProcess::FailedToStart) return;
			const QString err{ p->errorString() };
			p->deleteLater();
			m_signIns.remove(provider);
			emit SignInFinished(provider, false, I18n::T("サインインできませんでした。") + " " + err);
		});
	QTimer::singleShot(12 * 60 * 1000, p, [p] { p->setProperty("timedOut", true); p->kill(); });
	p->start(exe, args);
}

void AiSetup::CancelSignIn(const QString& provider)
{
	if (!IsSigningIn(provider)) return;
	QProcess* p{ m_signIns[provider].proc };
	p->setProperty("cancelled", true);
	p->kill();
}

bool AiSetup::SignInHelp(const QString& provider)
{
	// Only the sign-in pages of these services are opened from a tool's output.
	static const QRegularExpression url{ R"(https://(?:claude\.com|claude\.ai|accounts\.google\.com)/[^\s"'<>\x1b\x07]+)" };
	const auto m{ url.match(QString::fromUtf8(m_signIns.value(provider).out)) };
	if (m.hasMatch()) { QDesktopServices::openUrl(QUrl(m.captured(0))); return true; }
	const QString exe{ provider == "claude" ? LlmClient::ClaudeCli() : provider == "google" ? LlmClient::GoogleCli() : QString() };
	if (exe.isEmpty()) return false;
	CancelSignIn(provider);
	// Quoted by hand: cmd takes & and ^ in a folder name for its own signs, and removes the outer quotes.
	QProcess terminal;
	terminal.setProgram("cmd.exe");
	terminal.setNativeArguments(QString("/k \"\"%1\" %2\"").arg(QDir::toNativeSeparators(exe), provider == "claude" ? "auth login --claudeai" : "login"));
	terminal.startDetached();
	return false;
}
