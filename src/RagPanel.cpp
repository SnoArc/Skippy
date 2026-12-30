#include "RagPanel.h"
#include "I18n.h"
#include "AppConfig.h"
#include "Bubble.h"
#include "RagIngest.h"
#include "RagMask.h"
#include "Retriever.h"

#include <QDate>
#include <QDateTime>
#include <QDesktopServices>
#include <QDialog>
#include <QDialogButtonBox>
#include <QDir>
#include <QFile>
#include <QFileDialog>
#include <QFileInfo>
#include <QFont>
#include <QHBoxLayout>
#include <QHeaderView>
#include <QInputDialog>
#include <QJsonDocument>
#include <QLabel>
#include <QLocale>
#include <QListWidget>
#include <QMap>
#include <QMessageBox>
#include <QProcessEnvironment>
#include <QPushButton>
#include <QRegularExpression>
#include <QSet>
#include <QSettings>
#include <QSplitter>
#include <QStandardPaths>
#include <QTableWidget>
#include <QTextBrowser>
#include <QTreeWidget>
#include <QUrl>
#include <QVBoxLayout>
#include <functional>
#include <utility>

namespace
{
	constexpr int RKind{ Qt::UserRole };        // group | section | doc | dochead
	constexpr int RCorpus{ Qt::UserRole + 1 };  // group | docs | <section id>
	constexpr int RKey{ Qt::UserRole + 2 };     // section id | doc id | docId\x1fheadingPath
	constexpr int RPath{ Qt::UserRole + 3 };    // section folder | doc .md path
	constexpr int RScope{ Qt::UserRole + 4 };   // "personal" | "shared"
	constexpr int RBad{ Qt::UserRole + 5 };     // section: its document list exists but cannot be read

	int g_panelOpId{ 5000000 };

	// unreadable: collects a file that exists but cannot be read, so it is not mistaken for an empty one.
	QJsonObject ReadJson(const QString& path, QStringList* unreadable = nullptr)
	{
		QFile f(path);
		const QJsonDocument doc{ f.open(QIODevice::ReadOnly) ? QJsonDocument::fromJson(f.readAll()) : QJsonDocument{} };
		if (unreadable && !doc.isObject() && f.exists()) *unreadable << QDir::toNativeSeparators(path);
		return doc.object();
	}

	// A document whose text cannot be read says so in the preview instead of looking empty.
	QString ReadText(const QString& path)
	{
		QFile f(path);
		return f.open(QIODevice::ReadOnly) ? QString::fromUtf8(f.readAll()) : I18n::T("⚠ 読み込めません: ") + QDir::toNativeSeparators(path);
	}

	QString CheckKey(const QTreeWidgetItem* it)
	{
		return it->data(0, RCorpus).toString() + ":" + it->data(0, RKind).toString() + ":" + it->data(0, RKey).toString();
	}

	struct MdLine { QString text; QString path; bool heading; int depth; };

	QList<MdLine> HeadingPaths(const QString& md)
	{
		static const QRegularExpression h{ R"(^(#{1,6})\s+(.*)$)" };
		QList<MdLine> out;
		QStringList heads;
		for (const QString& line : md.split('\n'))
		{
			auto m{ h.match(line) };
			if (m.hasMatch())
			{
				int level{ (int)m.captured(1).size() };
				heads = heads.mid(0, level - 1);
				heads << m.captured(2).trimmed();
				out << MdLine{ line, heads.join(" > "), true, (int)heads.size() };
			}
			else out << MdLine{ line, heads.join(" > "), false, (int)heads.size() };
		}
		return out;
	}

	bool UnderPath(const QString& path, const QString& node)
	{
		return path == node || path.startsWith(node + " > ");
	}

	// Shows imported documents: nothing in them may open a file or program, or load a picture from a file or server.
	class DocView : public QTextBrowser
	{
	public:
		using QTextBrowser::QTextBrowser;
		QVariant loadResource(int, const QUrl&) override { return {}; }
	};

	QProcessEnvironment RagEnvironment()
	{
		QProcessEnvironment env{ QProcessEnvironment::systemEnvironment() };
		env.insert("PRAG_SHARED_RAG", QDir::toNativeSeparators(AppConfig::SharedRagDir()));
		env.insert("PRAG_PERSONAL_RAG", QDir::toNativeSeparators(AppConfig::PersonalRagDir()));
		env.insert("PRAG_LANG", I18n::English() ? "en" : "ja");
		return env;
	}

	QString BackupDir()
	{
		return QSettings().value("ragBackupDir", QStandardPaths::writableLocation(QStandardPaths::DocumentsLocation)).toString();
	}

	QPushButton* SmallButton(const QString& text, const QString& tip)
	{
		auto* b{ new QPushButton(text) };
		b->setObjectName("ragButton");
		b->setToolTip(tip);
		b->setCursor(Qt::PointingHandCursor);
		b->setAutoDefault(false);
		return b;
	}
}

// A program that ends now must not report to a window that is half gone.
RagPanel::~RagPanel()
{
	for (QProcess* p : { &m_check, &m_tool })
	{
		p->disconnect(this);
		if (p->state() != QProcess::NotRunning) { p->kill(); p->waitForFinished(1000); }
	}
}

