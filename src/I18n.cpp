#include "I18n.h"

#include <QHash>
#include <QSettings>

namespace
{
	struct Entry { const char* jp; const char* en; };
	const Entry kEnglish[]{
#include "i18n_en.inc"
		{ nullptr, nullptr }
	};

	const QHash<QString, QString>& Table()
	{
		static const QHash<QString, QString> table{ []
			{
				QHash<QString, QString> t;
				for (const Entry* e{ kEnglish }; e->jp; ++e) t.insert(QString::fromUtf8(e->jp), QString::fromUtf8(e->en));
				return t;
			}() };
		return table;
	}
}

namespace I18n
{
	bool English()
	{
		static const bool en{ QSettings().value("uiLanguage").toString() == "en" };
		return en;
	}

	QString T(const char* jp)
	{
		const QString src{ QString::fromUtf8(jp) };
		if (!English()) return src;
		return Table().value(src, src);
	}
}
