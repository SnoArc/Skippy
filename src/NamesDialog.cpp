#include "NamesDialog.h"
#include "FileNames.h"
#include "FilePreview.h"
#include "I18n.h"
#include "PreviewPanel.h"

#include <QDir>
#include <QFileInfo>
#include <QHBoxLayout>
#include <QHeaderView>
#include <QLabel>
#include <QLineEdit>
#include <QPushButton>
#include <QSettings>
#include <QSplitter>
#include <QTableWidget>
#include <QThread>
#include <QVBoxLayout>
#include <memory>

namespace
{
	constexpr int ReadAtOnce{ 8 };

	QString NoteOf(const QString& reason)
	{
		if (reason == "private") return I18n::T("非公開フォルダの中なので読みません");
		if (reason == "secret") return I18n::T("パスワードや鍵のようなものが入っているので読みません");
		if (reason == "cloud") return I18n::T("クラウドにだけあるので読みません");
		if (reason == "encrypted") return I18n::T("パスワード付きです");
		if (reason == "missing") return I18n::T("もうここにありません");
		if (reason == "empty" || reason == "no text") return I18n::T("文字が見つかりません");
		if (reason == "unsupported") return I18n::T("この形式の文字は読めません");
		return I18n::T("読めませんでした");
	}
}

NamesDialog::NamesDialog(const QStringList& paths, const QString& ai, bool local, const QString& notAllowed, QWidget* parent)
	: QDialog(parent), m_local(local), m_allowed(notAllowed.isEmpty())
{
	setWindowTitle(I18n::T("中身から名前を付ける"));
	resize(1080, 640);
	auto* v{ new QVBoxLayout(this) };
	auto* intro{ new QLabel(!notAllowed.isEmpty() ? notAllowed
		: QString(local ? I18n::T("「名前を考える」を押すと、この PC の AI（%1）が各ファイルのはじめの部分を読んで、名前を提案します。外には何も送りません。")
			: I18n::T("「名前を考える」を押すと、各ファイルのはじめの部分（最大 1,500 文字）と今の名前を %1 に送り、名前を提案してもらいます。写真やスキャンの文字は、この PC で読み取ります。")).arg(ai)) };
	intro->setWordWrap(true);
	v->addWidget(intro);
	auto* wishes{ new QHBoxLayout };
	auto* label{ new QLabel(I18n::T("名前の付け方（任意）:")) };
	m_wishes = new QLineEdit(QSettings().value("namesWishes").toString());
	m_wishes->setMaxLength(300);
	m_wishes->setPlaceholderText(I18n::T("例: 会社名を先に、日付は最後に"));
	label->setBuddy(m_wishes);
	wishes->addWidget(label);
	wishes->addWidget(m_wishes, 1);
	v->addLayout(wishes);

	m_table = new QTableWidget(0, ColCount);
	m_table->setHorizontalHeaderLabels({ "", I18n::T("今の名前"), I18n::T("新しい名前（ダブルクリックで変更）"), I18n::T("メモ") });
	m_table->horizontalHeader()->setSectionResizeMode(ColTick, QHeaderView::ResizeToContents);
	m_table->horizontalHeader()->setSectionResizeMode(ColNew, QHeaderView::Stretch);
	m_table->setColumnWidth(ColOld, 270);
	m_table->setColumnWidth(ColNote, 190);
	m_table->setSelectionBehavior(QAbstractItemView::SelectRows);
	m_table->setEditTriggers(QAbstractItemView::DoubleClicked | QAbstractItemView::EditKeyPressed);
	m_table->setShowGrid(false);
	m_table->setAlternatingRowColors(true);
	m_table->setVerticalScrollMode(QAbstractItemView::ScrollPerPixel);
	m_table->verticalHeader()->setVisible(false);
	m_table->verticalHeader()->setDefaultSectionSize(31);
	m_preview = new PreviewPanel;
	auto* split{ new QSplitter };
	split->setChildrenCollapsible(false);
	split->addWidget(m_table);
	split->addWidget(m_preview);
	split->setStretchFactor(0, 1);
	split->setSizes({ 700, 340 });
	v->addWidget(split, 1);
	m_status = new QLabel;
	m_status->setWordWrap(true);
	m_status->setTextFormat(Qt::PlainText);
	v->addWidget(m_status);

	auto* buttons{ new QHBoxLayout };
	m_suggest = new QPushButton(I18n::T("名前を考える"));
	auto* preview{ new QPushButton(I18n::T("プレビュー")) };
	m_plan = new QPushButton;
	auto* close{ new QPushButton(I18n::T("閉じる")) };
	buttons->addWidget(m_suggest);
	buttons->addWidget(preview);
	buttons->addStretch(1);
	buttons->addWidget(m_plan);
	buttons->addWidget(close);
	v->addLayout(buttons);
	for (QPushButton* b : { preview, m_plan, close }) b->setAutoDefault(false);
	m_suggest->setDefault(true);

	m_filling = true;
	for (const QString& p : paths.mid(0, MaxFiles))
	{
		const int r{ m_table->rowCount() };
		m_rows.append({ QDir::cleanPath(QDir::fromNativeSeparators(p)), {}, {} });
		m_table->insertRow(r);
		for (int c{ 0 }; c < ColCount; c++)
		{
			auto* it{ new QTableWidgetItem(c == ColOld ? QFileInfo(p).fileName() : QString()) };
			it->setFlags(c == ColNew ? Qt::ItemIsEnabled | Qt::ItemIsSelectable | Qt::ItemIsEditable
				: c == ColTick ? Qt::ItemIsEnabled | Qt::ItemIsSelectable | Qt::ItemIsUserCheckable : Qt::ItemIsEnabled | Qt::ItemIsSelectable);
			if (c == ColTick) it->setCheckState(Qt::Unchecked);
			if (c == ColOld) it->setToolTip(QDir::toNativeSeparators(p));
			m_table->setItem(r, c, it);
		}
	}
	m_filling = false;
	m_status->setText(paths.size() > MaxFiles ? QString(I18n::T("%1 件のうち、新しい %2 件です。")).arg(paths.size()).arg(MaxFiles) : QString(I18n::T("%1 件のファイル")).arg(paths.size()));

	auto pathOf = [this](const QModelIndex& i) { return m_rows.value(i.row()).path; };
	PreviewPanel::Follow(m_table, pathOf, [this](const QString& p, bool open) { m_preview->Show(p, open); });
	connect(preview, &QPushButton::clicked, this, [this] { m_preview->Show(m_rows.value(std::max(0, m_table->currentRow())).path); });
	connect(m_table, &QTableWidget::itemChanged, this, [this](QTableWidgetItem* it)
		{
			if (m_filling) return;
			if (it->column() == ColNew) SetNew(it->row(), it->text());   // also what the user types must be a name Windows accepts
			UpdateButtons();
		});
	connect(m_suggest, &QPushButton::clicked, this, [this]
		{
			if (!m_busy) { Suggest(); return; }
			Stop();
			Finish(I18n::T("中止しました。"));
		});
	connect(m_plan, &QPushButton::clicked, this, &QDialog::accept);
	connect(close, &QPushButton::clicked, this, &QDialog::reject);
	UpdateButtons();
}