RagPanel::RagPanel(QWidget* parent) : QWidget(parent)
{
	setObjectName("ragPanel");
	setMinimumWidth(260);

	auto* v{ new QVBoxLayout(this) };
	v->setContentsMargins(10, 12, 10, 14);
	v->setSpacing(6);

	auto* title{ new QLabel(I18n::T("ナレッジベース")) };
	title->setObjectName("sectionLabel");
	v->addWidget(title);

	m_hint = new QLabel;
	m_hint->setObjectName("ragHint");
	m_hint->setWordWrap(true);
	v->addWidget(m_hint);

	// Two-row compact toolbar so buttons never overflow horizontally
	auto* toolsRow1{ new QHBoxLayout };
	toolsRow1->setSpacing(4);
	m_addSection = SmallButton(I18n::T("＋ セクション"), I18n::T("個人または共有の RAG セクションを新規作成します"));
	m_addDoc = SmallButton(I18n::T("＋ 資料"), I18n::T("選択中のセクションに URL・PDF・Word・Excel・テキストを追加します"));
	m_update = SmallButton(I18n::T("更新確認"), I18n::T("元 URL やファイルが取り込み後に更新されていないか確認します"));
	toolsRow1->addWidget(m_addSection);
	toolsRow1->addWidget(m_addDoc);
	toolsRow1->addWidget(m_update);
	toolsRow1->addStretch(1);
	v->addLayout(toolsRow1);

	auto* toolsRow2{ new QHBoxLayout };
	toolsRow2->setSpacing(4);
	m_rename = SmallButton(I18n::T("名前変更"), I18n::T("選択中のセクションまたは資料の名前を変更します"));
	m_delete = SmallButton(I18n::T("削除"), I18n::T("選択中のセクションまたは資料とインデックスを削除します"));
	toolsRow2->addWidget(m_rename);
	toolsRow2->addWidget(m_delete);
	toolsRow2->addStretch(1);
	v->addLayout(toolsRow2);

	auto* toolsRow3{ new QHBoxLayout };
	toolsRow3->setSpacing(4);
	m_backup = SmallButton(I18n::T("バックアップ…"), I18n::T("ナレッジベース全体（個人と共有）を 1 つのファイルに保存します"));
	m_restore = SmallButton(I18n::T("復元…"), I18n::T("バックアップのファイルから、選んだセクションを元に戻します"));
	toolsRow3->addWidget(m_backup);
	toolsRow3->addWidget(m_restore);
	toolsRow3->addStretch(1);
	v->addLayout(toolsRow3);
	connect(m_backup, &QPushButton::clicked, this, [this] { Backup(); });
	connect(m_restore, &QPushButton::clicked, this, [this] { Restore(); });
	connect(&m_tool, &QProcess::errorOccurred, this, [this](QProcess::ProcessError e)
		{
			if (e != QProcess::FailedToStart) return;
			m_busy->setVisible(false);
			UpdateButtons();
			QMessageBox::warning(this, m_toolTitle, AppConfig::RagStartError(m_tool.program(), m_tool.errorString()));
		}, Qt::QueuedConnection);
	connect(&m_tool, &QProcess::finished, this, [this](int, QProcess::ExitStatus)
		{
			m_busy->setVisible(false);
			UpdateButtons();
			const QByteArray out{ m_tool.readAllStandardOutput() };
			const QJsonObject o{ QJsonDocument::fromJson(out.mid(out.indexOf('{'))).object() };
			if (o.value("ok").toBool()) { const auto done{ std::exchange(m_toolDone, nullptr) }; done(o); return; }   // done may start the next run
			static const QRegularExpression type{ R"(^\w+Exception: )" };
			QString err{ o.value("error").toString().remove(type) };
			if (err.isEmpty()) err = I18n::T("途中で止まりました。もう一度お試しください。\n") + QString::fromUtf8(m_tool.readAllStandardError()).trimmed().right(400);
			QMessageBox::warning(this, m_toolTitle, err);
			Load();
		});

	connect(m_addSection, &QPushButton::clicked, this, &RagPanel::AddSection);
	connect(m_addDoc, &QPushButton::clicked, this, &RagPanel::AddDocument);
	connect(m_update, &QPushButton::clicked, this, &RagPanel::UpdateCurrent);
	connect(m_rename, &QPushButton::clicked, this, &RagPanel::RenameCurrent);
	connect(m_delete, &QPushButton::clicked, this, &RagPanel::DeleteCurrent);

	connect(&m_check, &QProcess::errorOccurred, this, [this](QProcess::ProcessError e)
		{
			if (e != QProcess::FailedToStart) return;   // the others also emit finished
			m_busy->setVisible(false);
			UpdateButtons();
			QMessageBox::warning(this, I18n::T("更新確認"), I18n::T("更新確認に失敗しました: ") + AppConfig::RagStartError(m_check.program(), m_check.errorString()));
		}, Qt::QueuedConnection);
	connect(&m_check, &QProcess::finished, this, [this](int, QProcess::ExitStatus)
		{
			m_busy->setVisible(false);
			UpdateButtons();
			QByteArray out{ m_check.readAllStandardOutput() };
			QJsonObject o{ QJsonDocument::fromJson(out.mid(out.indexOf('{'))).object() };
			if (!o.value("ok").toBool())
			{
				QMessageBox::warning(this, I18n::T("更新確認"), I18n::T("更新確認に失敗しました: ") + o.value("error").toString()
					+ QString::fromUtf8(m_check.readAllStandardError()).right(400));
				return;
			}
			ShowUpdateCheck(o.value("docs").toArray(), m_checkSection);
		});

	m_tree = new QTreeWidget;
	m_tree->setObjectName("ragTree");
	m_tree->setHeaderHidden(true);
	m_tree->setFrameShape(QFrame::NoFrame);
	m_tree->setUniformRowHeights(true);
	m_tree->setVerticalScrollMode(QAbstractItemView::ScrollPerPixel);
	m_tree->setIndentation(16);
	m_tree->setTextElideMode(Qt::ElideRight);

	auto* viewBox{ new QWidget };
	auto* vv{ new QVBoxLayout(viewBox) };
	vv->setContentsMargins(0, 0, 0, 0);
	vv->setSpacing(4);
	m_view = new DocView;
	m_view->setObjectName("ragView");
	m_view->setOpenLinks(false);
	connect(m_view, &QTextBrowser::anchorClicked, this, [](const QUrl& u)
		{
			if (u.scheme() == "http" || u.scheme() == "https") QDesktopServices::openUrl(u);
		});
	m_view->setFrameShape(QFrame::NoFrame);
	m_view->setLineWrapMode(QTextEdit::WidgetWidth);
	m_view->setWordWrapMode(QTextOption::WrapAtWordBoundaryOrAnywhere);
	m_view->document()->setDocumentMargin(12);
	m_view->document()->setDefaultStyleSheet(
		"body { color: #cbd5e1; line-height: 1.52; }"
		"h1, h2, h3 { color: #e8eef6; font-weight: 700; }"
		"pre { background-color: #161b26; border: 1px solid #252e40; padding: 8px 10px; margin: 6px 0; "
		"      font-family: 'Cascadia Mono', 'Consolas', monospace; font-size: 8.8pt; white-space: pre-wrap; }"
		"code { background-color: #1f2738; font-family: 'Cascadia Mono', 'Consolas', monospace; font-size: 8.8pt; color: #a6c2f5; }"
		"blockquote { color: #8492a6; border-left: 2px solid #5b8def; margin: 6px 0; padding-left: 10px; }"
		"a { color: #8cb2f0; }");
	m_view->setPlaceholderText(I18n::T("セクションまたは資料を選択すると内容を表示します。"));
	vv->addWidget(m_view, 1);

	auto* redRow{ new QHBoxLayout };
	redRow->setSpacing(4);
	m_redact = SmallButton(I18n::T("選択部分を墨消し"), I18n::T("選択した文字をプレビューおよび AI への送信内容から伏せ字にします"));
	m_redactions = SmallButton(I18n::T("墨消し一覧…"), I18n::T("このセクションの墨消し設定を確認・解除します"));
	redRow->addWidget(m_redact);
	redRow->addWidget(m_redactions);
	redRow->addStretch(1);
	vv->addLayout(redRow);

	connect(m_redact, &QPushButton::clicked, this, &RagPanel::RedactSelection);
	connect(m_redactions, &QPushButton::clicked, this, &RagPanel::EditRedactions);
	connect(m_view, &QTextBrowser::selectionChanged, this, &RagPanel::UpdateButtons);

	m_busy = new QLabel;
	m_busy->setObjectName("ragHint");
	m_busy->setWordWrap(true);
	m_busy->setVisible(false);

	auto* split{ new QSplitter(Qt::Vertical) };
	split->addWidget(m_tree);
	split->addWidget(viewBox);
	split->setStretchFactor(0, 1);
	split->setStretchFactor(1, 1);
	v->addWidget(split, 1);
	v->addWidget(m_busy);

	connect(m_tree, &QTreeWidget::currentItemChanged, this, [this](QTreeWidgetItem* it)
		{
			if (it) ShowContent(it);
			UpdateButtons();
		});
	connect(m_tree, &QTreeWidget::itemChanged, this, [this](QTreeWidgetItem*, int) { if (!m_loading) SaveChecks(); });

	SetActive(true);
}

