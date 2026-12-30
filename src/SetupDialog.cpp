#include "SetupDialog.h"
#include "I18n.h"
#include "LlmClient.h"
#include "Theme.h"
#include "UserName.h"
#include <QFrame>
#include <QHBoxLayout>
#include <QJsonDocument>
#include <QJsonObject>
#include <QLabel>
#include <QLineEdit>
#include <QProgressBar>
#include <QPushButton>
#include <QScrollArea>
#include <QVBoxLayout>

SetupDialog::SetupDialog(QWidget* parent) : QDialog(parent)
{
	setWindowTitle(I18n::T("はじめての設定"));
	resize(780, 600);
	Theme::ApplyDarkTitleBar(this);
	m_model = AiSetup::SuggestedModelKey(AiSetup::DetectPc());
	double modelGb{ 0 };
	for (const AiSetup::ModelChoice& m : AiSetup::Models()) if (m.key == m_model) modelGb = m.sizeGb;

	auto* outer{ new QVBoxLayout(this) };
	outer->setContentsMargins(22, 18, 22, 16);
	outer->setSpacing(12);
	const double pt{ Theme::ReadFontSettings().sizePt };   // follows the user's text size and zoom
	auto* nameTitle{ new QLabel(I18n::T("お名前またはニックネーム（任意）")) };
	nameTitle->setStyleSheet(QString("font-size: %1pt; font-weight: 700;").arg(pt + 1.5));
	m_name = new QLineEdit(UserName::Get());
	m_name->setMaxLength(UserName::MaxLength);
	m_name->setPlaceholderText(I18n::T("Skippy にどう呼ばれたいですか？"));
	m_name->setAccessibleName(nameTitle->text());
	outer->addWidget(nameTitle);
	outer->addWidget(m_name);
	auto* title{ new QLabel(I18n::T("使いたい AI を 1 つ選んでください")) };
	title->setStyleSheet(QString("font-size: %1pt; font-weight: 700;").arg(pt + 4.5));
	auto* sub{ new QLabel(I18n::T("1 つあれば使えます。ほかの AI は、あとから「設定」でいつでも追加できます。")) };
	sub->setWordWrap(true);
	outer->addWidget(title);
	outer->addWidget(sub);

	auto* list{ new QWidget };
	auto* rows{ new QVBoxLayout(list) };
	rows->setContentsMargins(0, 0, 6, 0);
	rows->setSpacing(10);
	rows->addWidget(MakeRow("claude", "Claude", I18n::T("Claude の有料アカウントが必要です。")));
	rows->addWidget(MakeRow("google", "Google Gemini", I18n::T("Google アカウントで使えます。")));
	rows->addWidget(MakeRow("llama", I18n::T("この PC の中で動く AI"),
		QString(I18n::T("アカウントは不要で、内容は外部に送信されません。約 %1 GB のダウンロードが必要です。")).arg(modelGb, 0, 'f', 1)));
	rows->addStretch(1);
	auto* scroll{ new QScrollArea };
	scroll->setWidgetResizable(true);
	scroll->setFrameShape(QFrame::NoFrame);
	scroll->setWidget(list);
	outer->addWidget(scroll, 1);

	auto* foot{ new QHBoxLayout };
	auto* later{ new QPushButton(I18n::T("あとで設定する")) };
	later->setObjectName("secondaryButton");
	later->setAutoDefault(false);
	connect(later, &QPushButton::clicked, this, &QDialog::reject);
	foot->addStretch(1);
	foot->addWidget(later);
	outer->addLayout(foot);

	AiSetup& a{ AiSetup::Instance() };
	connect(&a, &AiSetup::Progress, this, [this](AiSetup::Tool t, const QString& text, int pct)
		{
			Row& r{ m_rows[KeyOf(t)] };
			r.state = State::Installing;
			r.note = text;
			r.bar->setRange(0, pct < 0 ? 0 : 100);
			if (pct >= 0) r.bar->setValue(pct);
			DrawAll();
		});
	connect(&a, &AiSetup::Finished, this, [this](AiSetup::Tool t, bool ok, const QString& msg)
		{
			m_rows[KeyOf(t)].note = ok ? QString() : msg;
			Check(KeyOf(t));
			DrawAll();
		});
	connect(&a, &AiSetup::SignInFinished, this, [this](const QString& key, bool ok, const QString& msg)
		{
			if (!m_rows.contains(key)) return;
			m_rows[key].note = ok ? QString() : msg;
			if (!ok && m_rows[key].terminal)
				m_rows[key].note = I18n::T("開いた黒い画面の案内に従ってサインインしてください。終わったら黒い画面を閉じてください。");
			Check(key);
		});
	m_poll.setInterval(3000);
	connect(&m_poll, &QTimer::timeout, this, [this]
		{
			bool waiting{ false };
			for (const QString& k : { QString("claude"), QString("google") })
			{
				waiting = waiting || (m_rows[k].terminal && m_rows[k].state != State::Ready);
				if (m_rows[k].state == State::SignedOut) Check(k);
			}
			if (!waiting) m_poll.stop();
		});
	for (const QString& k : { "claude", "google", "llama" }) Check(k);
}

