#pragma once
#include <QApplication>
#include <QDir>
#include <QFileInfo>
#include <QFont>
#include <QFontDatabase>
#include <QPainter>
#include <QPixmap>
#include <QHeaderView>
#include <QTableView>
#include <QTreeView>
#include <QVariant>
#include <QRegularExpression>
#include <cmath>
#include <QSettings>
#include <QStandardPaths>
#include <QString>
#include <QWidget>
#include <algorithm>

#ifdef _WIN32
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <dwmapi.h>
#endif

// Calm, low-glare dark workspace theme with soft steel-blue & dusty-crimson accents
// and user-configurable font family, size, and weight.
namespace Theme
{
	inline constexpr const char* Bg{ "#14171f" };          // calm charcoal-slate canvas
	inline constexpr const char* Sidebar{ "#10131a" };     // gently recessed sidebar
	inline constexpr const char* Surface{ "#1a1f2b" };     // elevated composer, cards, inputs
	inline constexpr const char* Border{ "#262e3f" };      // quiet hairline border
	inline constexpr const char* Text{ "#cbd5e1" };        // soft, easy-on-eyes body text
	inline constexpr const char* Muted{ "#8492a6" };       // quiet secondary text
	inline constexpr const char* Accent{ "#5b8def" };      // soft steel blue
	inline constexpr const char* AccentRed{ "#d96b75" };   // soft dusty crimson

	struct FontSettings
	{
		QString family;
		double sizePt{ 10.5 };
		int weight{ 400 }; // 400 = Regular, 500 = Medium, 600 = SemiBold
	};

	inline QString DefaultFontFamily()
	{
		const QStringList installed{ QFontDatabase::families() };
		// Prefer solid, crisp bilingual EN+JP UI fonts that never resolve to Thin/Light faces on Windows.
		for (const QString& cand : {
				QStringLiteral("BIZ UDPGothic"),
				QStringLiteral("BIZ UDPゴシック"),
				QStringLiteral("Meiryo UI"),
				QStringLiteral("Yu Gothic UI"),
				QStringLiteral("Segoe UI Variable Text"),
				QStringLiteral("Segoe UI") })
		{
			if (installed.contains(cand, Qt::CaseInsensitive)) return cand;
		}
		return QStringLiteral("Meiryo UI");
	}

	// UI zoom (Ctrl + mouse wheel / Ctrl+= / Ctrl+- / Ctrl+0), like Claude Code: scales every font size and the
	// stylesheet's pixel sizes (padding, corners, check boxes, scroll bars). 1.0 = 100 %.
	inline constexpr double MinZoom{ 0.7 };
	inline constexpr double MaxZoom{ 2.0 };
	inline double ZoomFactor()
	{
		return std::clamp(QSettings().value("uiZoom", 1.0).toDouble(), MinZoom, MaxZoom);
	}
	inline int Px(int px) { return std::max(px > 0 ? 1 : 0, static_cast<int>(px * ZoomFactor() + 0.5)); }

	// applyZoom = false: the saved base size (the Settings dialog shows and saves that, never the zoomed size).
	inline FontSettings ReadFontSettings(bool applyZoom = true)
	{
		QSettings s;
		FontSettings fs;
		fs.family = s.value("uiFontFamily").toString().trimmed();
		if (fs.family.isEmpty() || !QFontDatabase::families().contains(fs.family, Qt::CaseInsensitive))
			fs.family = DefaultFontFamily();
		fs.sizePt = std::clamp(s.value("uiFontSize", 10.5).toDouble(), 8.5, 16.0) * (applyZoom ? ZoomFactor() : 1.0);
		fs.weight = s.value("uiFontWeight", 400).toInt();
		if (fs.weight != 400 && fs.weight != 500 && fs.weight != 600) fs.weight = 400;
		return fs;
	}

	inline QStringList BuildFontFallbackChain(const QString& primary)
	{
		QStringList fams;
		if (!primary.isEmpty()) fams << primary;
		for (const QString& fb : {
				QStringLiteral("BIZ UDPGothic"),
				QStringLiteral("BIZ UDPゴシック"),
				QStringLiteral("Meiryo UI"),
				QStringLiteral("Yu Gothic UI"),
				QStringLiteral("Segoe UI") })
		{
			if (!fams.contains(fb, Qt::CaseInsensitive)) fams << fb;
		}
		return fams;
	}