void RagPanel::SetBackend(Retriever* retriever)
{
	m_retriever = retriever;
	connect(m_retriever, &Retriever::Result, this, [this](int id, const QJsonObject&)
		{
			if (id != m_opId) return;
			m_busy->setVisible(false);
			Load();
		});
	connect(m_retriever, &Retriever::Error, this, [this](int id, const QString& err)
		{
			if (id != m_opId) return;
			m_busy->setVisible(false);
			QMessageBox::warning(this, I18n::T("ナレッジベース"), err);
			Load();
		});
}

void RagPanel::Load()
{
	QString current{ m_tree->currentItem() ? CheckKey(m_tree->currentItem()) : QString() };
	m_loading = true;
	m_tree->clear();

	const QString personalDir{ AppConfig::PersonalRagDir() };
	const QString sharedDir{ AppConfig::SharedRagDir() };

	m_unreadable.clear();
	m_redacted = ReadJson(sharedDir + "/redactions.json", &m_unreadable["shared"]);
	const QJsonObject personalRed{ ReadJson(personalDir + "/redactions.json", &m_unreadable["personal"]) };
	for (auto it{ personalRed.begin() }; it != personalRed.end(); ++it) m_redacted.insert(it.key(), it.value());

	const QJsonArray personal{ ReadJson(personalDir + "/registry.json", &m_unreadable["personal"]).value("sections").toArray() };
	const QJsonArray shared{ ReadJson(sharedDir + "/registry.json", &m_unreadable["shared"]).value("sections").toArray() };

	auto addGroupHeader = [this](const QString& text, const QString& tip, const QString& scope)
		{
			auto* h{ new QTreeWidgetItem(m_tree, { m_unreadable.value(scope).isEmpty() ? text : "⚠ " + text + I18n::T("（読み込めません）") }) };
			h->setData(0, RKind, "group");
			h->setData(0, RCorpus, "group");
			h->setData(0, RScope, scope);
			h->setFlags(Qt::ItemIsEnabled | Qt::ItemIsSelectable);
			QFont f{ h->font(0) };
			f.setBold(true);
			h->setFont(0, f);
			h->setForeground(0, QColor("#c9a48f"));
			h->setToolTip(0, tip);
		};

	auto addSectionNode = [this](const QJsonObject& s, bool isPersonal, const QString& rootDir)
		{
			if (s.value("kind").toString() != "docs") return;
			QString name{ QFileInfo(s.value("dir").toString()).fileName() };
			if (name.isEmpty()) name = QFileInfo(s.value("id").toString()).fileName();
			QString dir{ rootDir + "/" + name };
			auto* root{ new QTreeWidgetItem(m_tree, { s.value("title").toString() }) };
			root->setData(0, RKind, "section");
			root->setData(0, RCorpus, "docs");
			root->setData(0, RKey, s.value("id").toString());
			root->setData(0, RPath, dir);
			root->setData(0, RScope, isPersonal ? "personal" : "shared");
			root->setFlags(root->flags() | Qt::ItemIsUserCheckable | Qt::ItemIsAutoTristate);
			root->setCheckState(0, Qt::Checked);
			AddDocs(root, dir);
		};

	addGroupHeader(I18n::T("共有"),
		I18n::T("共有セクション（設定でフォルダを指定できます）。\nフォルダ: ") + QDir::toNativeSeparators(sharedDir), "shared");
	for (const QJsonValue& x : shared) addSectionNode(x.toObject(), false, sharedDir);

	addGroupHeader(I18n::T("個人（自分のみ）"),
		I18n::T("この Windows ユーザー専用の保存領域です。\nフォルダ: ") + QDir::toNativeSeparators(personalDir), "personal");
	for (const QJsonValue& x : personal) addSectionNode(x.toObject(), true, personalDir);

	const QStringList off{ QSettings().value("ragUnchecked").toStringList() };
	QTreeWidgetItem* select{ nullptr };
	std::function<void(QTreeWidgetItem*)> walk = [&](QTreeWidgetItem* it)
		{
			if (!current.isEmpty() && CheckKey(it) == current) select = it;
			if (it->childCount() == 0)
			{
				if ((it->flags() & Qt::ItemIsUserCheckable) && off.contains(CheckKey(it)))
					it->setCheckState(0, Qt::Unchecked);
				return;
			}
			for (int i{ 0 }; i < it->childCount(); i++) walk(it->child(i));
		};
	for (int i{ 0 }; i < m_tree->topLevelItemCount(); i++) walk(m_tree->topLevelItem(i));

	m_loading = false;
	if (select)
	{
		for (QTreeWidgetItem* p{ select->parent() }; p; p = p->parent()) p->setExpanded(true);
		m_tree->setCurrentItem(select);
	}
	else m_view->clear();
	UpdateButtons();
}

