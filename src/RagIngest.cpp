#include "RagIngest.h"
#include "ModelCatalog.h"
#include "I18n.h"
#include "AppConfig.h"
#include "Prompts.h"
#include "Retriever.h"

#include <QButtonGroup>
#include <QCheckBox>
#include <QComboBox>
#include <QCryptographicHash>
#include <QDialogButtonBox>
#include <QDir>
#include <QFile>
#include <QFileDialog>
#include <QFileInfo>
#include <QFormLayout>
#include <QHBoxLayout>
#include <QHash>
#include <QJsonArray>
#include <QJsonDocument>
#include <QLabel>
#include <QLineEdit>
#include <QListWidget>
#include <QMessageBox>
#include <QPlainTextEdit>
#include <QPushButton>
#include <QRadioButton>
#include <QRegularExpression>
#include <QSettings>
#include <QSignalBlocker>
#include <QSplitter>
#include <QStackedWidget>
#include <QStandardPaths>
#include <QTimer>
#include <QUrl>
#include <QVBoxLayout>
#include <algorithm>

namespace
{
	int g_opId{ 4000000 };
	constexpr int CleanPieceChars{ 6000 };

	QStringList SplitAt(const QString& text, const QRegularExpression& sep, const QString& glue, int max)
	{
		QStringList out;
		QString cur;
		for (const QString& part : text.split(sep))
		{
			if (!cur.isEmpty() && cur.size() + part.size() + glue.size() > max) { out << cur; cur.clear(); }
			cur += (cur.isEmpty() ? "" : glue) + part;
		}
		if (!cur.trimmed().isEmpty()) out << cur;
		return out;
	}

	QStringList Pieces(const QString& text, int max)
	{
		static const QRegularExpression page{ R"((?=<!--\s*p\.\d+\s*-->))" };
		static const QRegularExpression para{ R"(\n\s*\n)" };
		static const QRegularExpression line{ "\n" };
		QStringList out;
		QString cur;
		for (const QString& pg : text.split(page, Qt::SkipEmptyParts))
		{
			if (!cur.isEmpty() && cur.size() + pg.size() + 1 > max) { out << cur; cur.clear(); }
			if (pg.size() <= max) { cur += (cur.isEmpty() ? "" : "\n") + pg; continue; }
			for (const QString& p : SplitAt(pg, para, "\n\n", max))
				out << (p.size() <= max ? QStringList{ p } : SplitAt(p, line, "\n", max));
		}
		if (!cur.trimmed().isEmpty()) out << cur;
		return out;
	}

	int ContentChars(QString s)
	{
		static const QRegularExpression marks{ R"(<!--\s*p\.\d+\s*-->|[\s#|*>`\-–—・:：]+)" };
		return (int)s.remove(marks).size();
	}

	int PageMarks(const QString& s)
	{
		static const QRegularExpression mark{ R"(<!--\s*p\.\d+\s*-->)" };
		return (int)s.count(mark);
	}

	QString FencedMarkdown(const QString& answer)
	{
		static const QRegularExpression json{ R"(```json\s*\n([\s\S]*)\n```)" };
		if (auto j{ json.match(answer) }; j.hasMatch())
		{
			QJsonObject o{ QJsonDocument::fromJson(j.captured(1).toUtf8()).object() };
			if (o.contains("markdown") && o.value("markdown").isString())
				return o.value("markdown").toString().trimmed();
		}
		const QString trimmed{ answer.trimmed() };
		static const QRegularExpression outerFence{ R"(^```(?:markdown|md)?[ \t]*\r?\n([\s\S]*)\r?\n```$)" };
		auto m{ outerFence.match(trimmed) };
		return (m.hasMatch() ? m.captured(1) : trimmed).trimmed();
	}

	QString Sha(const QString& s)
	{
		return QString::fromLatin1(QCryptographicHash::hash(s.toUtf8(), QCryptographicHash::Sha256).toHex());
	}
}