	inline QString CssFontFamilyList(const QString& primary)
	{
		QStringList quoted;
		for (QString fam : BuildFontFallbackChain(primary))
		{
			fam.replace('\'', "");
			fam.replace('"', "");
			quoted << ("'" + fam + "'");
		}
		return quoted.join(", ");
	}

	inline QFont MakeFont(const FontSettings& fs, double ptOffset = 0.0, int weightOverride = -1)
	{
		QFont f;
		f.setFamilies(BuildFontFallbackChain(fs.family));
		f.setStyleName(QString());
		f.setPointSizeF(std::max(7.5, fs.sizePt + ptOffset));
		const int w{ weightOverride > 0 ? weightOverride : fs.weight };
		f.setWeight(static_cast<QFont::Weight>(w));
		f.setStyleHint(QFont::SansSerif);
		f.setStyleStrategy(static_cast<QFont::StyleStrategy>(QFont::PreferAntialias | QFont::PreferQuality));
		f.setHintingPreference(QFont::PreferDefaultHinting);
		return f;
	}

	// Applies Windows 11 dark titlebar matching Theme::Bg to windows and dialogs.
	inline void ApplyDarkTitleBar(QWidget* w)
	{
#ifdef _WIN32
		if (!w) return;
		HWND hwnd{ reinterpret_cast<HWND>(w->winId()) };
		if (!hwnd) return;
		BOOL dark{ TRUE };
		DwmSetWindowAttribute(hwnd, 20, &dark, sizeof(dark));
		COLORREF caption{ RGB(0x14, 0x17, 0x1f) };
		DwmSetWindowAttribute(hwnd, 35, &caption, sizeof(caption));
#else
		Q_UNUSED(w);
#endif
	}

	inline QString ArrowPath()
	{
		QString dir{ QStandardPaths::writableLocation(QStandardPaths::AppDataLocation) };
		QDir().mkpath(dir);
		QString path{ dir + "/chevron_v3.png" };
		if (!QFileInfo::exists(path))
		{
			QPixmap pm(20, 12);
			pm.fill(Qt::transparent);
			QPainter p(&pm);
			p.setRenderHint(QPainter::Antialiasing);
			p.setPen(QPen(QColor("#7b889c"), 1.8, Qt::SolidLine, Qt::RoundCap, Qt::RoundJoin));
			p.drawPolyline(QPolygonF{ { 4.8, 3.6 }, { 10.0, 8.6 }, { 15.2, 3.6 } });
			p.end();
			pm.save(path, "PNG");
		}
		return QDir::fromNativeSeparators(path);
	}

	// Crisp soft-blue checkmark icon for checkboxes across the app
	inline QString CheckIconPath(bool indeterminate = false)
	{
		QString dir{ QStandardPaths::writableLocation(QStandardPaths::AppDataLocation) };
		QDir().mkpath(dir);
		QString path{ dir + (indeterminate ? "/check_partial_v4.png" : "/check_on_v4.png") };
		if (!QFileInfo::exists(path))
		{
			QPixmap pm(28, 28);
			pm.fill(Qt::transparent);
			QPainter p(&pm);
			p.setRenderHint(QPainter::Antialiasing);
			p.setBrush(QColor(indeterminate ? "#3c609e" : "#4a76c7"));
			p.setPen(Qt::NoPen);
			p.drawRoundedRect(QRectF(1.0, 1.0, 26.0, 26.0), 7.0, 7.0);
			p.setPen(QPen(QColor("#f1f5f9"), 2.8, Qt::SolidLine, Qt::RoundCap, Qt::RoundJoin));
			if (indeterminate)
				p.drawLine(QPointF(7.5, 14.0), QPointF(20.5, 14.0));
			else
				p.drawPolyline(QPolygonF{ { 6.8, 14.5 }, { 11.8, 19.4 }, { 21.2, 9.0 } });
			p.end();
			pm.save(path, "PNG");
		}
		return QDir::fromNativeSeparators(path);
	}