void RagPanel::AddDocs(QTreeWidgetItem* root, const QString& dir)
{
	QString sid{ root->data(0, RKey).toString() };
	QStringList bad;
	const QJsonArray docs{ ReadJson(dir + "/docs.json", &bad).value("docs").toArray() };
	if (!bad.isEmpty())
	{
		root->setData(0, RBad, bad);
		root->setToolTip(0, I18n::T("⚠ 読み込めません: ") + bad.join('\n'));
		return;
	}
	for (const QJsonValue& dv : docs)
	{
		QJsonObject d{ dv.toObject() };
		auto* it{ new QTreeWidgetItem(root, { d.value("title").toString() }) };
		it->setData(0, RKind, "doc");
		it->setData(0, RCorpus, sid);
		it->setData(0, RKey, d.value("id").toString());
		it->setData(0, RPath, dir + "/docs/" + QFileInfo(d.value("id").toString()).fileName() + ".md");   // a file name, never a path
		it->setToolTip(0, QString(I18n::T("%1: %2\n追加日時 %3 · %4 文字 · %5 チャンク"))
			.arg(d.value("source_type").toString(), d.value("source").toString(),
				d.value("added").toString().left(16).replace('T', ' '))
			.arg(d.value("chars").toInt()).arg(d.value("chunks").toInt()));
		it->setFlags(it->flags() | Qt::ItemIsUserCheckable);
		it->setCheckState(0, Qt::Checked);

		QList<MdLine> lines{ HeadingPaths(ReadText(it->data(0, RPath).toString())) };
		QMap<int, QStringList> byDepth;
		for (const MdLine& l : lines)
			if (l.heading && !byDepth[l.depth].contains(l.path)) byDepth[l.depth] << l.path;
		int top{ 1 };
		while (byDepth.value(top).size() == 1 && byDepth.contains(top + 1)) top++;
		const QStringList tops{ byDepth.value(top) };
		if (tops.size() < 2) continue;

		it->setFlags(it->flags() | Qt::ItemIsAutoTristate);
		bool second{ tops.size() <= 40 };
		for (const QString& path : tops)
		{
			auto* h{ new QTreeWidgetItem(it, { path.section(" > ", -1) }) };
			h->setData(0, RKind, "dochead");
			h->setData(0, RCorpus, sid);
			h->setData(0, RKey, d.value("id").toString() + QChar(0x1f) + path);
			h->setData(0, RPath, it->data(0, RPath));
			h->setToolTip(0, path);
			h->setFlags(h->flags() | Qt::ItemIsUserCheckable | Qt::ItemIsAutoTristate);
			h->setCheckState(0, Qt::Checked);
			if (!second) continue;

			QStringList subs;
			for (const QString& sp : byDepth.value(top + 1)) if (UnderPath(sp, path)) subs << sp;
			if (subs.size() < 2 || subs.size() > 40) continue;
			for (const QString& sp : subs)
			{
				auto* c{ new QTreeWidgetItem(h, { sp.section(" > ", -1) }) };
				c->setData(0, RKind, "dochead");
				c->setData(0, RCorpus, sid);
				c->setData(0, RKey, d.value("id").toString() + QChar(0x1f) + sp);
				c->setData(0, RPath, it->data(0, RPath));
				c->setToolTip(0, sp);
				c->setFlags(c->flags() | Qt::ItemIsUserCheckable);
				c->setCheckState(0, Qt::Checked);
			}
		}
	}
	if (docs.isEmpty()) root->setToolTip(0, I18n::T("まだ資料がありません。「＋ 資料」から追加してください。"));
}

QString RagPanel::Mask(const QString& section, QString text, bool piece) const
{
	QStringList secrets;
	for (const QJsonValue& v : m_redacted.value(section).toArray()) secrets << v.toString();
	return RagMask::Apply(text, secrets, piece);
}

QTreeWidgetItem* RagPanel::SectionOf(QTreeWidgetItem* it) const
{
	while (it && it->parent()) it = it->parent();
	return it;
}

void RagPanel::ShowContent(QTreeWidgetItem* it)
{
	QString kind{ it->data(0, RKind).toString() }, key{ it->data(0, RKey).toString() };
	// Without the 墨消し list the text cannot be masked, so show the reason instead of the text.
	const QStringList bad{ m_unreadable.value(SectionOf(it)->data(0, RScope).toString()) + it->data(0, RBad).toStringList() };
	if (!bad.isEmpty())
	{
		m_view->setPlainText(I18n::T("ナレッジベースのファイルを読み込めないため、内容を表示できません。資料は削除されていません。\n"
			"ほかの PC やソフトが使用中の場合は、少し待ってから開き直してください。\n"
			"ファイルが壊れている場合は、同じフォルダにある同じ名前の .bak ファイルから元に戻せます。\n\n") + bad.join('\n'));
		return;
	}
	if (kind == "group")
	{
		bool personal{ it->data(0, RScope).toString() == "personal" };
		m_view->setMarkdown(personal
			? I18n::T("# 個人（自分のみ）\n\nこの PC のログインユーザー専用に保存されるナレッジです。\n\n"
			  "- **＋ セクション** から「個人」を選ぶとここにセクションを作成できます。\n"
			  "- チェックを入れたセクション・資料・見出しが **RAG検索** の対象になります。\n\n"
			  "保存先: `") + QDir::toNativeSeparators(AppConfig::PersonalRagDir()) + "`"
			: I18n::T("# 共有\n\nチームで共有できるナレッジです（設定で共有フォルダを指定可能）。\n\n"
			  "保存先: `") + QDir::toNativeSeparators(AppConfig::SharedRagDir()) + "`");
		return;
	}
	QTreeWidgetItem* root{ SectionOf(it) };
	QString sid{ root->data(0, RKey).toString() };
	QString md;

	if (kind == "section")
	{
		QString dir{ it->data(0, RPath).toString() };
		md = "# " + it->text(0) + "\n\n";
		const QJsonArray docs{ ReadJson(dir + "/docs.json").value("docs").toArray() };
		md += docs.isEmpty()
			? QString(I18n::T("まだ資料がありません。**＋ 資料** から URL・PDF・Word・Excel・テキストを追加できます。\n"))
			: QString(I18n::T("登録資料: %1 件\n\n")).arg(docs.size());
		for (const QJsonValue& dv : docs)
		{
			QJsonObject d{ dv.toObject() };
			md += QString(I18n::T("- **%1** — %2 · %3 (%4, %5 文字)\n"))
				.arg(d.value("title").toString(), d.value("source_type").toString(),
					d.value("source").toString(), d.value("added").toString().left(10))
				.arg(d.value("chars").toInt());
		}
	}
	else if (kind == "dochead")
	{
		static const QRegularExpression pageMark{ "<!--\\s*p\\.(\\d+)\\s*-->" };
		QString node{ key.section(QChar(0x1f), 1) };
		QStringList keep;
		QString lastPage;
		for (const MdLine& l : HeadingPaths(ReadText(it->data(0, RPath).toString())))
		{
			if (pageMark.match(l.text).hasMatch()) { lastPage = l.text; continue; }
			if (!UnderPath(l.path, node)) continue;
			if (!lastPage.isEmpty()) { keep << lastPage; lastPage.clear(); }
			keep << l.text;
		}
		md = keep.join('\n');
		md.replace(pageMark, "*(p.\\1)*");
	}
	else if (kind == "doc")
	{
		static const QRegularExpression pageMark{ "<!--\\s*p\\.(\\d+)\\s*-->" };
		md = ReadText(it->data(0, RPath).toString());
		md.replace(pageMark, "*(p.\\1)*");
	}

	md = Mask(sid, md, kind == "dochead");   // one part of a document: hidden text can go on above or below it
	if (md.size() > 300000) m_view->setPlainText(md);
	else m_view->setMarkdown(SanitizeMarkdownForQt(md));
}