NamesDialog::~NamesDialog()
{
	if (m_thread && m_thread->wait(10000)) delete m_thread;   // otherwise it is left alone; it knows nothing of this window
}

void NamesDialog::done(int result)
{
	Stop();
	QDialog::done(result);
}

void NamesDialog::Stop()
{
	if (m_busy) emit stopRequested(m_run);
	m_busy = false;
	m_run++;
}

void NamesDialog::Suggest()
{
	QSettings().setValue("namesWishes", m_wishes->text().trimmed());
	for (QList<int>* l : { &m_toRead, &m_toRecognize, &m_toCheck, &m_toAsk, &m_reading, &m_asked }) l->clear();
	m_run++;
	m_busy = true;
	m_waitsForThread = false;
	for (int r{ 0 }; r < m_rows.size(); r++)
	{
		SetNote(r, {});
		if (m_rows[r].text.isEmpty()) m_toRead << r;
		else m_toAsk << r;
	}
	UpdateButtons();
	Next();
}

void NamesDialog::Next()
{
	if (!m_busy) return;
	if (!m_toRead.isEmpty())
	{
		m_status->setText(QString(I18n::T("ファイルを読んでいます…（残り %1 件）")).arg(m_toRead.size()));
		QStringList paths;
		m_reading = m_toRead.mid(0, ReadAtOnce);
		m_toRead = m_toRead.mid(m_reading.size());
		for (const int r : m_reading) paths << QDir::toNativeSeparators(m_rows[r].path);
		emit readRequested(m_run, paths, {});
		return;
	}
	if (!m_toRecognize.isEmpty())
	{
		m_status->setText(QString(I18n::T("写真やスキャンの文字を、この PC で読み取っています…（残り %1 件）")).arg(m_toRecognize.size()));
		m_waitsForThread = m_thread != nullptr;
		if (!m_thread) Recognize(m_toRecognize.takeFirst());   // else: the one of a run that was stopped; it calls Next() at its end
		return;
	}
	if (!m_toCheck.isEmpty())
	{
		QJsonArray texts;
		m_reading = std::exchange(m_toCheck, {});
		for (const int r : m_reading) texts.append(QJsonObject{ { "path", QDir::toNativeSeparators(m_rows[r].path) }, { "text", std::exchange(m_rows[r].text, {}) } });
		emit readRequested(m_run, {}, texts);
		return;
	}
	if (!m_toAsk.isEmpty())
	{
		// The AI on this PC has room for less text at once.
		const int atOnce{ m_local ? 4 : 12 };
		m_asked = m_toAsk.mid(0, atOnce);
		m_toAsk = m_toAsk.mid(atOnce);
		m_status->setText(QString(I18n::T("AI が名前を考えています…（残り %1 件）")).arg(m_asked.size() + m_toAsk.size()));
		QList<FileNames::Item> items;
		for (const int r : m_asked) items.append({ r + 1, QFileInfo(m_rows[r].path).fileName(), m_rows[r].text });
		emit askRequested(m_run, FileNames::System(m_wishes->text()), FileNames::Question(items));
		return;
	}
	int named{ 0 };
	for (int r{ 0 }; r < m_rows.size(); r++) if (!m_table->item(r, ColNew)->text().isEmpty()) named++;
	Finish(QString(I18n::T("%1 件に名前を提案しました。直したいものはダブルクリックで変更できます。まだ何も変わっていません。")).arg(named));
}