SetupDialog::~SetupDialog()
{
	// A sign-in check still running is killed by ~QWidget, and its finished handler would then use m_rows, which is gone.
	for (QProcess* p : findChildren<QProcess*>(Qt::FindDirectChildrenOnly)) p->disconnect(this);
}

void SetupDialog::done(int result)
{
	UserName::Set(m_name->text());
	QDialog::done(result);
}

QString SetupDialog::KeyOf(AiSetup::Tool t)
{
	return t == AiSetup::Tool::Claude ? "claude" : t == AiSetup::Tool::Antigravity ? "google" : "llama";
}

QWidget* SetupDialog::MakeRow(const QString& key, const QString& name, const QString& about)
{
	auto* card{ new QFrame };
	card->setObjectName("nasCard");
	auto* h{ new QHBoxLayout(card) };
	h->setContentsMargins(16, 12, 14, 12);
	h->setSpacing(14);
	auto* text{ new QVBoxLayout };
	text->setSpacing(6);
	auto* n{ new QLabel(name) };
	n->setStyleSheet(QString("font-size: %1pt; font-weight: 700;").arg(Theme::ReadFontSettings().sizePt + 1.5));
	auto* d{ new QLabel(about) };
	d->setWordWrap(true);
	Row r;
	r.status = new QLabel;
	r.status->setWordWrap(true);
	r.bar = new QProgressBar;
	r.bar->setVisible(false);
	text->addWidget(n);
	text->addWidget(d);
	text->addWidget(r.status);
	text->addWidget(r.bar);
	auto* buttons{ new QVBoxLayout };
	buttons->setSpacing(6);
	r.main = new QPushButton;
	r.main->setObjectName("primaryButton");
	r.main->setAccessibleName(name);
	r.other = new QPushButton;
	r.other->setObjectName("secondaryButton");
	for (QPushButton* b : { r.main, r.other })
	{
		b->setAutoDefault(false);
		b->setCursor(Qt::PointingHandCursor);
		b->setMinimumWidth(190);
		buttons->addWidget(b);
	}
	r.main->setMinimumHeight(38);
	buttons->addStretch(1);
	connect(r.main, &QPushButton::clicked, this, [this, key] { OnMain(key); });
	connect(r.other, &QPushButton::clicked, this, [this, key] { OnOther(key); });
	h->addLayout(text, 1);
	h->addLayout(buttons);
	m_rows.insert(key, r);
	return card;
}

void SetupDialog::SetState(const QString& key, State s)
{
	Row& r{ m_rows[key] };
	r.state = s;
	if (s == State::Ready) r.note.clear();
	Draw(key);
}