AddDocDialog::AddDocDialog(Retriever* retriever, const QList<QPair<QString, QString>>& sections, const QString& sectionId,
	QWidget* parent, const QJsonObject& updateDoc)
	: QDialog(parent), m_retriever(retriever), m_update(updateDoc)
{
	setWindowTitle(m_update.isEmpty() ? I18n::T("ナレッジベースに資料を追加") : I18n::T("資料を更新 — ") + m_update.value("title").toString());
	resize(1080, 780);
	auto* v{ new QVBoxLayout(this) };
	v->setContentsMargins(18, 14, 18, 14);
	v->setSpacing(10);

	auto* form{ new QFormLayout };
	m_section = new QComboBox;
	for (const auto& s : sections) m_section->addItem(s.second, s.first);
	m_section->setCurrentIndex(qMax(0, m_section->findData(sectionId)));
	form->addRow(I18n::T("セクション"), m_section);

	auto* srcRow{ new QHBoxLayout };
	srcRow->setSpacing(12);
	m_fromUrl = new QRadioButton("URL");
	m_fromUrl->setToolTip(I18n::T("http(s):// から始まる URL を1行に1つずつ入力してください。"));
	m_fromFile = new QRadioButton(I18n::T("ファイル（PDF / Office / テキスト）"));
	m_fromFile->setToolTip(I18n::T("PDF、Word (.docx)、Excel (.xlsx/.xlsm/.xls)、JSON、Markdown、CSV、HTML、テキストを取り込めます。"));
	m_fromText = new QRadioButton(I18n::T("テキスト貼り付け"));
	m_fromUrl->setChecked(true);
	auto* group{ new QButtonGroup(this) };
	for (auto* b : { m_fromUrl, m_fromFile, m_fromText }) { group->addButton(b); srcRow->addWidget(b); }
	srcRow->addStretch(1);
	form->addRow(I18n::T("取り込み元"), srcRow);

	m_sourceStack = new QStackedWidget;
	m_urls = new QPlainTextEdit;
	m_urls->setPlaceholderText(I18n::T("https://example.com/docs/\nhttps://example.com/guide/   （1行に1URL）"));
	m_urls->setFixedHeight(80);

	auto* urlBox{ new QWidget };
	auto* uv{ new QVBoxLayout(urlBox) };
	uv->setContentsMargins(0, 0, 0, 0);
	uv->setSpacing(6);
	uv->addWidget(m_urls);

	auto* subRow{ new QHBoxLayout };
	m_subLinks = new QCheckBox(I18n::T("サブリンクも取得（同じサイト内・一覧から選ぶ）"));
	m_subLinks->setToolTip(I18n::T("1回目: このページからリンクされているページを一覧にします（robots.txt 準拠）。取り込むものにチェックを入れます。\n"
		"2回目: 「読み込む」を押すと取り込みます。"));
	m_depth = new QComboBox;
	m_depth->addItems({ I18n::T("深さ 1（直接リンク）"), I18n::T("深さ 2（リンク先まで）") });
	m_depth->setEnabled(false);
	connect(m_subLinks, &QCheckBox::toggled, this, [this](bool on)
		{
			m_depth->setEnabled(on);
			UpdateStartButton();
		});
	subRow->addWidget(m_subLinks);
	subRow->addWidget(m_depth);
	m_dropRepeats = new QCheckBox(I18n::T("どのページにも同じ文を除く"));
	m_dropRepeats->setToolTip(I18n::T("同じサイトのページを数件くらべ、メニューや説明文など、どのページにもまったく同じ形で出てくる部分を取り込みません。\n"
		"同じサイトのページが 3 件以上あるとき（登録済みの資料も数えます）に働きます。"));
	m_dropRepeats->setChecked(QSettings().value("ragDropRepeats", true).toBool());
	connect(m_dropRepeats, &QCheckBox::toggled, this, [](bool on) { QSettings().setValue("ragDropRepeats", on); });
	subRow->addSpacing(16);
	subRow->addWidget(m_dropRepeats);
	subRow->addStretch(1);
	uv->addLayout(subRow);
	m_sourceStack->addWidget(urlBox);

	auto* fileBox{ new QWidget };
	auto* fh{ new QHBoxLayout(fileBox) };
	fh->setContentsMargins(0, 0, 0, 0);
	m_filesLabel = new QLabel(I18n::T("ファイル未選択"));
	m_filesLabel->setWordWrap(true);
	auto* browse{ new QPushButton(I18n::T("参照…")) };
	m_browse = browse;
	browse->setAutoDefault(false);
	fh->addWidget(m_filesLabel, 1);
	fh->addWidget(browse);
	m_sourceStack->addWidget(fileBox);

	m_paste = new QPlainTextEdit;
	m_paste->setPlaceholderText(I18n::T("ここにテキストまたは Markdown を貼り付けてください（1件の資料として登録）"));
	m_paste->setFixedHeight(96);
	m_sourceStack->addWidget(m_paste);
	form->addRow("", m_sourceStack);
	m_sourceStack->setMaximumHeight(140);

	connect(m_fromUrl, &QRadioButton::toggled, this, [this](bool on) { if (on) { m_sourceStack->setCurrentIndex(0); UpdateStartButton(); } });
	connect(m_fromFile, &QRadioButton::toggled, this, [this](bool on) { if (on) { m_sourceStack->setCurrentIndex(1); UpdateStartButton(); } });
	connect(m_fromText, &QRadioButton::toggled, this, [this](bool on) { if (on) { m_sourceStack->setCurrentIndex(2); UpdateStartButton(); } });

	connect(browse, &QPushButton::clicked, this, [this]
		{
			QStringList f{ QFileDialog::getOpenFileNames(this, I18n::T("資料ファイルを選択"),
				QStandardPaths::writableLocation(QStandardPaths::DocumentsLocation),
				I18n::T("対応ファイル (*.pdf *.docx *.xlsx *.xlsm *.xls *.json *.txt *.md *.csv *.html *.htm);;すべてのファイル (*.*)")) };
			if (f.isEmpty()) return;
			m_files = f;
			QStringList names;
			for (const QString& x : f) names << QFileInfo(x).fileName();
			m_filesLabel->setText(QString(I18n::T("%1件選択: %2")).arg(f.size()).arg(names.join(", ")));
		});

	auto* cleanRow{ new QHBoxLayout };
	cleanRow->setSpacing(8);
	m_clean = new QCheckBox(I18n::T("AI で Markdown を整形する"));
	m_clean->setChecked(true);
	m_clean->setToolTip(I18n::T("抽出テキストを見出し・表付きの Markdown に整形します（内容は削除しません）。\n"
		"90% 以上の文字保持とページ記号を自動チェックし、欠落時は元テキストを保持します。\n"
		"オフにすると AI を使わず抽出テキストをそのまま取り込みます。"));
	m_cleanProvider = new QComboBox;
	m_cleanProvider->addItem(I18n::T("llama.cpp (ローカル)"), "llama");   // first = the default, also for an AI that is gone
	m_cleanProvider->addItem("Google", "google");
	m_cleanProvider->addItem("Claude", "claude");
	m_cleanProvider->setSizeAdjustPolicy(QComboBox::AdjustToContents);
	m_cleanModel = new QComboBox;
	m_cleanModel->setSizeAdjustPolicy(QComboBox::AdjustToContents);
	m_cleanModel->setMinimumWidth(180);
	{
		QSettings st;
		// Content-blind policy: whole document text must not go to a cloud AI by default, so cleaning defaults to the
		// local llama.cpp (an explicit earlier choice is kept; Start() asks before sending local files to a cloud AI).
		QString savedProv{ st.value("ragCleanProvider", "llama").toString() };
		int pIdx{ m_cleanProvider->findData(savedProv) };
		m_cleanProvider->setCurrentIndex(pIdx >= 0 ? pIdx : 0);
	}
	FillCleanModels();
	connect(m_clean, &QCheckBox::toggled, this, [this] { UpdateCleanControls(); });
	connect(m_cleanProvider, &QComboBox::currentIndexChanged, this, [this]
		{
			QSettings().setValue("ragCleanProvider", m_cleanProvider->currentData().toString());
			FillCleanModels();
		});
	connect(m_cleanModel, &QComboBox::currentIndexChanged, this, [this]
		{
			const QString p{ m_cleanProvider->currentData().toString() };
			const QString m{ m_cleanModel->currentData().toString() };
			if (!m.isEmpty()) QSettings().setValue("ragCleanModel_" + p, m);
		});
	cleanRow->addWidget(m_clean);
	cleanRow->addWidget(m_cleanProvider);
	cleanRow->addWidget(m_cleanModel);
	cleanRow->addStretch(1);
	form->addRow("", cleanRow);

	m_forceOcr = new QCheckBox(I18n::T("PDF を強制 OCR で読む（埋め込みテキストを無視）"));
	m_forceOcr->setToolTip(I18n::T("文字化けしたスキャン PDF などに使用します（設定で DrawingOcr.exe の指定が必要）。"));
	form->addRow("", m_forceOcr);
	v->addLayout(form);

	m_start = new QPushButton(I18n::T("読み込む"));
	m_start->setDefault(true);
	m_start->setMinimumWidth(140);
	m_start->setSizePolicy(QSizePolicy::Minimum, QSizePolicy::Fixed);
	auto* er{ new QHBoxLayout };
	er->addWidget(m_start);
	er->addStretch(1);
	v->addLayout(er);
	connect(m_start, &QPushButton::clicked, this, &AddDocDialog::Start);

	// Queue list (left) + editable title & Markdown preview (right)
	m_list = new QListWidget;
	m_list->setMinimumWidth(260);
	m_list->setTextElideMode(Qt::ElideMiddle);
	m_list->setHorizontalScrollBarPolicy(Qt::ScrollBarAlwaysOff);
	auto* right{ new QWidget };
	auto* rv{ new QVBoxLayout(right) };
	rv->setContentsMargins(0, 0, 0, 0);
	auto* tr{ new QHBoxLayout };
	tr->addWidget(new QLabel(I18n::T("タイトル")));
	m_title = new QLineEdit;
	tr->addWidget(m_title, 1);
	rv->addLayout(tr);
	m_preview = new QPlainTextEdit;
	m_preview->setPlaceholderText(I18n::T("「読み込む」を押すと、保存前に Markdown を確認・編集できます。"));
	rv->addWidget(m_preview, 1);

	auto* split{ new QSplitter(Qt::Horizontal) };
	split->addWidget(m_list);
	split->addWidget(right);
	split->setStretchFactor(1, 1);
	v->addWidget(split, 1);

	connect(m_list, &QListWidget::currentRowChanged, this, [this](int row) { StoreEdits(); ShowItem(row); });
	connect(m_list, &QListWidget::itemChanged, this, [this] { UpdateSaveButton(); });

	m_status = new QLabel;
	m_status->setWordWrap(true);
	m_status->setStyleSheet("color: #c2c0b6;");
	v->addWidget(m_status);

	auto* buttons{ new QDialogButtonBox };
	m_save = buttons->addButton(I18n::T("保存して登録"), QDialogButtonBox::AcceptRole);
	m_save->setEnabled(false);
	buttons->addButton(I18n::T("キャンセル"), QDialogButtonBox::RejectRole);
	connect(m_save, &QPushButton::clicked, this, [this]
		{
			StoreEdits();
			m_saveQueue.clear();
			for (int i{ 0 }; i < m_items.size(); i++)
				if (m_items[i].ready && !m_items[i].saved && m_list->item(i)->checkState() == Qt::Checked && !m_items[i].md.trimmed().isEmpty())
					m_saveQueue << i;
			if (m_saveQueue.isEmpty()) return;
			if (m_section->currentData().toString().isEmpty())
			{
				QMessageBox::information(this, I18n::T("資料を追加"), I18n::T("先に「＋ セクション」からセクションを作成してください。"));
				return;
			}
			SetBusy(true);
			SaveNext();
		});
	connect(buttons, &QDialogButtonBox::rejected, this, &AddDocDialog::reject);
	v->addWidget(buttons);

	// Sub-link crawler
	connect(&m_linkProc, &QProcess::finished, this, [this](int, QProcess::ExitStatus)
		{
			QByteArray out{ m_linkProc.readAllStandardOutput() };
			int a{ (int)out.lastIndexOf("\n{") };
			QJsonObject o{ QJsonDocument::fromJson(out.mid(a < 0 ? out.indexOf('{') : a + 1)).object() };
			if (o.value("ok").toBool())
			{
				for (const QJsonValue& v : o.value("links").toArray())
				{
					const QJsonObject l{ v.toObject() };
					m_links << LinkPicker::Link{ l.value("url").toString(), l.value("title").toString(), l.value("heading").toString(),
						l.value("group").toString(), l.value("in_folder").toBool() };
				}
				const QJsonObject left{ o.value("left_out").toObject() };
				m_linkOtherSites += left.value("other_sites").toInt();
				m_linkNotPages += left.value("not_pages").toInt();
				m_linkRobots += left.value("robots").toInt();
				m_linkScopes << o.value("scope").toString();
				m_linkLimited = m_linkLimited || o.value("limited").toBool();
			}
			else m_linkProblems << "⚠ " + o.value("error").toString().left(120);
			NextLinks();
		});

	// A program that cannot be started never emits finished.
	connect(&m_linkProc, &QProcess::errorOccurred, this, [this](QProcess::ProcessError e)
		{
			if (e != QProcess::FailedToStart || !m_busy) return;
			m_linkProblems << "⚠ " + AppConfig::RagStartError(m_linkProc.program(), m_linkProc.errorString());
			NextLinks();
		}, Qt::QueuedConnection);
	connect(&m_proc, &QProcess::errorOccurred, this, [this](QProcess::ProcessError e)
		{
			if (e != QProcess::FailedToStart || !m_busy || m_cur < 0 || m_cur >= m_items.size()) return;
			m_items[m_cur].error = AppConfig::RagStartError(m_proc.program(), m_proc.errorString());
			FinishItem(I18n::T("⚠ 読込失敗"));
		}, Qt::QueuedConnection);

	// What all pages of a web folder have in common. Without an answer the pages are read whole.
	auto learned = [this]
		{
			if (!m_busy || m_cur < 0 || m_cur >= m_items.size()) return;
			m_repeatFiles.insert(RepeatsKey(m_items[m_cur].source), m_repeatDir.filePath(QString("%1.json").arg(m_repeatFiles.size())));
			ReadPage();
		};
	connect(&m_repeatProc, &QProcess::finished, this, learned);
	connect(&m_repeatProc, &QProcess::errorOccurred, this, [learned](QProcess::ProcessError e) { if (e == QProcess::FailedToStart) learned(); }, Qt::QueuedConnection);

	// Document reader (RagServer.exe extract)
	connect(&m_proc, &QProcess::finished, this, [this](int, QProcess::ExitStatus)
		{
			if (m_cur < 0 || m_cur >= m_items.size()) return;
			QByteArray out{ m_proc.readAllStandardOutput() };
			int a{ (int)out.lastIndexOf("\n{") };
			QJsonObject o{ QJsonDocument::fromJson(out.mid(a < 0 ? out.indexOf('{') : a + 1)).object() };
			if (!o.value("ok").toBool())
			{
				QString err{ o.value("error").toString() };
				if (err.isEmpty()) err = QString::fromUtf8(m_proc.readAllStandardError()).right(400);
				m_items[m_cur].error = err;
				FinishItem(I18n::T("⚠ 読込失敗"));
				return;
			}
			OnExtracted(o);
		});

	// Scanned PDF OCR fallback
	connect(&m_ocr, &DocReader::Progress, this, [this](const QString& p)
		{
			m_status->setText(QString(I18n::T("%1/%2: スキャン PDF を OCR 解析中… %3")).arg(m_cur + 1).arg(m_items.size()).arg(p));
		});
	connect(&m_ocr, &DocReader::Failed, this, [this](const QString& err)
		{
			if (m_cur < 0 || m_cur >= m_items.size()) return;
			m_items[m_cur].error = "OCR: " + err;
			if (!m_items[m_cur].pdfTemp.isEmpty()) { QFile::remove(m_items[m_cur].pdfTemp); m_items[m_cur].pdfTemp.clear(); }
			FinishItem(I18n::T("⚠ OCR失敗"));
		});
	connect(&m_ocr, &DocReader::Done, this, [this](const DocReader::Result& r)
		{
			QFile::remove(r.cachePath);
			if (m_cur < 0 || m_cur >= m_items.size()) return;
			static const QRegularExpression header{ R"(^=== p\.(\d+) \([^)]*\) ===\s*$)", QRegularExpression::MultilineOption };
			QString md{ r.text };
			md.replace(header, R"(<!-- p.\1 -->)");
			m_items[m_cur].ocr = true;
			OnExtracted(QJsonObject{ { "markdown", md }, { "source_type", "pdf" }, { "title", "" }, { "note", "" } });
		});

	// AI Markdown formatting
	connect(&m_llm, &LlmClient::Finished, this, [this](int id, const QString& answer, const QString&, const QString&)
		{
			if (id != m_llmId || m_cur < 0 || m_cur >= m_items.size() || m_piece < 0 || m_piece >= m_pieces.size()) return;
			QString md{ FencedMarkdown(answer) };
			const QString src{ m_pieces[m_piece] };
			if (md.size() < 40 && !md.startsWith("<!--") && src.trimmed().size() > 200) md = src;
			int inChars{ ContentChars(src) }, outChars{ ContentChars(md) };
			bool lost{ md != src && inChars > 300 && (outChars < 0.9 * inChars || PageMarks(md) < PageMarks(src)) };
			if (lost && !m_pieceRetried.value(m_piece))
			{
				QStringList halves{ Pieces(src, std::max(800, (int)src.size() / 2 + 1)) };
				if (halves.size() >= 2)
				{
					m_pieces.removeAt(m_piece);
					m_pieceRetried.removeAt(m_piece);
					for (int k{ (int)halves.size() - 1 }; k >= 0; k--)
					{
						m_pieces.insert(m_piece, halves[k]);
						m_pieceRetried.insert(m_piece, true);
					}
					CleanNext();
					return;
				}
			}
			if (lost) { md = src; m_keptRaw++; }
			m_cleaned << md;
			m_piece++;
			CleanNext();
		});
	connect(&m_llm, &LlmClient::Failed, this, [this](int id, const QString& err)
		{
			if (id != m_llmId || m_cur < 0 || m_cur >= m_items.size()) return;
			Item& it{ m_items[m_cur] };
			it.md = (m_cleaned + m_pieces.mid(m_piece)).join("\n\n");
			it.error = QString(I18n::T("%1/%2 パート整形済み（残りは元テキストを保持）: %3")).arg(m_piece).arg(m_pieces.size()).arg(err);
			it.ready = true;
			FinishItem(I18n::T("△ 一部整形"));
		});
	connect(&m_llm, &LlmClient::Status, this, [this](int, const QString& s)
		{
			m_status->setText(QString(I18n::T("%1/%2: %3 で整形中 (%4/%5)… %6"))
				.arg(m_cur + 1).arg(m_items.size()).arg(CleanProviderLabel())
				.arg(m_piece + 1).arg(m_pieces.size()).arg(s));
		});

	// Save results from RagServer.exe
	connect(m_retriever, &Retriever::Result, this, [this](int id, const QJsonObject& o)
		{
			if (id != m_opId || m_saveQueue.isEmpty()) return;
			int i{ m_saveQueue.takeFirst() };
			m_items[i].saved = true;
			m_items[i].status = QString(I18n::T("✓ 登録完了 (%1 チャンク)")).arg(o.value("chunks").toInt());
			RefreshRow(i);
			SaveNext();
		});
	connect(m_retriever, &Retriever::Error, this, [this](int id, const QString& err)
		{
			if (id != m_opId || m_saveQueue.isEmpty()) return;
			int i{ m_saveQueue.takeFirst() };
			m_items[i].error = err;
			m_items[i].status = I18n::T("⚠ 保存失敗");
			RefreshRow(i);
			SaveNext();
		});

	// Update mode: re-read the document's original source immediately
	if (!m_update.isEmpty())
	{
		m_section->setEnabled(false);
		QString src{ m_update.value("source").toString() };
		if (src.startsWith("http")) { m_fromUrl->setChecked(true); m_urls->setPlainText(src); }
		else
		{
			m_fromFile->setChecked(true);
			m_files = { src };
			m_filesLabel->setText(QFileInfo(src).fileName());
		}
		// Another source here would replace this document with a different one.
		for (QWidget* w : { static_cast<QWidget*>(m_fromUrl), static_cast<QWidget*>(m_fromFile), static_cast<QWidget*>(m_fromText),
			static_cast<QWidget*>(m_browse), static_cast<QWidget*>(m_subLinks) }) w->setEnabled(false);
		m_urls->setReadOnly(true);
		QTimer::singleShot(0, this, &AddDocDialog::Start);
	}
}

