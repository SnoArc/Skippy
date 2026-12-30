#include "LinkPicker.h"
#include "I18n.h"

#include <QDialogButtonBox>
#include <QHash>
#include <QHeaderView>
#include <QLabel>
#include <QPushButton>
#include <QTimer>
#include <QTreeWidget>
#include <QTreeWidgetItemIterator>
#include <QUrl>
#include <QVBoxLayout>
#include <algorithm>
#include <utility>

namespace
{
	constexpr int UrlRole{ Qt::UserRole };
	constexpr int ManyPages{ 300 };

	QString Shown(const QString& url) { return QUrl(url).toDisplayString(QUrl::FullyDecoded); }

	QTreeWidgetItem* Branch(const QString& text, qsizetype pages)
	{
		auto* it{ new QTreeWidgetItem({ text, QString(I18n::T("%1 ページ")).arg(pages) }) };
		it->setFlags(it->flags() | Qt::ItemIsUserCheckable | Qt::ItemIsAutoTristate);
		return it;
	}

	QTreeWidgetItem* Page(const QString& title, const QString& url, bool ticked)
	{
		const QString address{ Shown(url) };
		auto* it{ new QTreeWidgetItem({ title.isEmpty() ? address : title, address }) };
		it->setFlags(it->flags() | Qt::ItemIsUserCheckable);
		it->setCheckState(0, ticked ? Qt::Checked : Qt::Unchecked);
		it->setData(0, UrlRole, url);
		it->setToolTip(0, address);
		it->setToolTip(1, address);
		return it;
	}
}

LinkPicker::LinkPicker(const QStringList& startPages, const QList<Link>& links, const QString& leftOut, QWidget* parent)
	: QDialog(parent)
{
	setWindowTitle(I18n::T("取り込むページを選ぶ"));
	resize(820, 620);
	auto* v{ new QVBoxLayout(this) };
	auto* intro{ new QLabel(I18n::T("このページからリンクされているページです。取り込むものにチェックを入れてください。\n"
		"▶ を押すと、見出しごと・ページごとに選べます。")) };
	intro->setWordWrap(true);
	v->addWidget(intro);

	m_tree = new QTreeWidget;
	m_tree->setHeaderLabels({ I18n::T("ページ"), I18n::T("件数 / アドレス") });
	m_tree->setUniformRowHeights(true);
	m_tree->header()->setStretchLastSection(true);
	m_tree->setColumnWidth(0, 430);
	v->addWidget(m_tree, 1);

	struct Group { QString name; bool inFolder; QStringList headings; QHash<QString, QList<const Link*>> pages; qsizetype count{ 0 }; };
	QList<Group> groups;
	QHash<QString, qsizetype> index;
	for (const Link& l : links)
	{
		const QString key{ (l.inFolder ? "1" : "0") + l.group };
		if (!index.contains(key)) { index.insert(key, groups.size()); groups << Group{ l.group, l.inFolder, {}, {} }; }
		Group& g{ groups[index.value(key)] };
		if (!g.pages.contains(l.heading)) g.headings << l.heading;
		g.pages[l.heading] << &l;
		g.count++;
	}
	std::stable_sort(groups.begin(), groups.end(), [](const Group& a, const Group& b)
		{ return a.inFolder != b.inFolder ? a.inFolder : a.count > b.count; });

	QList<QTreeWidgetItem*> top;
	auto* start{ Branch(I18n::T("入力したページ"), startPages.size()) };
	for (const QString& u : startPages) start->addChild(Page({}, u, true));
	top << start;
	for (const Group& g : groups)
	{
		auto* folder{ Branch(g.name, g.count) };
		for (const QString& h : g.headings)
		{
			// One heading only: no level of its own.
			QTreeWidgetItem* into{ g.headings.size() == 1 ? folder : Branch(h.isEmpty() ? QString(I18n::T("（見出しなし）")) : h, g.pages.value(h).size()) };
			for (const Link* l : g.pages.value(h)) into->addChild(Page(l->title, l->url, l->inFolder));
			if (into != folder) folder->addChild(into);
		}
		top << folder;
	}
	m_tree->addTopLevelItems(top);
	// The biggest folder is what the page is a list of: open it, so its headings are seen.
	const auto big{ std::max_element(groups.begin(), groups.end(), [](const Group& a, const Group& b) { return a.count < b.count; }) };
	if (big != groups.end() && big->headings.size() > 1) top[1 + (big - groups.begin())]->setExpanded(true);

	if (!leftOut.isEmpty())
	{
		auto* note{ new QLabel(leftOut) };
		note->setTextFormat(Qt::PlainText);
		note->setWordWrap(true);
		v->addWidget(note);
	}
	m_count = new QLabel;
	m_count->setWordWrap(true);
	v->addWidget(m_count);

	auto* buttons{ new QDialogButtonBox };
	m_ok = buttons->addButton(I18n::T("選んだページを使う"), QDialogButtonBox::AcceptRole);
	m_ok->setObjectName("primaryButton");
	buttons->addButton(I18n::T("キャンセル"), QDialogButtonBox::RejectRole);
	connect(buttons, &QDialogButtonBox::accepted, this, &QDialog::accept);
	connect(buttons, &QDialogButtonBox::rejected, this, &QDialog::reject);
	v->addWidget(buttons);

	// A tick on a folder changes every page in it: count once, afterwards.
	connect(m_tree, &QTreeWidget::itemChanged, this, [this]
		{
			if (std::exchange(m_countQueued, true)) return;
			QTimer::singleShot(0, this, [this] { m_countQueued = false; UpdateCount(); });
		});
	UpdateCount();
}

QStringList LinkPicker::Selected() const
{
	QStringList out;
	for (QTreeWidgetItemIterator it(m_tree); *it; ++it)
		if (const QString u{ (*it)->data(0, UrlRole).toString() }; !u.isEmpty() && (*it)->checkState(0) == Qt::Checked) out << u;
	return out;
}

void LinkPicker::UpdateCount()
{
	const int n{ (int)Selected().size() };
	QString text{ n == 0 ? QString(I18n::T("ページが選ばれていません。")) : QString(I18n::T("選択: %1 ページ（読み込みの目安 約%2分）")).arg(n).arg(Minutes(n)) };
	if (n > ManyPages) text += "\n" + QString(I18n::T("ページ数が多いです。まず見出し 1 つ分だけ取り込んで、内容を確かめることをおすすめします。"));
	m_count->setText(text);
	m_ok->setEnabled(n > 0);
}