QJsonArray RagPanel::Selection() const
{
	QJsonArray out;
	for (int i{ 0 }; i < m_tree->topLevelItemCount(); i++)
	{
		QTreeWidgetItem* root{ m_tree->topLevelItem(i) };
		if (root->data(0, RCorpus).toString() != "docs") continue;
		if (root->checkState(0) == Qt::Unchecked || root->childCount() == 0) continue;
		QString sid{ root->data(0, RKey).toString() };
		if (root->checkState(0) == Qt::Checked)
		{
			out.append(QJsonObject{ { "corpus", sid }, { "all", true } });
			continue;
		}
		QJsonArray docs, parts;
		for (int j{ 0 }; j < root->childCount(); j++)
		{
			QTreeWidgetItem* doc{ root->child(j) };
			if (doc->checkState(0) == Qt::Checked) { docs.append(doc->data(0, RKey).toString()); continue; }
			if (doc->checkState(0) == Qt::Unchecked) continue;
			for (int k{ 0 }; k < doc->childCount(); k++)
			{
				QTreeWidgetItem* h{ doc->child(k) };
				auto add = [&](QTreeWidgetItem* x)
					{
						QString key{ x->data(0, RKey).toString() };
						parts.append(QJsonArray{ key.section(QChar(0x1f), 0, 0), key.section(QChar(0x1f), 1) });
					};
				if (h->checkState(0) == Qt::Checked) add(h);
				else if (h->checkState(0) == Qt::PartiallyChecked)
					for (int m{ 0 }; m < h->childCount(); m++)
						if (h->child(m)->checkState(0) == Qt::Checked) add(h->child(m));
			}
		}
		if (docs.isEmpty() && parts.isEmpty()) continue;
		out.append(QJsonObject{ { "corpus", sid }, { "docs", docs }, { "parts", parts } });
	}
	return out;
}

QList<QPair<QString, QString>> RagPanel::UserSections() const
{
	QList<QPair<QString, QString>> out;
	for (int i{ 0 }; i < m_tree->topLevelItemCount(); i++)
		if (m_tree->topLevelItem(i)->data(0, RCorpus).toString() == "docs")
			out << qMakePair(m_tree->topLevelItem(i)->data(0, RKey).toString(), m_tree->topLevelItem(i)->text(0));
	return out;
}

QStringList RagPanel::SelectionSummary() const
{
	QHash<QString, QString> titles;
	for (int i{ 0 }; i < m_tree->topLevelItemCount(); i++)
		titles.insert(m_tree->topLevelItem(i)->data(0, RKey).toString(), m_tree->topLevelItem(i)->text(0));
	QStringList out;
	for (const QJsonValue& v : Selection())
	{
		QJsonObject e{ v.toObject() };
		QString sid{ e.value("corpus").toString() };
		QString name{ titles.value(sid, sid) };
		if (e.value("all").toBool()) { out << name + I18n::T(": すべて"); continue; }
		QStringList parts;
		if (!e.value("docs").toArray().isEmpty())
			parts << QString(I18n::T("%1 資料")).arg(e.value("docs").toArray().size());
		if (!e.value("parts").toArray().isEmpty())
			parts << QString(I18n::T("%1 見出し")).arg(e.value("parts").toArray().size());
		out << name + ": " + parts.join(", ");
	}
	return out;
}

void RagPanel::SetActive(bool ragMode)
{
	m_hint->setText(ragMode
		? I18n::T("RAG検索 有効: チェックを入れたセクション／見出しだけを対象に検索します。")
		: I18n::T("RAG検索 待機中: モードを「RAG検索」に切り替えるとチェック項目が使用されます。"));
}

void RagPanel::SaveChecks() const
{
	QStringList off;
	QSet<QString> shown;   // sections whose documents are in the tree
	for (int i{ 0 }; i < m_tree->topLevelItemCount(); i++)
		if (const auto* root{ m_tree->topLevelItem(i) }; root->childCount() > 0) shown << root->data(0, RKey).toString();
	// The shared folder may be offline or a list locked: keep the choices of everything that is not shown now.
	for (const QString& key : QSettings().value("ragUnchecked").toStringList())
		if (!key.startsWith("docs:section:") && !shown.contains(key.section(':', 0, 0))) off << key;
	std::function<void(QTreeWidgetItem*)> walk = [&](QTreeWidgetItem* it)
		{
			if (it->childCount() == 0)
			{
				if ((it->flags() & Qt::ItemIsUserCheckable) && it->checkState(0) == Qt::Unchecked) off << CheckKey(it);
				return;
			}
			for (int i{ 0 }; i < it->childCount(); i++) walk(it->child(i));
		};
	for (int i{ 0 }; i < m_tree->topLevelItemCount(); i++) walk(m_tree->topLevelItem(i));
	QSettings().setValue("ragUnchecked", off);
}

void RagPanel::UpdateButtons()
{
	QTreeWidgetItem* it{ m_tree->currentItem() };
	QTreeWidgetItem* root{ SectionOf(it) };
	if (root && root->data(0, RKind).toString() == "group") root = nullptr;
	QString skind{ root ? root->data(0, RCorpus).toString() : QString() };
	QString kind{ it ? it->data(0, RKind).toString() : QString() };
	bool busy{ m_busy->isVisible() };
	bool isUserSection{ skind == "docs" };

	m_addSection->setEnabled(!busy);
	m_addDoc->setEnabled(!busy && !UserSections().isEmpty());
	m_update->setEnabled(!busy && isUserSection && m_check.state() == QProcess::NotRunning);
	m_backup->setEnabled(!busy);
	m_restore->setEnabled(!busy);
	m_rename->setEnabled(!busy && it && ((kind == "section" && isUserSection) || kind == "doc"));
	m_delete->setEnabled(!busy && it && ((kind == "section" && isUserSection) || kind == "doc"));
	m_redact->setEnabled(!busy && root && m_view->textCursor().hasSelection());
	m_redactions->setEnabled(!busy && root && !m_redacted.value(root->data(0, RKey).toString()).toArray().isEmpty());
}