// A program that ends now must not report to a window that is half gone.
AddDocDialog::~AddDocDialog()
{
	m_busy = false;
	for (QProcess* p : { &m_proc, &m_linkProc, &m_repeatProc })
	{
		p->disconnect(this);
		if (p->state() != QProcess::NotRunning) { p->kill(); p->waitForFinished(1000); }
	}
	m_ocr.disconnect(this);
	m_llm.disconnect(this);
}

bool AddDocDialog::Saved() const { return std::any_of(m_items.begin(), m_items.end(), [](const Item& it) { return it.saved; }); }
bool AddDocDialog::AnySaved() const { return m_closeAfterSave || Saved(); }

bool AddDocDialog::ConfirmDiscard(const QString& question)
{
	const auto n{ std::count_if(m_items.begin(), m_items.end(), [](const Item& it) { return it.ready && !it.saved; }) };
	return n == 0 || QMessageBox::question(this, windowTitle(), QString(I18n::T("読み込んだ資料 %1 件は、まだ登録していません。")).arg(n) + "\n" + question,
		QMessageBox::Yes | QMessageBox::No, QMessageBox::No) == QMessageBox::Yes;
}

// Pages inside the company network are not public, so they are treated like local files.
bool AddDocDialog::IsInternalUrl(const QUrl& url)
{
	QString host{ url.host().toLower() };
	while (host.endsWith('.')) host.chop(1);
	if (host.startsWith("::ffff:") && host.contains('.')) host.remove(0, 7);
	else if (host.contains(':')) return host == "::1" || host == "::" || host.startsWith("::ffff:") || host.startsWith("fc") || host.startsWith("fd") || host.startsWith("fe8") || host.startsWith("fe9") || host.startsWith("fea") || host.startsWith("feb");
	static const QRegularExpression ip{ R"(^(\d{1,3})\.(\d{1,3})\.\d{1,3}\.\d{1,3}$)" };
	if (const auto m{ ip.match(host) }; m.hasMatch())
	{
		const int a{ m.captured(1).toInt() }, b{ m.captured(2).toInt() };
		return a == 0 || a == 10 || a == 127 || (a == 172 && b >= 16 && b <= 31) || (a == 192 && b == 168) || (a == 169 && b == 254) || (a == 100 && b >= 64 && b <= 127);
	}
	if (!host.contains('.')) return true;
	for (const char* s : { ".local", ".lan", ".internal", ".intranet", ".corp", ".home", ".home.arpa", ".localhost" })
		if (host.endsWith(QLatin1String(s))) return true;
	return false;
}

