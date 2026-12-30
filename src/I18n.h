#pragma once
#include <QString>

// U14: UI language. Japanese is the source text; English comes from the table in i18n_en.inc.
// The language is read once at startup (Settings → 言語 / Language takes effect after a restart).
// Folder paths and organization-profile names are never translated.
namespace I18n
{
	bool English();
	// English text when English is on (falls back to the Japanese source when a string has no entry).
	QString T(const char* jp);
	// Text for a button or menu entry: Qt reads a single "&" there as a shortcut mark and hides it.
	inline QString Label(QString text) { return text.replace('&', "&&"); }
	inline const char* Pick(const char* jp, const char* en) { return English() ? en : jp; }
}