void RagPanel::RunOp(const QJsonObject& op, const QString& busyText)
{
	if (!m_retriever) return;
	m_opId = ++g_panelOpId;
	m_busy->setText(busyText + (m_retriever->IsReady() ? QString() : I18n::T("（検索エンジンの起動待ち…）")));
	m_busy->setVisible(true);
	UpdateButtons();
	m_retriever->Op(m_opId, op);
}

void RagPanel::AddSection()
{
	bool ok{ false };
	QTreeWidgetItem* cur{ SectionOf(m_tree->currentItem()) };
	bool inPersonal{ cur && cur->data(0, RScope).toString() == "personal" };
	const QStringList where{ I18n::T("共有（共有 RAG フォルダに保存）"), I18n::T("個人（このユーザーのみ）") };
	QString w{ QInputDialog::getItem(this, I18n::T("セクションを新規作成"), I18n::T("保存先:"), where, inPersonal ? 1 : 0, false, &ok) };
	if (!ok) return;
	QString title{ QInputDialog::getText(this, I18n::T("セクションを新規作成"),
		I18n::T("セクション名（例: マニュアル、勉強ノート、契約書類）:"), QLineEdit::Normal, {}, &ok).trimmed() };
	if (!ok || title.isEmpty()) return;
	RunOp(QJsonObject{ { "op", "add_section" }, { "title", title }, { "scope", w == where[1] ? "personal" : "shared" } },
		I18n::T("セクションを作成中…"));
}

void RagPanel::AddDocument()
{
	QList<QPair<QString, QString>> sections{ UserSections() };
	if (sections.isEmpty())
	{
		QMessageBox::information(this, I18n::T("資料を追加"), I18n::T("先に「＋ セクション」からセクションを作成してください。"));
		return;
	}
	QTreeWidgetItem* root{ SectionOf(m_tree->currentItem()) };
	QString sid{ root && root->data(0, RCorpus).toString() == "docs"
		? root->data(0, RKey).toString() : sections.first().first };
	AddDocDialog d(m_retriever, sections, sid, this);
	d.exec();
	if (d.AnySaved()) Load();   // also after キャンセル: some may be registered already
}

void RagPanel::UpdateCurrent()
{
	QTreeWidgetItem* it{ m_tree->currentItem() };
	QTreeWidgetItem* root{ SectionOf(it) };
	if (!root || root->data(0, RCorpus).toString() != "docs") return;

	m_checkSection = root->data(0, RKey).toString();
	const QString ragExe{ AppConfig::RagServerExe() };
	QStringList args{ "check", "--section", m_checkSection };
	m_check.setProgram(ragExe);
	m_check.setWorkingDirectory(QFileInfo(ragExe).absolutePath());
	if (it && it->data(0, RKind) == "doc") args << "--doc" << it->data(0, RKey).toString();

	m_busy->setText(I18n::T("元 URL・ファイルの更新を確認中…"));
	m_busy->setVisible(true);
	m_check.setArguments(args);
	m_check.setProcessEnvironment(RagEnvironment());
	m_check.start();
	UpdateButtons();
}

void RagPanel::ShowUpdateCheck(const QJsonArray& docs, const QString& sectionId)
{
	QString sectionTitle;
	QList<QPair<QString, QString>> sections{ UserSections() };
	for (const auto& s : sections) if (s.first == sectionId) sectionTitle = s.second;
	if (docs.isEmpty()) { QMessageBox::information(this, I18n::T("更新確認"), I18n::T("このセクションにはまだ資料がありません。")); return; }

	QDialog d(this);
	d.setWindowTitle(I18n::T("更新確認 — ") + sectionTitle);
	d.resize(900, 420);
	auto* v{ new QVBoxLayout(&d) };
	int changedCount{ 0 };
	for (const QJsonValue& x : docs) if (x.toObject().value("status") == "changed") changedCount++;

	auto* intro{ new QLabel(changedCount == 0
		? QString(I18n::T("すべての資料は最新です。"))
		: QString(I18n::T("%1 件の資料に更新があります。「取り込み直す」を押すと最新の内容で置き換えます。")).arg(changedCount)) };
	intro->setWordWrap(true);
	v->addWidget(intro);

	auto* table{ new QTableWidget(docs.size(), 5) };
	table->setHorizontalHeaderLabels({ I18n::T("資料名"), I18n::T("状態"), I18n::T("登録日時"), I18n::T("取り込み元"), "" });
	table->verticalHeader()->setVisible(false);
	table->horizontalHeader()->setSectionResizeMode(3, QHeaderView::Stretch);
	table->setColumnWidth(0, 220);
	table->setColumnWidth(1, 95);
	table->setColumnWidth(2, 130);
	table->setColumnWidth(4, 130);
	table->setEditTriggers(QAbstractItemView::NoEditTriggers);

	static const QHash<QString, QString> labels{ { "same", I18n::T("最新") }, { "changed", I18n::T("更新あり") }, { "missing", I18n::T("見つかりません") }, { "manual", I18n::T("手入力") } };
	for (int r{ 0 }; r < docs.size(); r++)
	{
		QJsonObject o{ docs[r].toObject() };
		QString st{ o.value("status").toString() };
		table->setItem(r, 0, new QTableWidgetItem(o.value("title").toString()));
		auto* stItem{ new QTableWidgetItem(labels.value(st, st)) };
		stItem->setForeground(QColor(st == "changed" ? "#e8b46a" : st == "missing" ? "#f08a7a" : "#7fb069"));
		stItem->setToolTip(o.value("detail").toString());
		table->setItem(r, 1, stItem);
		table->setItem(r, 2, new QTableWidgetItem(o.value("added").toString().left(16).replace('T', ' ')));
		auto* src{ new QTableWidgetItem(o.value("source").toString() + (o.value("detail").toString().isEmpty() ? QString() : " — " + o.value("detail").toString())) };
		src->setToolTip(src->text());
		table->setItem(r, 3, src);
		if (st == "changed" || st == "same")
		{
			auto* b{ new QPushButton(st == "changed" ? I18n::T("取り込み直す") : I18n::T("強制再取込")) };
			b->setAutoDefault(false);
			connect(b, &QPushButton::clicked, &d, [this, o, sections, sectionId, b, stItem]
				{
					AddDocDialog ad(m_retriever, sections, sectionId, this, o);
					ad.exec();
					if (ad.AnySaved()) Load();
					if (ad.Saved())
					{
						b->setEnabled(false);
						b->setText(I18n::T("更新済み"));
						stItem->setText(I18n::T("更新済み"));
						stItem->setForeground(QColor("#7fb069"));
					}
				});
			table->setCellWidget(r, 4, b);
		}
	}
	v->addWidget(table, 1);
	auto* buttons{ new QDialogButtonBox };
	buttons->addButton(I18n::T("閉じる"), QDialogButtonBox::RejectRole);
	connect(buttons, &QDialogButtonBox::rejected, &d, &QDialog::reject);
	v->addWidget(buttons);
	d.exec();
}