void AddDocDialog::reject()
{
	if (m_busy && !m_saveQueue.isEmpty() && !m_closeAfterSave)
	{
		// The server is writing this document now and needs its file: finish it, leave out the rest. A second press closes at once.
		m_closeAfterSave = true;
		while (m_saveQueue.size() > 1) m_saveQueue.removeLast();
		m_status->setText(I18n::T("登録中の資料が終わりしだい閉じます。残りの資料は登録しません。"));
		return;
	}
	if (m_saveQueue.isEmpty() && !m_closeAfterSave && !ConfirmDiscard(I18n::T("閉じると、読み込んだ内容は失われます。閉じますか？"))) return;
	if (!m_saveQueue.isEmpty()) m_saveTempFiles.clear();   // still in use
	m_busy = false;
	if (m_proc.state() != QProcess::NotRunning) { m_proc.blockSignals(true); m_proc.kill(); m_proc.waitForFinished(1000); }
	if (m_repeatProc.state() != QProcess::NotRunning) { m_repeatProc.blockSignals(true); m_repeatProc.kill(); m_repeatProc.waitForFinished(1000); }
	if (m_linkProc.state() != QProcess::NotRunning) { m_linkProc.blockSignals(true); m_linkProc.kill(); m_linkProc.waitForFinished(1000); }
	m_ocr.Cancel();
	m_llm.Cancel(m_llmId);
	m_llm.StopLlamaServer();
	CleanupTempFiles();
	QDialog::reject();
}