void NamesDialog::SetTexts(int run, const QJsonObject& payload)
{
	if (!m_busy || run != m_run) return;
	const QJsonArray items{ payload.value("items").toArray() };
	const QList<int> rows{ std::exchange(m_reading, {}) };
	for (int i{ 0 }; i < rows.size(); i++)
	{
		const QJsonObject o{ items.at(i).toObject() };
		const QString reason{ o.value("reason").toString() };
		m_rows[rows[i]].text = o.value("text").toString();
		if (reason == "picture") m_toRecognize << rows[i];
		else if (!reason.isEmpty() || m_rows[rows[i]].text.isEmpty()) SetNote(rows[i], NoteOf(reason));
		else m_toAsk << rows[i];
	}
	Next();
}

// A scan or a photo of a letter: the text recognition of Windows, in a thread of its own.
void NamesDialog::Recognize(int row)
{
	auto text{ std::make_shared<QString>() };
	m_thread = QThread::create([text, path = m_rows[row].path] { *text = FilePreview::Recognize(path); });
	connect(m_thread, &QThread::finished, this, [this, text, row, run = m_run]
		{
			m_thread->deleteLater();
			m_thread = nullptr;
			if (!m_busy) return;
			if (run != m_run) { if (std::exchange(m_waitsForThread, false)) Next(); return; }
			if (text->size() < 12) SetNote(row, NoteOf("no text"));
			else { m_rows[row].text = text->left(20000); m_toCheck << row; }   // the server looks for passwords in it and shortens it
			Next();
		});
	m_thread->start();
}

void NamesDialog::SetAnswer(const QString& answer)
{
	if (!m_busy) return;
	bool ok{ false };
	const QHash<int, QString> names{ FileNames::Read(answer, ok) };
	for (const int r : std::exchange(m_asked, {}))
	{
		const QString base{ FileNames::Clean(names.value(r + 1), QFileInfo(m_rows[r].path).suffix()) };
		if (!ok) SetNote(r, I18n::T("AI の答えを読み取れませんでした"));
		else if (base.isEmpty() || base == QFileInfo(m_rows[r].path).completeBaseName()) SetNote(r, I18n::T("今の名前のまま"));
		else SetNew(r, base);
	}
	Next();
}

void NamesDialog::SetProblem(const QString& text)
{
	if (m_busy) Finish("✖ " + text);
}

void NamesDialog::Finish(const QString& status)
{
	m_busy = false;
	m_status->setText(status);
	UpdateButtons();
}

// Without the extension or with it: the file keeps its own.
void NamesDialog::SetNew(int row, const QString& name)
{
	const QString base{ FileNames::Clean(name, QFileInfo(m_rows[row].path).suffix()) };
	QSet<QString> used;
	for (int r{ 0 }; r < m_rows.size(); r++)
		if (const QString n{ m_table->item(r, ColNew)->text() }; r != row && !n.isEmpty()) used << (QFileInfo(m_rows[r].path).path() + "/" + n).toCaseFolded();
	const QString full{ base.isEmpty() ? QString() : FileNames::Unique(m_rows[row].path, base, used) };
	m_filling = true;
	m_table->item(row, ColNew)->setText(full);
	m_table->item(row, ColNew)->setToolTip(full);
	m_table->item(row, ColTick)->setCheckState(full.isEmpty() || full == QFileInfo(m_rows[row].path).fileName() ? Qt::Unchecked : Qt::Checked);
	m_filling = false;
}

void NamesDialog::SetNote(int row, const QString& note)
{
	m_filling = true;
	m_table->item(row, ColNote)->setText(note);
	m_table->item(row, ColNote)->setToolTip(note);
	m_filling = false;
}

QList<QPair<QString, QString>> NamesDialog::Renames() const
{
	QList<QPair<QString, QString>> out;
	for (int r{ 0 }; r < m_rows.size(); r++)
	{
		const QString n{ m_table->item(r, ColNew)->text() };
		if (m_table->item(r, ColTick)->checkState() == Qt::Checked && !n.isEmpty() && n != QFileInfo(m_rows[r].path).fileName())
			out.append({ QDir::toNativeSeparators(m_rows[r].path), n });
	}
	return out;
}

void NamesDialog::UpdateButtons()
{
	const qsizetype n{ Renames().size() };
	m_suggest->setText(m_busy ? I18n::T("■ 中止") : I18n::T("名前を考える"));
	m_suggest->setEnabled(m_busy || (m_allowed && !m_rows.isEmpty()));
	m_plan->setText(QString(I18n::T("計画を作成（%1 件）")).arg(n));
	m_plan->setEnabled(n > 0 && !m_busy);
	m_wishes->setEnabled(!m_busy);
}