void RagPanel::RenameCurrent()
{
	QTreeWidgetItem* it{ m_tree->currentItem() };
	if (!it) return;
	QTreeWidgetItem* root{ SectionOf(it) };
	// Remembered now: the list can be filled again while the question is open.
	const QString key{ it->data(0, RKey).toString() }, sid{ root ? root->data(0, RKey).toString() : QString() }, before{ it->text(0) };
	const bool section{ it->data(0, RKind) == "section" };
	bool ok{ false };
	QString title{ QInputDialog::getText(this, I18n::T("名前変更"), I18n::T("新しい名前:"), QLineEdit::Normal, before, &ok).trimmed() };
	if (!ok || title.isEmpty() || title == before || m_busy->isVisible()) return;
	if (section)
		RunOp(QJsonObject{ { "op", "rename_section" }, { "section", key }, { "title", title } }, I18n::T("セクション名を変更中…"));
	else
		RunOp(QJsonObject{ { "op", "rename_doc" }, { "section", sid }, { "doc", key }, { "title", title } }, I18n::T("資料名を変更中…"));
}

void RagPanel::DeleteCurrent()
{
	QTreeWidgetItem* it{ m_tree->currentItem() };
	if (!it) return;
	QTreeWidgetItem* root{ SectionOf(it) };
	const QString key{ it->data(0, RKey).toString() }, sid{ root ? root->data(0, RKey).toString() : QString() };
	bool section{ it->data(0, RKind) == "section" };
	QString what{ section
		? QString(I18n::T("セクション「%1」（資料 %2 件）")).arg(it->text(0)).arg(it->childCount())
		: QString(I18n::T("資料「%1」")).arg(it->text(0)) };
	if (QMessageBox::question(this, I18n::T("削除の確認"),
		what + I18n::T("を削除しますか？\n登録済みのインデックスと Markdown データも完全に削除されます。")) != QMessageBox::Yes || m_busy->isVisible())
		return;
	if (section) RunOp(QJsonObject{ { "op", "delete_section" }, { "section", key } }, I18n::T("セクションを削除中…"));
	else RunOp(QJsonObject{ { "op", "delete_doc" }, { "section", sid }, { "doc", key } }, I18n::T("資料を削除中…"));
}

void RagPanel::RedactSelection()
{
	QTreeWidgetItem* root{ SectionOf(m_tree->currentItem()) };
	QString text{ m_view->textCursor().selectedText().replace(QChar(0x2029), '\n').trimmed() };
	if (!root || text.size() < 2) return;
	const QString sid{ root->data(0, RKey).toString() };
	if (QMessageBox::question(this, I18n::T("墨消しの確認"),
		QString(I18n::T("セクション「%2」内で「%1」を墨消しにしますか？\nプレビューおよび AI への送信内容から伏せ字になります。"))
			.arg(text.left(200), root->text(0))) != QMessageBox::Yes || m_busy->isVisible())
		return;
	RunOp(QJsonObject{ { "op", "redact" }, { "section", sid }, { "text", text } }, I18n::T("墨消しを適用中…"));
}

void RagPanel::EditRedactions()
{
	QTreeWidgetItem* root{ SectionOf(m_tree->currentItem()) };
	if (!root) return;
	QString sid{ root->data(0, RKey).toString() };
	QDialog d(this);
	d.setWindowTitle(I18n::T("墨消し一覧 — ") + root->text(0));
	d.resize(560, 400);
	auto* v{ new QVBoxLayout(&d) };
	v->addWidget(new QLabel(I18n::T("墨消しを解除する項目にチェックを入れてください:")));
	auto* list{ new QListWidget };
	for (const QJsonValue& x : m_redacted.value(sid).toArray())
	{
		auto* it{ new QListWidgetItem(x.toString()) };
		it->setFlags(it->flags() | Qt::ItemIsUserCheckable);
		it->setCheckState(Qt::Unchecked);
		list->addItem(it);
	}
	v->addWidget(list, 1);
	auto* buttons{ new QDialogButtonBox };
	buttons->addButton(I18n::T("選択項目を解除"), QDialogButtonBox::AcceptRole);
	buttons->addButton(I18n::T("キャンセル"), QDialogButtonBox::RejectRole);
	connect(buttons, &QDialogButtonBox::accepted, &d, &QDialog::accept);
	connect(buttons, &QDialogButtonBox::rejected, &d, &QDialog::reject);
	v->addWidget(buttons);
	if (d.exec() != QDialog::Accepted) return;
	QJsonArray texts;
	for (int i{ 0 }; i < list->count(); i++)
		if (list->item(i)->checkState() == Qt::Checked) texts.append(list->item(i)->text());
	if (!texts.isEmpty() && !m_busy->isVisible())
		RunOp(QJsonObject{ { "op", "unredact" }, { "section", sid }, { "texts", texts } }, I18n::T("墨消しを解除中…"));
}

void RagPanel::RunTool(const QStringList& args, const QString& busyText, const QString& title, std::function<void(const QJsonObject&)> done)
{
	if (m_tool.state() != QProcess::NotRunning) return;
	const QString exe{ AppConfig::RagServerExe() };
	m_toolDone = std::move(done);
	m_toolTitle = title;
	m_tool.setProcessEnvironment(RagEnvironment());
	m_tool.setWorkingDirectory(QFileInfo(exe).absolutePath());
	m_busy->setText(busyText);
	m_busy->setVisible(true);
	UpdateButtons();
	m_tool.start(exe, args);
}