void AddDocDialog::CleanupTempFiles()
{
	for (Item& it : m_items)
	{
		if (!it.pdfTemp.isEmpty()) { QFile::remove(it.pdfTemp); it.pdfTemp.clear(); }
	}
	for (const QString& p : m_saveTempFiles) QFile::remove(p);
	m_saveTempFiles.clear();
}

QString AddDocDialog::SectionId() const { return m_section->currentData().toString(); }

void AddDocDialog::UpdateStartButton()
{
	bool fetchLinks{ m_fromUrl->isChecked() && m_subLinks->isChecked() };
	m_start->setText(fetchLinks ? I18n::T("サブリンク取得") : I18n::T("読み込む"));
	m_start->adjustSize();
	m_start->updateGeometry();
}

void AddDocDialog::SetBusy(bool busy, const QString& status)
{
	m_busy = busy;
	m_start->setEnabled(!busy);
	m_section->setEnabled(!busy && m_update.isEmpty());
	UpdateCleanControls();
	if (!status.isEmpty()) m_status->setText(status);
	UpdateSaveButton();
}

void AddDocDialog::FillCleanModels()
{
	const QString prov{ m_cleanProvider->currentData().toString() };
	const QStringList models{ LlmClient::Models(prov) };
	QSignalBlocker block(m_cleanModel);
	m_cleanModel->clear();
	if (models.isEmpty())
	{
		m_cleanModel->addItem(I18n::T("（導入済みモデルなし）"), QString());
		m_cleanModel->setCurrentIndex(0);
	}
	else
	{
		for (const QString& m : models)
			m_cleanModel->addItem(LlmClient::ModelDisplayName(prov, m), m);
		QSettings st;
		const QString fallback{ st.value("model_" + prov, prov == "llama" ? models.first() : QString()).toString() };   // empty = the default
		const QString saved{ st.value("ragCleanModel_" + prov, fallback).toString() };
		int idx{ m_cleanModel->findData(prov == "llama" ? saved : ModelCatalog::Resolve(prov, saved).id) };
		m_cleanModel->setCurrentIndex(idx >= 0 ? idx : 0);
	}
	UpdateCleanControls();
}

void AddDocDialog::UpdateCleanControls()
{
	const bool enabled{ !m_busy && m_clean->isChecked() };
	m_clean->setEnabled(!m_busy);
	m_cleanProvider->setEnabled(enabled);
	m_cleanModel->setEnabled(enabled);
}

QString AddDocDialog::CleanProviderLabel() const
{
	const QString prov{ m_cleanProvider->currentData().toString() };
	if (prov == "claude") return "Claude";
	if (prov == "google") return "Google";
	return "llama.cpp";
}

void AddDocDialog::UpdateSaveButton()
{
	int n{ 0 };
	for (int i{ 0 }; i < m_items.size() && i < m_list->count(); i++)
		if (m_items[i].ready && !m_items[i].saved && m_list->item(i)->checkState() == Qt::Checked) n++;
	m_save->setText(n > 1 ? QString(I18n::T("保存して登録 (%1件)")).arg(n) : QString(I18n::T("保存して登録")));
	m_save->setEnabled(!m_busy && n > 0);
}