void SetupDialog::Check(const QString& key)
{
	AiSetup& a{ AiSetup::Instance() };
	if (key == "llama")
	{
		const bool busy{ a.IsBusy(AiSetup::Tool::LlamaServer) || a.IsBusy(AiSetup::Tool::Model) };
		SetState(key, busy ? State::Installing
			: LlmClient::LlamaServerExe().isEmpty() || LlmClient::LlamaModels().isEmpty() ? State::NotInstalled : State::Ready);
		return;
	}
	if (a.IsSigningIn(key)) { SetState(key, State::SigningIn); return; }
	const bool claude{ key == "claude" };
	if (a.IsBusy(claude ? AiSetup::Tool::Claude : AiSetup::Tool::Antigravity)) { SetState(key, State::Installing); return; }
	const QString exe{ claude ? LlmClient::ClaudeCli() : LlmClient::GoogleCli() };
	if (exe.isEmpty()) { SetState(key, State::NotInstalled); return; }
	if (m_rows[key].check) return;
	if (m_rows[key].state != State::SignedOut) SetState(key, State::Checking);
	auto* p{ new QProcess(this) };
	m_rows[key].check = p;
	p->setProcessEnvironment(LlmClient::CliEnvironment());
	auto done = [this, p, key](bool signedIn)
		{
			p->deleteLater();
			m_rows[key].check = nullptr;
			if (AiSetup::Instance().IsSigningIn(key)) SetState(key, State::SigningIn);
			else SetState(key, signedIn ? State::Ready : State::SignedOut);
		};
	connect(p, &QProcess::finished, this, [p, claude, done](int code, QProcess::ExitStatus)
		{
			const QByteArray out{ p->readAllStandardOutput() };
			if (!claude) { done(code == 0 && QString::fromUtf8(out).contains("Gemini", Qt::CaseInsensitive)); return; }
			const qsizetype b{ out.indexOf('{') }, e{ out.lastIndexOf('}') };
			done(b >= 0 && e > b && QJsonDocument::fromJson(out.mid(b, e - b + 1)).object().value("loggedIn").toBool());
		});
	connect(p, &QProcess::errorOccurred, this, [done](QProcess::ProcessError e) { if (e == QProcess::FailedToStart) done(false); });
	QTimer::singleShot(60 * 1000, p, [p] { p->kill(); });
	p->start(exe, claude ? QStringList{ "auth", "status", "--json" } : QStringList{ "usage" });
}

void SetupDialog::DrawAll()
{
	for (const QString& k : m_rows.keys()) Draw(k);
}

void SetupDialog::Draw(const QString& key)
{
	Row& r{ m_rows[key] };
	const bool installing{ AiSetup::Instance().IsRunning() };
	QString status, main, other;
	QString color{ "#9aa7bc" };
	bool enabled{ true };
	switch (r.state)
	{
	case State::Checking: status = I18n::T("確認しています…"); break;
	case State::NotInstalled:
		status = installing ? I18n::T("ほかのインストールが終わるまでお待ちください。") : I18n::T("まだインストールされていません。");
		main = I18n::T("インストール");
		enabled = !installing;
		break;
	case State::Installing: status = I18n::T("インストールしています…"); other = I18n::T("中止"); break;
	case State::SignedOut:
		status = I18n::T("インストール済みです。サインインすると使えます。");
		main = I18n::T("サインイン");
		break;
	case State::SigningIn:
		status = I18n::T("開いたブラウザの画面でサインインしてください。終わったらこの画面に戻ってください。");
		color = "#e8c07d";
		other = I18n::T("ブラウザが開かないとき");
		break;
	case State::Ready: status = I18n::T("準備ができました。"); main = I18n::T("この AI を使う"); color = "#7fd1a0"; break;
	}
	if (!r.note.isEmpty())
	{
		if (r.state == State::Installing) status = r.note;
		else { status = r.note; color = "#e8a07d"; }
	}
	r.status->setText(status);
	r.status->setStyleSheet(QString("color: %1; font-weight: 600;").arg(color));
	r.main->setText(main);
	r.main->setVisible(!main.isEmpty());
	r.main->setEnabled(enabled);
	r.other->setText(other);
	r.other->setVisible(!other.isEmpty());
	r.bar->setVisible(r.state == State::Installing);
}

void SetupDialog::OnMain(const QString& key)
{
	Row& r{ m_rows[key] };
	r.note.clear();
	AiSetup& a{ AiSetup::Instance() };
	if (r.state == State::Ready) { m_chosen = key; accept(); return; }
	if (r.state == State::SignedOut)
	{
		r.terminal = false;
		SetState(key, State::SigningIn);
		a.SignIn(key);
		return;
	}
	if (r.state != State::NotInstalled || a.IsRunning()) return;
	SetState(key, State::Installing);
	if (key == "claude") a.InstallClaude();
	else if (key == "google") a.InstallAntigravity();
	else a.InstallLocalAi(m_model);
}

void SetupDialog::OnOther(const QString& key)
{
	AiSetup& a{ AiSetup::Instance() };
	if (m_rows[key].state == State::Installing) { a.Cancel(); return; }
	m_rows[key].terminal = !a.SignInHelp(key);
	if (m_rows[key].terminal) m_poll.start();   // the terminal window is not ours: look for the finished sign-in ourselves
}