void RagPanel::Backup(QString path)
{
	const QString title{ I18n::T("ナレッジベースのバックアップ") };
	if (path.isEmpty())
	{
		path = QFileDialog::getSaveFileName(this, title, BackupDir() + "/" + I18n::T("ナレッジベース") + "_" + QDate::currentDate().toString(Qt::ISODate) + ".zip",
			I18n::T("バックアップ") + " (*.zip)");
		if (path.isEmpty()) return;
		QSettings().setValue("ragBackupDir", QFileInfo(path).absolutePath());
	}
	RunTool({ "backup", "--out", QDir::toNativeSeparators(path) }, I18n::T("バックアップを作成中…"), title, [this, title](const QJsonObject& o)
		{
			const int personal{ o.value("personal").toInt() }, shared{ o.value("shared").toInt() };
			const QString offline{ o.value("shared_missing").toBool()
				? QString(I18n::T("\n\n⚠ 共有フォルダが見つからないため、共有のセクションは入っていません。\n%1")).arg(QDir::toNativeSeparators(AppConfig::SharedRagDir())) : QString() };
			if (personal + shared == 0)
			{
				QMessageBox::information(this, title, I18n::T("保存するセクションがまだないため、ファイルは作りませんでした。") + offline);
				return;
			}
			QMessageBox::information(this, title, QString(I18n::T("バックアップしました。\n個人 %1 セクション・共有 %2 セクション（資料 %3 件）\n\n%4"))
				.arg(personal).arg(shared).arg(o.value("docs").toInt()).arg(QDir::toNativeSeparators(o.value("path").toString()))
				+ (o.value("hidden").toInt() > 0 ? I18n::T("\n\n墨消しした文字も、元の文字のまま入っています。ファイルの置き場所にご注意ください。") : QString()) + offline);
		});
}

void RagPanel::Restore(QString path)
{
	const QString title{ I18n::T("ナレッジベースの復元") };
	if (path.isEmpty())
	{
		path = QFileDialog::getOpenFileName(this, title, BackupDir(), I18n::T("バックアップ") + " (*.zip)");
		if (path.isEmpty()) return;
	}
	RunTool({ "backup-info", "--in", QDir::toNativeSeparators(path) }, I18n::T("バックアップの中身を確認中…"), title,
		[this, path](const QJsonObject& o) { ShowRestore(path, o); });
}

void RagPanel::ShowRestore(const QString& path, const QJsonObject& info)
{
	const QString title{ I18n::T("ナレッジベースの復元") };
	QDialog d(this);
	d.setWindowTitle(title);
	d.resize(680, 420);
	auto* v{ new QVBoxLayout(&d) };
	const QDateTime made{ QDateTime::fromString(info.value("created").toString(), Qt::ISODate) };
	auto* intro{ new QLabel(QString(I18n::T("%1 のバックアップです。元に戻すセクションにチェックを入れてください。\n今の内容と入れ替えるときは、先に今の内容の控えを自動で取ります。"))
		.arg(QLocale().toString(made, QLocale::ShortFormat))) };
	intro->setWordWrap(true);
	v->addWidget(intro);
	auto* list{ new QListWidget };
	list->setWordWrap(true);
	bool shared{ false };
	for (const QJsonValue& x : info.value("sections").toArray())
	{
		const QJsonObject s{ x.toObject() };
		const QString state{ s.value("state").toString() };
		const int onlyNow{ s.value("only_now").toInt() };
		const bool isShared{ s.value("scope").toString() == "shared" };
		shared = shared || isShared;
		QString text{ (isShared ? I18n::T("共有") : I18n::T("個人")) + " · " + s.value("title").toString() + QString(I18n::T("（資料 %1 件）")).arg(s.value("docs").toInt()) + "\n" };
		text += state == "new" ? I18n::T("今はありません。追加します。")
			: state == "same" ? I18n::T("今の内容と同じです。")
			: state == "damaged" ? I18n::T("今のデータは壊れているか、読み込めません。バックアップの内容に戻します。")
			: I18n::T("今の内容と入れ替えます。") + (onlyNow > 0 ? QString(I18n::T("今だけにある資料 %1 件はなくなります。")).arg(onlyNow) : QString());
		auto* it{ new QListWidgetItem(text) };
		it->setData(Qt::UserRole, s.value("id").toString());
		it->setData(Qt::UserRole + 1, state == "replace" || state == "damaged");
		it->setFlags(Qt::ItemIsEnabled | Qt::ItemIsUserCheckable);
		it->setCheckState(state == "new" || state == "damaged" ? Qt::Checked : Qt::Unchecked);
		list->addItem(it);
	}
	v->addWidget(list, 1);
	if (shared)
	{
		auto* note{ new QLabel(I18n::T("「共有」のセクションは、同じ共有フォルダを使う全員の画面で変わります。")) };
		note->setObjectName("ragHint");
		note->setWordWrap(true);
		v->addWidget(note);
	}
	auto* buttons{ new QDialogButtonBox };
	QPushButton* go{ buttons->addButton(I18n::T("復元する"), QDialogButtonBox::AcceptRole) };
	buttons->addButton(I18n::T("キャンセル"), QDialogButtonBox::RejectRole);
	auto chosen = [list]
		{
			QStringList ids;
			for (int i{ 0 }; i < list->count(); i++)
				if (list->item(i)->checkState() == Qt::Checked) ids << list->item(i)->data(Qt::UserRole).toString();
			return ids;
		};
	auto update = [go, chosen] { go->setEnabled(!chosen().isEmpty()); };
	connect(list, &QListWidget::itemChanged, &d, update);
	update();
	connect(buttons, &QDialogButtonBox::accepted, &d, &QDialog::accept);
	connect(buttons, &QDialogButtonBox::rejected, &d, &QDialog::reject);
	v->addWidget(buttons);
	if (d.exec() != QDialog::Accepted) return;

	RunTool({ "restore", "--in", QDir::toNativeSeparators(path), "--sections", chosen().join(',') }, I18n::T("復元中…"), title, [this, title](const QJsonObject& o)
		{
			Load();
			QStringList text{ QString(I18n::T("%1 セクションを復元しました。")).arg(o.value("restored").toInt()) };
			for (const QJsonValue& n : o.value("notes").toArray()) text << "⚠ " + n.toString();
			QStringList copies;
			for (const QJsonValue& s : o.value("safety").toArray()) copies << QDir::toNativeSeparators(s.toString());
			if (!copies.isEmpty()) text << I18n::T("復元する前の内容は、次のファイルに残してあります。「復元…」で戻せます。\n") + copies.join('\n');
			QMessageBox::information(this, title, text.join("\n\n"));
		});
}