void AddDocDialog::Start()
{
	if (m_fromUrl->isChecked() && m_subLinks->isChecked())
	{
		ExpandLinks();
		return;
	}
	if (m_clean->isChecked() && m_cleanProvider->currentData().toString() == "llama"
		&& m_cleanModel->currentData().toString().isEmpty())
	{
		m_status->setText(I18n::T("ローカル LLM に導入済みモデルがありません。別の AI を選ぶか、Markdown 整形をオフにしてください。"));
		return;
	}
	// Content-blind policy: cleaning sends the document's FULL extracted text to the cleaning AI. Local files go to a
	// cloud AI only after the user confirms (web pages added by URL are public and need no confirmation).
	bool internalPage{ false };
	if (m_fromUrl->isChecked())
		for (const QString& line : m_urls->toPlainText().split('\n', Qt::SkipEmptyParts))
			internalPage = internalPage || (!line.trimmed().isEmpty() && IsInternalUrl(QUrl(line.trimmed())));
	if (m_clean->isChecked() && m_cleanProvider->currentData().toString() != "llama" && (internalPage || !m_fromUrl->isChecked()))
	{
		const auto ans{ QMessageBox::question(this, I18n::T("クラウド AI への送信"),
			QString(internalPage
				? I18n::T("社内ネットワークのページが含まれています。Markdown 整形を %1 で行うと、ページの本文全体がクラウド AI に送信されます。\n"
					"送信してよいですか？（「いいえ」で整形をオフにして取り込みます。ローカルの llama.cpp を選ぶと送信されません）")
				: I18n::T("Markdown 整形を %1 で行うと、選択したファイルの本文全体がクラウド AI に送信されます。\n"
					"送信してよいですか？（「いいえ」で整形をオフにして取り込みます。ローカルの llama.cpp を選ぶと送信されません）"))
				.arg(CleanProviderLabel()),
			QMessageBox::Yes | QMessageBox::No | QMessageBox::Cancel, QMessageBox::No) };
		if (ans == QMessageBox::Cancel) return;
		if (ans == QMessageBox::No) m_clean->setChecked(false);
	}
	m_internalAsked = internalPage;
	StoreEdits();
	if (!ConfirmDiscard(I18n::T("もう一度読み込むと、読み込んだ内容は失われます。続けますか？"))) return;
	CleanupTempFiles();
	m_repeatFiles.clear();
	m_items.clear();
	m_list->clear();
	m_shown = -1;

	if (m_fromUrl->isChecked())
	{
		for (QString line : m_urls->toPlainText().split('\n'))
		{
			line = line.trimmed();
			if (line.isEmpty()) continue;
			QUrl u{ line };
			if (!u.isValid() || !u.scheme().startsWith("http"))
			{
				m_status->setText(I18n::T("URL の形式が正しくありません (http:// または https://): ") + line);
				return;
			}
			m_items << Item{ u.toString(), "url" };
		}
	}
	else if (m_fromFile->isChecked())
	{
		for (const QString& f : m_files)
			if (QFileInfo::exists(f)) m_items << Item{ QFileInfo(f).absoluteFilePath(), "file" };
	}
	else if (!m_paste->toPlainText().trimmed().isEmpty())
	{
		Item it{ I18n::T("貼り付けテキスト"), "text" };
		it.pasted = m_paste->toPlainText();
		m_items << it;
	}
	if (m_items.isEmpty())
	{
		m_status->setText(I18n::T("URL を入力するか、ファイル選択またはテキスト貼り付けを行ってください。"));
		return;
	}
	if (!m_update.isEmpty() && !m_items.isEmpty()) m_items[0].title = m_update.value("title").toString();

	for (int i{ 0 }; i < m_items.size(); i++)
	{
		m_items[i].status = I18n::T("待機中");
		auto* li{ new QListWidgetItem };
		li->setFlags(li->flags() | Qt::ItemIsUserCheckable);
		li->setCheckState(Qt::Checked);
		m_list->addItem(li);
		RefreshRow(i);
	}
	m_list->setCurrentRow(0);
	m_cur = -1;
	SetBusy(true);
	ProcessNext();
}

void AddDocDialog::ExpandLinks()
{
	m_linkQueue.clear();
	for (QString line : m_urls->toPlainText().split('\n'))
	{
		line = line.trimmed();
		if (line.startsWith("http")) m_linkQueue << line;
	}
	if (m_linkQueue.isEmpty()) { m_status->setText(I18n::T("http(s):// から始まる開始 URL を入力してください。")); return; }
	m_linkQueue.removeDuplicates();
	m_linkStart = m_linkQueue;
	m_links.clear();
	m_linkScopes.clear();
	m_linkProblems.clear();
	m_linkLimited = false;
	m_linkOtherSites = m_linkNotPages = m_linkRobots = 0;
	SetBusy(true, I18n::T("サブリンクを取得中…"));
	NextLinks();
}

// All start pages are read. Pages outside their folder are never taken over by themselves: the user ticks them in a list.
void AddDocDialog::LinksDone()
{
	SetBusy(false);
	QHash<QString, qsizetype> at;   // address -> place in the list
	QList<LinkPicker::Link> links;
	for (const LinkPicker::Link& l : m_links)
	{
		if (l.url.isEmpty() || m_linkStart.contains(l.url)) continue;
		if (!at.contains(l.url)) { at.insert(l.url, links.size()); links << l; }
		else if (l.inFolder) links[at.value(l.url)] = l;
	}
	QStringList pages{ m_linkStart };
	QString said{ I18n::T("%1 ページ見つかりました（範囲: %2%3）。不要な行を消して「読み込む」を押してください（目安 約%4分）。") };
	QString scope{ (m_linkScopes + m_linkProblems).join(", ") };
	if (std::any_of(links.begin(), links.end(), [](const LinkPicker::Link& l) { return !l.inFolder; }))
	{
		QStringList left;
		if (m_linkOtherSites > 0) left << QString(I18n::T("ほかのサイト %1 件")).arg(m_linkOtherSites);
		if (m_linkNotPages > 0) left << QString(I18n::T("ログイン・検索・画像など %1 件")).arg(m_linkNotPages);
		if (m_linkRobots > 0) left << QString(I18n::T("サイトが自動取得を断っているもの %1 件")).arg(m_linkRobots);
		QStringList notes;
		if (!left.isEmpty()) notes << I18n::T("一覧に出していないリンク: ") + left.join(I18n::Pick("、", ", "));
		if (m_linkLimited) notes << I18n::T("リンクが多すぎるため、一部だけを表示しています。");
		notes << m_linkProblems;
		LinkPicker pick(m_linkStart, links, notes.join("\n"), this);
		if (pick.exec() != QDialog::Accepted)
		{
			m_status->setText(I18n::T("ページは選ばれていません。URL はそのままです。"));
			return;
		}
		pages = pick.Selected();
		m_status->setText(QString(I18n::T("%1 ページを選びました。「読み込む」を押してください（目安 約%2分）。")).arg(pages.size()).arg(LinkPicker::Minutes((int)pages.size())));
	}
	else
	{
		for (const LinkPicker::Link& l : links) pages << l.url;
		m_status->setText(said.arg(pages.size()).arg(scope, m_linkLimited ? I18n::T(" / 一部のみ") : "").arg(LinkPicker::Minutes((int)pages.size())));
	}
	m_subLinks->setChecked(false);
	m_urls->setPlainText(pages.join("\n"));
	if (pages.size() > 30 && m_clean->isChecked()) m_clean->setChecked(false);
}

void AddDocDialog::NextLinks()
{
	if (m_linkQueue.isEmpty()) { LinksDone(); return; }
	QString url{ m_linkQueue.takeFirst() };
	m_status->setText(I18n::T("サブリンクを取得中… ") + url);
	QProcessEnvironment env{ QProcessEnvironment::systemEnvironment() };
	env.insert("PRAG_LANG", I18n::English() ? "en" : "ja");
	m_linkProc.setProcessEnvironment(env);
	const QString ragExe{ AppConfig::RagServerExe() };
	m_linkProc.setProgram(ragExe);
	m_linkProc.setArguments({ "links", "--url", url, "--depth", QString::number(m_depth->currentIndex() + 1),
		"--max", m_depth->currentIndex() == 0 ? "5000" : "500" });   // depth 2 opens every page it finds
	m_linkProc.setWorkingDirectory(QFileInfo(ragExe).absolutePath());
	m_linkProc.start();
}