	inline QString StyleSheet()
	{
		const FontSettings fs{ ReadFontSettings() };
		auto pt = [&](double delta) -> QString { return QString::number(std::max(6.0, fs.sizePt + delta * ZoomFactor()), 'f', 1) + "pt"; };
		const QString fontCss{ CssFontFamilyList(fs.family) };
		const QString bodyWeight{ QString::number(fs.weight) };

		QString qss{ QString(R"(
/* ---- Base widget defaults (scoped to QWidget, never '*') ---- */
QWidget { font-family: FONT_FAMILY; font-weight: BODY_WEIGHT; color: %5; selection-background-color: #263d66; selection-color: #eef2f7; }
QMainWindow, QDialog, QMessageBox { background: %1; }
QLabel { background: transparent; }
QToolTip { background: #1c2230; color: #dce4f0; border: 1px solid #2d374c; border-radius: 7px; padding: 6px 9px; font-size: PT_MICRO; }

QSplitter::handle { background: #1e2432; }
QSplitter::handle:horizontal { width: 1px; }
QSplitter::handle:vertical { height: 1px; }
QSplitter::handle:hover { background: #466bb0; }

QGroupBox { border: 1px solid %4; border-radius: 10px; margin-top: 14px; padding: 14px 12px 12px 12px; font-weight: 700; font-size: PT_CHROME; color: #dbe3ef; background: #161a24; }
QGroupBox::title { subcontrol-origin: margin; left: 12px; padding: 0 6px; color: #dbe3ef; }

QTabWidget::pane { border: 1px solid %4; border-radius: 10px; background: %1; top: -1px; }
QTabBar::tab { background: transparent; color: %6; border: none; border-bottom: 2px solid transparent; padding: 9px 16px; margin-right: 6px; font-weight: 500; font-size: PT_CHROME; }
QTabBar::tab:hover { color: #dce4f0; background: #1a202d; border-top-left-radius: 8px; border-top-right-radius: 8px; }
QTabBar::tab:selected { color: #e8eef6; border-bottom: 2px solid %7; font-weight: 700; }

QLineEdit, QPlainTextEdit, QSpinBox { background: %3; border: 1px solid %4; border-radius: 8px; padding: 6px 10px; color: #d8e0ec; font-size: PT_CHROME; }
QLineEdit:focus, QPlainTextEdit:focus, QSpinBox:focus { border-color: #4f79cc; background: #1d2331; }
QLineEdit:read-only, QPlainTextEdit:read-only { background: #161b26; color: #9aa7bc; }

/* Keep padding and font-weight identical on :default so Qt never clips button text */
QPushButton { background: %3; border: 1px solid %4; border-radius: 8px; padding: 6px 14px; color: #d4dce8; font-size: PT_CHROME; }
QPushButton:hover { background: #222938; border-color: #38445c; color: #e8eef6; }
QPushButton:pressed { background: #1c2230; }
QPushButton:disabled { color: #546075; border-color: #1f2534; background: #151923; }
QPushButton:default { background: #3b63ad; color: #f1f5f9; border: 1px solid #4974c4; }
QPushButton:default:hover { background: #4a75c4; border-color: %7; }
QPushButton:default:disabled { background: #202c42; border-color: #25334d; color: #64748b; }
QMessageBox QPushButton, QDialogButtonBox QPushButton { min-width: 74px; }

QComboBox { combobox-popup: 0; background: %3; border: 1px solid %4; border-radius: 8px; padding: 5px 24px 5px 10px; color: #d4dce8; min-height: 22px; font-size: PT_CHROME; }
QComboBox:hover { border-color: #38445c; background: #1f2534; }
QComboBox::drop-down { subcontrol-origin: padding; subcontrol-position: center right; width: 20px; border: none; }
QComboBox::down-arrow { image: url(ARROW); width: 10px; height: 6px; }
QComboBox QAbstractItemView { background: #191e2a; border: 1px solid #2d374c; border-radius: 8px; color: #d4dce8; selection-background-color: #223454; outline: 0; padding: 4px; }

QCheckBox, QRadioButton { spacing: 7px; color: %5; font-size: PT_CHROME; }
QCheckBox::indicator { width: 15px; height: 15px; border: 1px solid #48546b; border-radius: 4px; background: #141822; }
QCheckBox::indicator:hover { border-color: %7; }
QCheckBox::indicator:checked { border: none; image: url(CHECK_ON); }
QRadioButton::indicator { width: 15px; height: 15px; border: 1px solid #48546b; border-radius: 8px; background: #141822; }
QRadioButton::indicator:hover { border-color: %7; }
QRadioButton::indicator:checked { background: %7; border-color: %7; }

QListWidget, QTableWidget, QTreeWidget { background: #151923; border: 1px solid %4; border-radius: 10px; outline: 0; gridline-color: transparent; font-size: PT_CHROME; }
QListWidget::item, QTreeWidget::item { padding: 4px 6px; border-radius: 6px; }
QListWidget::item:hover, QTreeWidget::item:hover { background: #1d2332; }
QListWidget::item:selected, QTreeWidget::item:selected { background: #213250; color: #eef2f7; }
QTableWidget::item { padding: 5px 8px; border-bottom: 1px solid #1e2433; }
QTableWidget::item:hover { background: #1c2231; }
QTableWidget::item:selected { background: #213250; color: #eef2f7; }
QListWidget::indicator, QTableWidget::indicator, QTreeWidget::indicator { width: 15px; height: 15px; border: 1px solid #48546b; border-radius: 4px; background: #141822; }
QListWidget::indicator:checked, QTableWidget::indicator:checked, QTreeWidget::indicator:checked { border: none; image: url(CHECK_ON); }
QTreeWidget::indicator:indeterminate { border: none; image: url(CHECK_PARTIAL); }
QHeaderView::section { background: #181d29; color: #93a1b5; border: none; border-bottom: 1px solid %4; padding: 7px 10px; font-weight: 700; font-size: PT_MICRO; }

QMenu { background: #191e2a; border: 1px solid #2d374c; border-radius: 10px; color: #d4dce8; padding: 5px; font-size: PT_CHROME; }
QMenu::item { padding: 7px 16px; border-radius: 6px; }
QMenu::item:selected { background: #223454; color: #eef2f7; }
QMenu::separator { height: 1px; background: #242c3d; margin: 5px 8px; }

/* ---- Slim whisper-quiet scrollbars ---- */
QScrollBar:vertical { background: transparent; width: 7px; margin: 2px 1px; }
QScrollBar::handle:vertical { background: #2a3245; border-radius: 3px; min-height: 32px; }
QScrollBar::handle:vertical:hover { background: #3e4b66; }
QScrollBar::add-line:vertical, QScrollBar::sub-line:vertical, QScrollBar::add-page:vertical, QScrollBar::sub-page:vertical { background: none; height: 0; }
QScrollBar:horizontal { background: transparent; height: 7px; margin: 1px 2px; }
QScrollBar::handle:horizontal { background: #2a3245; border-radius: 3px; min-width: 32px; }
QScrollBar::handle:horizontal:hover { background: #3e4b66; }
QScrollBar::add-line:horizontal, QScrollBar::sub-line:horizontal, QScrollBar::add-page:horizontal, QScrollBar::sub-page:horizontal { background: none; width: 0; }

/* ---- Main window regions ---- */
#root, #main, #scroll, #conversation, #composerWrap { background: %1; }

/* ---- Left Sidebar (calm, quiet chrome) ---- */
#sidebar { background: %2; }
#brand { font-size: PT_BRAND; font-weight: 700; color: #e6ecf5; padding: 4px 8px 10px 8px; }
#sectionLabel { color: #677489; font-size: PT_MICRO; font-weight: 700; padding: 10px 8px 4px 8px; }
#choiceQuestion { font-size: PT_CARD; font-weight: 700; color: #e8eef6; padding: 2px 0 2px 0; }
#choiceButton { text-align: left; min-height: 30px; background: #1a2232; border: 1px solid #3b63ad; border-radius: 8px; padding: 9px 16px; font-size: PT_BODY; color: #e4ebf5; }
#choiceButton:hover { background: #223454; }
#choiceButton:disabled { background: #161a24; border: 1px solid #2d374c; color: #677489; }
#choiceButton[chosen="true"]:disabled { background: #263d66; border: 1px solid #4974c4; color: #eef2f7; }
#sideButton { text-align: left; min-height: 22px; background: transparent; border: none; border-radius: 8px; padding: 7px 10px; font-size: PT_CHROME; color: #9aa7bc; }
#sideButton:hover { background: #191f2d; color: #e2e8f0; }
#newChat { text-align: left; min-height: 24px; background: #1a263d; border: 1px solid #2a3e63; border-radius: 9px; padding: 8px 12px; font-size: PT_CHROME; color: #b4cdf8; font-weight: 600; }
#newChat:hover { background: #243657; border-color: #466bb0; color: #eef2f7; }
#chatList { background: transparent; border: none; outline: 0; font-size: PT_CHROME; }
#chatList::item { padding: 0px; border-radius: 8px; margin: 1px 0px; color: #a8b4c7; }
#chatRow { background: transparent; }
#chatTitleLabel { color: #b4bfd1; font-size: PT_CHROME; background: transparent; }
#chatSearch { background: #151a26; border: 1px solid #232b3c; border-radius: 8px; padding: 4px 8px; margin: 0px 4px 4px 4px; font-size: PT_CHROME; }
#chatMenu { background: transparent; border: none; color: #6d7b91; font-size: 11pt; font-weight: 600; padding: 2px 6px; border-radius: 6px; }
#chatMenu:hover { background: #263149; color: #e6ecf5; }
#projectTitleLabel { color: #dce4f0; font-size: PT_CHROME; font-weight: 600; background: transparent; }
#projectMenu, #projectNew { background: transparent; border: none; color: #6d7b91; font-size: 11pt; font-weight: 600; padding: 2px 5px; border-radius: 6px; }
#projectMenu:hover, #projectNew:hover { background: #263149; color: #e6ecf5; }
#chatList::item:hover { background: #181e2b; }
#chatList::item:selected { background: #1d2a42; color: #e6ecf5; }
#sideDivider { background: #1d2331; max-height: 1px; min-height: 1px; border: none; }
#keyStateBtn { text-align: left; background: transparent; border: none; border-radius: 8px; padding: 6px 10px; font-size: PT_MICRO; color: #7b889e; }
#keyStateBtn:hover { background: #191f2d; color: #cbd5e1; }

/* ---- Right Knowledge Base Panel ---- */
#ragPanel, #previewPanel { background: %2; }
#ragHint { color: %6; font-size: PT_MICRO; padding: 0px 8px 4px 8px; }
#ragTree { background: transparent; border: none; outline: 0; font-size: PT_CHROME; }
#ragTree::item { padding: 4px 3px; border-radius: 6px; color: #b4bfd1; }
#ragTree::item:hover { background: #181e2b; }
#ragTree::item:selected { background: #1d2a42; color: #e6ecf5; }
#ragTree::indicator { width: 15px; height: 15px; border: 1px solid #48546b; border-radius: 4px; background: #141822; }
#ragTree::indicator:checked { border: none; image: url(CHECK_ON); }
#ragTree::indicator:indeterminate { border: none; image: url(CHECK_PARTIAL); }
#ragView { background: #141822; border: 1px solid #222a3a; border-radius: 10px; font-size: PT_CHROME; color: #cbd5e1; }
#ragButton { background: #191f2c; border: 1px solid #262f42; border-radius: 7px; padding: 4px 10px; min-height: 20px; color: #b4bfd1; font-size: PT_MICRO; }
#ragButton:hover { background: #222b3d; border-color: #4a70b8; color: #e6ecf5; }
#ragButton:disabled { color: #525e73; border-color: #1e2432; background: #141822; }

/* ---- Minimal Calm Top Header ---- */
#header { background: %1; border-bottom: 1px solid #1f2533; }
#chatTitle { font-size: PT_TITLE; font-weight: 700; color: #e6ecf5; }
#keyState { color: %6; font-size: PT_MICRO; }
#ragToggle { background: transparent; border: 1px solid transparent; border-radius: 8px; padding: 5px 10px; color: #94a2b8; font-size: PT_CHROME; font-weight: 500; }
#ragToggle:hover { background: #1d2332; border-color: #2b3448; color: #e2e8f0; }
#ragToggle:checked { background: #1e2d47; border-color: #3c5b94; color: #b4cdf8; }
#privacyPill { background: transparent; border: 1px solid transparent; border-radius: 8px; padding: 4px 8px; color: #94a2b8; font-size: PT_CHROME; }
#privacyPill:hover { background: #1d2332; border-color: #2b3448; color: #e2e8f0; }
#privacyPill::menu-indicator { image: none; width: 0px; }
#iconGhost { background: transparent; border: 1px solid transparent; border-radius: 7px; padding: 4px 8px; color: #8492a6; font-size: 10.5pt; }
#iconGhost:hover { background: #1d2332; color: #e2e8f0; }

/* ---- Calm Welcome Hero & Prompt Chips ---- */
#hello { color: #e8eef6; font-size: PT_HERO; font-weight: 700; padding-top: 8px; }
#helloSub { color: %6; font-size: PT_BODY; padding-top: 6px; padding-bottom: 14px; }
#quickChip { text-align: left; background: #181d28; border: 1px solid #252d3e; border-radius: 11px; padding: 12px 15px; color: #c4cfdf; font-size: PT_CHROME; font-weight: 500; }
#quickChip:hover { background: #1e283b; border-color: #496fb8; color: #eef2f7; }

/* ---- Conversation Bubbles & Thought Pill ---- */
#userBubble { background: #1c2436; border: 1px solid #2b3852; border-radius: 14px; }
#userText { font-size: PT_BODY; color: #e2e8f0; }
#botBlock { background: transparent; border: none; }
#botText { font-size: PT_BODY; color: %5; }
#botText[error="true"] { color: #e89ca3; }
#status { color: #6c798f; font-size: PT_MICRO; }
#sources { color: #8cb2f0; font-size: PT_MICRO; }
#reasonToggle { background: #181d29; border: 1px solid #252e40; border-radius: 8px; color: #8e9cb2; font-size: PT_MICRO; font-weight: 500; padding: 5px 11px; }
#reasonToggle:hover { background: #1f2738; border-color: #384766; color: #d8e0ec; }
#thinking { color: #94a3b8; font-family: 'Cascadia Mono', 'Consolas', FONT_FAMILY; font-size: PT_MICRO; background: #131722; border: 1px solid #232b3c; border-left: 2px solid #4c73bd; border-radius: 8px; padding: 8px 10px; }

/* ---- Soft Semantic Action Buttons ---- */
#primaryButton { background: #3b63ad; border: 1px solid #4873c4; border-radius: 8px; padding: 6px 15px; color: #f1f5f9; font-size: PT_CHROME; font-weight: 600; }
#primaryButton:hover { background: #4a75c4; border-color: %7; color: #ffffff; }
#primaryButton:disabled { background: #1e2636; border-color: #263145; color: #566378; }
#accentButton { background: #1b2840; border: 1px solid #385891; border-radius: 8px; padding: 5px 13px; color: #adc8f5; font-size: PT_CHROME; font-weight: 600; }
#accentButton:hover { background: #263b61; border-color: %7; color: #eef2f7; }
#accentButton:disabled { background: transparent; border-color: #232b3b; color: #546075; }
#secondaryButton { background: transparent; border: 1px solid #283144; border-radius: 8px; padding: 5px 12px; color: #9aa7bc; font-size: PT_CHROME; }
#secondaryButton:hover { background: #1d2434; border-color: #3c4a66; color: #e2e8f0; }
#secondaryButton:disabled { background: transparent; border-color: #1e2433; color: #525e73; }
#dangerButton { background: #6e2d36; border: 1px solid #9c4450; border-radius: 8px; padding: 6px 14px; color: #f7d7da; font-size: PT_CHROME; font-weight: 600; }
#dangerButton:hover { background: #8c3844; border-color: %8; color: #ffffff; }
#dangerButton:disabled { background: #2e1b1f; border-color: #42252b; color: #825d64; }

/* ---- Elevated Results & Plan Approval Cards ---- */
#nasCard, #nasResultsCard { background: #171c27; border: 1px solid #252e40; border-radius: 12px; }
#nasCardTitle { font-size: PT_CARD; font-weight: 700; color: #e6ecf5; }
#nasCardHint { font-size: PT_MICRO; color: %6; }
#nasCardWarn { color: #e89ca3; font-size: PT_CHROME; }
#nasTable { background: #131822; alternate-background-color: #171d29; border: 1px solid #232b3d; border-radius: 9px; gridline-color: transparent; font-size: PT_CHROME; color: #cfd8e6; }
#nasTable::item { padding: 5px 8px; border-bottom: 1px solid #1e2536; }
#nasTable::item:hover { background: #1d2638; }
#nasTable::item:selected { background: #213250; color: #eef2f7; }
#nasTable::indicator { width: 15px; height: 15px; border: 1px solid #4d5b75; border-radius: 4px; background: #141822; }
#nasTable::indicator:hover { border-color: %7; }
#nasTable::indicator:checked { border: none; image: url(CHECK_ON); }
#nasCardState { color: #93b4f5; font-size: PT_CHROME; font-weight: 600; }
#nasCardState[error="true"] { color: #e89ca3; }
#nasProgress { background: #202838; border: none; border-radius: 4px; height: 6px; text-align: center; }
#nasProgress::chunk { background: %7; border-radius: 4px; }
#nasProgressText { color: #b8c4d6; font-size: PT_MICRO; }

/* ---- Floating Composer & Soft Slash Highlights ---- */
#composer { background: %3; border: 1px solid #2a3347; border-radius: 15px; }
#composer[focused="true"] { border: 1px solid #496fb8; background: #1d2330; }
#composer[slashCmd="deep"] { border: 1.5px solid %7; background: #192438; }
#composer[slashCmd="shallow"] { border: 1.5px solid %8; background: #291c22; }
#commandMenu { background: #191e2a; border: 1px solid #35425c; border-radius: 10px; padding: 3px; font-size: PT_CHROME; }
#slashPill { border-radius: 7px; padding: 3px 10px; font-size: PT_MICRO; font-weight: 600; }
#slashPill[slashCmd="deep"] { background: #223659; color: #b8d0fa; border: 1px solid #3c5d94; }
#slashPill[slashCmd="shallow"] { background: #45242c; color: #f0b8be; border: 1px solid #7d3e49; }
#input { background: transparent; border: none; border-radius: 0px; padding: 2px 2px; font-size: PT_BODY; color: #e2e8f0; }
#input:focus { border: none; background: transparent; }
#pill { combobox-popup: 0; background: transparent; border: 1px solid transparent; border-radius: 8px; padding: 4px 18px 4px 8px; color: #8c9ab0; font-size: PT_MICRO; min-height: 20px; }
#pill:hover, #pill:on { background: #222a3b; border-color: #303b54; color: #e2e8f0; }
#pill::drop-down { subcontrol-origin: padding; subcontrol-position: center right; width: 16px; border: none; }
#pill::down-arrow { image: url(ARROW); width: 9px; height: 5px; }
#pill QAbstractItemView { background: #191e2a; border: 1px solid #2d374c; border-radius: 8px; padding: 4px; color: #d4dce8; outline: 0; }
#pill QAbstractItemView::item { min-height: 26px; padding: 2px 10px; border-radius: 6px; }
#pill QAbstractItemView::item:hover { background: #20283a; }
#pill QAbstractItemView::item:selected { background: #223454; color: #eef2f7; }
#pillIcon { padding-left: 4px; }
#webToggle { color: #b4bfd1; font-size: PT_CHROME; padding-left: 4px; spacing: 5px; }
#webToggle::indicator { width: 14px; height: 14px; border: 1px solid #48546b; border-radius: 4px; background: transparent; }
#webToggle::indicator:checked { border: none; image: url(CHECK_ON); }
#attach { background: transparent; border: 1px solid #293245; border-radius: 9px; min-width: 30px; min-height: 30px; font-size: 12pt; color: #8c9ab0; }
#attach:hover { background: #222a3b; border-color: #496fb8; color: #9ec0f8; }
#chip { background: #20283a; border: 1px solid #2f3b54; border-radius: 9px; }
#chipText { color: #d8e0ec; font-size: PT_MICRO; }
#chipClose { background: transparent; border: none; color: %6; font-size: PT_MICRO; padding: 2px 6px; }
#chipClose:hover { color: #e89ca3; }
#send { background: #3b63ad; color: #f1f5f9; border: none; border-radius: 10px; min-width: 34px; min-height: 34px; font-size: 13.5pt; font-weight: 700; }
#send:hover { background: #4c77c7; color: #ffffff; }
#send:disabled { background: #1f2737; color: #546075; }
#stop { background: #8f3a45; color: #f8e1e4; border: none; border-radius: 10px; min-width: 34px; min-height: 34px; font-size: 10.5pt; }
#stop:hover { background: #a84754; color: #ffffff; }
#fontPreview { background: #141822; border: 1px solid #262e3f; border-radius: 9px; padding: 10px 12px; color: #cbd5e1; }
)").arg(Bg, Sidebar, Surface, Border, Text, Muted, Accent, AccentRed) };

		qss.replace("FONT_FAMILY", fontCss)
			.replace("BODY_WEIGHT", bodyWeight)
			.replace("PT_HERO", pt(12.5))
			.replace("PT_BRAND", pt(2.0))
			.replace("PT_TITLE", pt(1.2))
			.replace("PT_CARD", pt(0.5))
			.replace("PT_BODY", pt(0.0))
			.replace("PT_CHROME", pt(-1.0))
			.replace("PT_MICRO", pt(-1.7))
			.replace("ARROW", ArrowPath())
			.replace("CHECK_ON", CheckIconPath(false))
			.replace("CHECK_PARTIAL", CheckIconPath(true));
		// Zoom: scale every pixel size of the stylesheet with the fonts (1px lines stay at least 1px).
		if (const double z{ ZoomFactor() }; std::abs(z - 1.0) > 0.001)
		{
			static const QRegularExpression pxRx{ R"((\d+(?:\.\d+)?)px)" };
			QString scaled;
			qsizetype last{ 0 };
			for (auto it{ pxRx.globalMatch(qss) }; it.hasNext(); )
			{
				const auto m{ it.next() };
				const double v{ m.captured(1).toDouble() };
				scaled += qss.mid(last, m.capturedStart() - last);
				scaled += QString::number(v <= 0 ? 0 : std::max(1, static_cast<int>(v * z + 0.5))) + "px";
				last = m.capturedEnd();
			}
			scaled += qss.mid(last);
			qss = scaled;
		}
		return qss;
	}

	// Zoom for sizes set in code (setFixedWidth / setFixedHeight / setMinimumWidth / column widths): the 100 % value is
	// remembered on the widget the first time it is seen, then scaled by the zoom. Idempotent: call it as often as needed.
	// A hidden column has the width 0: that is not its own width, which is remembered when it is shown.
	inline QVariantList ZoomBaseColumns(QWidget* view, const QHeaderView* h)
	{
		QVariantList base{ view->property("zoomBaseCols").toList() };
		bool changed{ base.isEmpty() };
		for (int i{ 0 }; i < h->count(); i++)
		{
			if (i >= base.size()) { if (!changed) break; base << h->sectionSize(i); }
			else if (base[i].toInt() == 0 && h->sectionSize(i) > 0) { base[i] = h->sectionSize(i); changed = true; }
		}
		if (changed) view->setProperty("zoomBaseCols", base);
		return base;
	}

	inline void ApplyZoomToWidget(QWidget* w)
	{
		if (!w) return;
		const double z{ ZoomFactor() };
		const bool ownHeight{ w->property("zoomOwnHeight").toBool() };   // height computed from content (follows the zoom itself)
		auto scaled = [z](int base) { return std::max(1, static_cast<int>(base * z + 0.5)); };
		const int maxW{ w->maximumWidth() }, maxH{ w->maximumHeight() };
		if (w->minimumWidth() == maxW && maxW > 0 && maxW < QWIDGETSIZE_MAX)
		{
			if (!w->property("zoomBaseW").isValid()) w->setProperty("zoomBaseW", maxW);
			const int nw{ scaled(w->property("zoomBaseW").toInt()) };
			if (nw != maxW) w->setFixedWidth(nw);
		}
		else if (!w->isWindow() && w->minimumWidth() > 0 && maxW == QWIDGETSIZE_MAX)
		{
			if (!w->property("zoomBaseMinW").isValid()) w->setProperty("zoomBaseMinW", w->minimumWidth());
			w->setMinimumWidth(scaled(w->property("zoomBaseMinW").toInt()));
		}
		if (!ownHeight && w->minimumHeight() == maxH && maxH > 0 && maxH < QWIDGETSIZE_MAX)
		{
			if (!w->property("zoomBaseH").isValid()) w->setProperty("zoomBaseH", maxH);
			const int nh{ scaled(w->property("zoomBaseH").toInt()) };
			if (nh != maxH) w->setFixedHeight(nh);
		}
		if (auto* view{ qobject_cast<QTreeView*>(w) })
		{
			QHeaderView* h{ view->header() };
			const QVariantList base{ ZoomBaseColumns(view, h) };
			for (int i{ 0 }; i < h->count() && i < base.size(); i++)
				if (base[i].toInt() > 0 && !(h->stretchLastSection() && i == h->count() - 1)) h->resizeSection(i, scaled(base[i].toInt()));
		}
		else if (auto* table{ qobject_cast<QTableView*>(w) })
		{
			QHeaderView* h{ table->horizontalHeader() };
			const QVariantList base{ ZoomBaseColumns(table, h) };
			for (int i{ 0 }; i < h->count() && i < base.size(); i++)
				if (base[i].toInt() > 0 && (h->sectionResizeMode(i) == QHeaderView::Interactive || h->sectionResizeMode(i) == QHeaderView::Fixed))
					if (!(h->stretchLastSection() && i == h->count() - 1)) h->resizeSection(i, scaled(base[i].toInt()));
		}
	}

	inline void ApplyAppTheme(QApplication* app)
	{
		if (!app) return;
		const FontSettings fs{ ReadFontSettings() };
		app->setFont(MakeFont(fs));
		app->setStyleSheet(StyleSheet());
	}
}