void AddDocDialog::ProcessNext()
{
	m_cur++;
	if (m_cur >= m_items.size())
	{
		m_llm.StopLlamaServer();
		StoreEdits();   // a finished document may have been edited while the others were read
		int ok{ 0 };
		for (const Item& it : m_items) if (it.ready) ok++;
		SetBusy(false, QString(I18n::T("%2件中 %1件を読み込みました。右側で確認・編集して「保存して登録」を押してください。"))
			.arg(ok).arg(m_items.size()));
		ShowItem(m_list->currentRow());
		return;
	}
	Item& it{ m_items[m_cur] };
	it.status = I18n::T("抽出中…");
	RefreshRow(m_cur);
	if (m_list->currentRow() == m_cur) ShowItem(m_cur);
	m_status->setText(QString(I18n::T("%1/%2: テキスト抽出中… %3")).arg(m_cur + 1).arg(m_items.size()).arg(it.source));
	if (it.kind == "text")
	{
		OnExtracted(QJsonObject{ { "markdown", it.pasted }, { "source_type", "text" }, { "title", "" } });
		return;
	}
	ReadPage();
}

// Folders with a few pages only are compared with the rest of the site.
QString AddDocDialog::RepeatsKey(const QString& url) const
{
	auto folder = [](const QString& u) { const QUrl q{ u }; return q.authority().toLower() + q.path().section('/', 0, -2); };
	const QString mine{ folder(url) };
	const auto same{ std::count_if(m_items.begin(), m_items.end(), [&](const Item& it) { return it.kind == "url" && folder(it.source) == mine; }) };
	return same >= 3 ? mine + "/" : QUrl(url).authority().toLower();
}

QString AddDocDialog::LeftOutNote(const Item& it)
{
	return it.leftOut > 0 ? QString(I18n::T(" · 共通部分 %1 文字を除外")).arg(it.leftOut) : QString();
}

void AddDocDialog::ReadPage()
{
	const Item& it{ m_items[m_cur] };
	const QString ragExe{ AppConfig::RagServerExe() };
	QProcessEnvironment env{ QProcessEnvironment::systemEnvironment() };
	env.insert("PRAG_SHARED_RAG", QDir::toNativeSeparators(AppConfig::SharedRagDir()));
	env.insert("PRAG_PERSONAL_RAG", QDir::toNativeSeparators(AppConfig::PersonalRagDir()));
	env.insert("PRAG_LANG", I18n::English() ? "en" : "ja");
	QStringList args{ "extract", it.kind == "url" ? "--url" : "--file", it.source };
	if (it.kind == "url" && m_dropRepeats->isChecked() && m_repeatDir.isValid())
	{
		const QString key{ RepeatsKey(it.source) };
		if (!m_repeatFiles.contains(key))
		{
			// The other pages of this import, and the ones the section already has (an update reads one page only).
			QFile list(m_repeatDir.filePath("urls.txt"));
			if (list.open(QIODevice::WriteOnly))
				for (const Item& x : m_items) if (x.kind == "url") list.write(x.source.toUtf8() + "\n");
			list.close();
			m_status->setText(QString(I18n::T("%1/%2: どのページにも同じ文を調べています…")).arg(m_cur + 1).arg(m_items.size()));
			const QString found{ m_repeatDir.filePath(QString("%1.json").arg(m_repeatFiles.size())) };
			QFile::remove(found);   // of an earlier run: when it fails now, the pages are read whole
			QStringList learn{ "repeats", "--url", it.source, "--urls", list.fileName(), "--out", found };
			if (!SectionId().isEmpty()) learn << "--section" << SectionId();
			m_repeatProc.setProcessEnvironment(env);
			m_repeatProc.setProgram(ragExe);
			m_repeatProc.setArguments(learn);
			m_repeatProc.setWorkingDirectory(QFileInfo(ragExe).absolutePath());
			m_repeatProc.start();
			return;
		}
		args << "--repeats" << m_repeatFiles.value(key);
	}
	m_status->setText(QString(I18n::T("%1/%2: テキスト抽出中… %3")).arg(m_cur + 1).arg(m_items.size()).arg(it.source));
	m_proc.setProcessEnvironment(env);
	m_proc.setProgram(ragExe);
	m_proc.setArguments(args);
	m_proc.setWorkingDirectory(QFileInfo(ragExe).absolutePath());
	if (it.kind == "url" && m_cur > 0) QTimer::singleShot(1000, this, [this, cur = m_cur] { if (m_busy && m_cur == cur && m_proc.state() == QProcess::NotRunning) m_proc.start(); });
	else m_proc.start();
}

void AddDocDialog::OnExtracted(const QJsonObject& o)
{
	Item& it{ m_items[m_cur] };
	it.internal = it.internal || o.value("internal").toBool();
	if (it.sourceType.isEmpty()) it.sourceType = o.value("source_type").toString("text");
	if (it.title.trimmed().isEmpty())
	{
		it.title = o.value("title").toString().trimmed();
		if (it.title.isEmpty())
			it.title = it.kind == "file" ? QFileInfo(it.source).completeBaseName() : it.kind == "text" ? QString(I18n::T("貼り付け資料")) : it.source;
	}
	QString md{ o.value("markdown").toString() };
	QString note{ o.value("note").toString() };
	if (!o.value("pdf_path").toString().isEmpty())
	{
		it.pdfTemp = o.value("pdf_path").toString();
		it.fileSha = o.value("file_sha256").toString();
	}
	QString pdf{ it.kind == "file" && it.source.endsWith(".pdf", Qt::CaseInsensitive) ? it.source : it.pdfTemp };
	if (!it.ocr && !pdf.isEmpty())
	{
		int pages{ o.value("pages").toInt() };
		static const QRegularExpression marks{ R"(<!--\s*p\.\d+\s*-->)" };
		int textChars{ (int)QString(md).remove(marks).trimmed().size() };
		bool broken{ o.value("broken_text").toBool() || m_forceOcr->isChecked() };
		QString ocrExe{ AppConfig::DrawingOcrExe() };
		if (!ocrExe.isEmpty() && QFileInfo::exists(ocrExe) && (broken || !note.isEmpty() || (pages > 0 && textChars < pages * 80)))
		{
			m_ocr.SetForceOcr(broken);
			if (broken)
				m_status->setText(QString(I18n::T("%1/%2: PDF のテキスト層が破損しているため全 %3 ページを OCR 解析中…"))
					.arg(m_cur + 1).arg(m_items.size()).arg(pages));
			it.status = broken ? I18n::T("OCR 解析中（文字化け補正）…") : I18n::T("OCR 解析中…");
			RefreshRow(m_cur);
			m_ocr.Read(pdf, ocrExe);
			return;
		}
	}
	if (!it.pdfTemp.isEmpty()) { QFile::remove(it.pdfTemp); it.pdfTemp.clear(); }
	if (md.trimmed().isEmpty())
	{
		it.error = I18n::T("テキストを抽出できませんでした。") + (note.isEmpty() ? QString() : " " + note);
		FinishItem(I18n::T("⚠ 内容なし"));
		return;
	}
	it.rawSha = o.value("raw_sha256").toString(Sha(md));   // of the whole page: the update check compares that
	it.leftOut = o.value("left_out_chars").toInt();
	it.md = md;
	if (m_list->currentRow() == m_cur) ShowItem(m_cur);
	if (!m_clean->isChecked())
	{
		it.ready = true;
		FinishItem(QString(I18n::T("✓ %1 文字")).arg(md.size()) + LeftOutNote(it));
		return;
	}
	const QString cleanProv{ m_cleanProvider->currentData().toString() };
	if (it.internal && !m_internalAsked && cleanProv != "llama")
	{
		// The address looked public, but the page is inside the own network: the user was not asked about sending it.
		it.ready = true;
		FinishItem(QString(I18n::T("✓ %1 文字")).arg(md.size()) + LeftOutNote(it) + I18n::T(" · 社内ネットワークのページのため、AI に送らず整形していません"));
		return;
	}
	const int pieceChars{ cleanProv == "llama"
		? std::clamp(LlmClient::LlamaNumCtx() / 4, 1000, CleanPieceChars)
		: CleanPieceChars };
	m_pieces = Pieces(md, pieceChars);
	m_pieceRetried = QList<bool>(m_pieces.size(), false);
	m_keptRaw = 0;
	m_cleaned.clear();
	m_piece = 0;
	it.status = I18n::T("整形中…");
	RefreshRow(m_cur);
	CleanNext();
}

void AddDocDialog::CleanNext()
{
	Item& it{ m_items[m_cur] };
	if (m_piece >= m_pieces.size())
	{
		it.md = m_cleaned.join("\n\n");
		it.ready = true;
		if (m_keptRaw > 0)
			it.error = QString(I18n::T("%1 か所は欠落防止のため元のテキストを保持しました。")).arg(m_keptRaw);
		FinishItem(QString(I18n::T("✓ 整形済み · %1 文字 (%2パート%3)")).arg(it.md.size()).arg(m_cleaned.size())
			.arg(m_keptRaw > 0 ? QString(I18n::T("・%1か所原文")).arg(m_keptRaw) : QString()) + LeftOutNote(it));
		return;
	}
	LlmRequest req;
	req.provider = m_cleanProvider->currentData().toString();
	req.model = m_cleanModel->currentData().toString();
	if (req.provider == "llama")
	{
		req.effort = "fast";
		req.maxOutputTokens = std::max(1536, (int)m_pieces[m_piece].size() * 3 / 2);
	}
	else
	{
		req.effort = "low";
	}
	req.system = QString(Prompts::CleanMarkdown);
	req.purpose = I18n::T("資料整形");
	req.messages.append({ "user", QString("<source title=\"%1\" part=\"%2/%3\">\n%4\n</source>")
		.arg(it.title, QString::number(m_piece + 1), QString::number(m_pieces.size()), m_pieces[m_piece]) });
	m_llmId++;
	m_llm.Send(m_llmId, req);
}

void AddDocDialog::FinishItem(const QString& status)
{
	m_items[m_cur].status = status;
	RefreshRow(m_cur);
	if (m_list->currentRow() == m_cur) ShowItem(m_cur);
	ProcessNext();
}

void AddDocDialog::RefreshRow(int row)
{
	if (row < 0 || row >= m_list->count()) return;
	const Item& it{ m_items[row] };
	QString name{ it.title.isEmpty() ? (it.kind == "file" ? QFileInfo(it.source).fileName() : it.source) : it.title };
	QListWidgetItem* li{ m_list->item(row) };
	QSignalBlocker block(m_list);
	li->setText(name + "\n" + it.status);
	li->setToolTip(it.source + (it.error.isEmpty() ? QString() : "\n" + it.error));
	if (!it.ready && it.status.startsWith("⚠")) li->setCheckState(Qt::Unchecked);
	UpdateSaveButton();
}

void AddDocDialog::ShowItem(int row)
{
	m_shown = row;
	if (row < 0 || row >= m_items.size()) { m_title->clear(); m_preview->clear(); return; }
	const Item& it{ m_items[row] };
	bool editable{ it.ready && !it.saved && !(m_busy && row == m_cur) };
	m_title->setText(it.title);
	m_preview->setPlainText(it.ready || !it.md.isEmpty() ? it.md : (it.error.isEmpty() ? QString("(%1)").arg(it.status) : "⚠ " + it.error));
	m_title->setReadOnly(!editable);
	m_preview->setReadOnly(!editable);
}

void AddDocDialog::StoreEdits()
{
	if (m_shown < 0 || m_shown >= m_items.size()) return;
	Item& it{ m_items[m_shown] };
	if (!it.ready || it.saved || m_preview->isReadOnly()) return;
	it.md = m_preview->toPlainText();
	it.title = m_title->text().trimmed();
	RefreshRow(m_shown);
}

void AddDocDialog::SaveNext()
{
	if (m_saveQueue.isEmpty())
	{
		CleanupTempFiles();
		int failed{ 0 }, saved{ 0 };
		for (const Item& it : m_items) { if (it.saved) saved++; else if (it.status == I18n::T("⚠ 保存失敗")) failed++; }
		SetBusy(false);
		if (m_closeAfterSave) { QDialog::reject(); return; }
		if (failed == 0) { accept(); return; }
		m_status->setText(QString(I18n::T("%1件登録完了 / %2件失敗（⚠ にマウスを合わせると詳細を表示）")).arg(saved).arg(failed));
		return;
	}
	int i{ m_saveQueue.first() };
	Item& it{ m_items[i] };
	it.status = I18n::T("登録中…");
	RefreshRow(i);
	m_status->setText(QString(I18n::T("「%1」をインデックス登録中…")).arg(it.title));

	QString path{ QDir(QStandardPaths::writableLocation(QStandardPaths::TempLocation))
		.filePath(QString("skippy_doc_%1_%2_%3.md").arg(QCoreApplication::applicationPid()).arg(i).arg(g_opId + 1)) };
	QFile f(path);
	if (!f.open(QIODevice::WriteOnly))
	{
		it.status = I18n::T("⚠ 保存失敗");
		it.error = I18n::T("一時ファイルに書き込めませんでした: ") + path;
		m_saveQueue.removeFirst();
		SaveNext();
		return;
	}
	f.write(it.md.trimmed().toUtf8());
	f.close();
	m_saveTempFiles << path;

	QJsonObject op{
		{ "op", "add_doc" },
		{ "section", SectionId() },
		{ "title", it.title.isEmpty() ? QString(I18n::T("無題の資料")) : it.title },
		{ "source_type", it.sourceType.isEmpty() ? QString("text") : it.sourceType },
		{ "source", it.source },
		{ "md_path", path },
		{ "raw_sha256", it.rawSha },
		{ "ocr", it.ocr }
	};
	if (!it.fileSha.isEmpty()) op.insert("file_sha256", it.fileSha);
	if (!m_update.isEmpty()) op.insert("doc", m_update.value("id").toString());
	m_opId = ++g_opId;
	m_retriever->Op(m_opId, op);
}
