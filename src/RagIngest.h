#pragma once
#include "DocReader.h"
#include "LinkPicker.h"
#include "LlmClient.h"

#include <QDialog>
#include <QJsonObject>
#include <QList>
#include <QPair>
#include <QProcess>
#include <QHash>
#include <QTemporaryDir>
#include <QUrl>

class QCheckBox;
class QComboBox;
class QLabel;
class QLineEdit;
class QListWidget;
class QPlainTextEdit;
class QPushButton;
class QRadioButton;
class QStackedWidget;
class Retriever;

// Dialog for importing or updating documents (URLs with optional sub-link crawl, PDF/Word/Excel/JSON/text files,
// or pasted text) into a RAG section, with optional AI Markdown formatting and retention verification.
class AddDocDialog : public QDialog
{
	Q_OBJECT
	friend struct DevWindowTest;   // developer hook --test-windows
public:
	AddDocDialog(Retriever* retriever, const QList<QPair<QString, QString>>& sections, const QString& sectionId,
		QWidget* parent = nullptr, const QJsonObject& updateDoc = {});

	QString SectionId() const;
	~AddDocDialog() override;
	bool AnySaved() const;   // the knowledge base may have changed, whatever button closed the window
	bool Saved() const;      // a document is saved for certain

public slots:
	void reject() override;

private:
	struct Item
	{
		QString source, kind;   // kind: url | file | text
		QString pasted;
		QString title, sourceType, md, rawSha, fileSha, pdfTemp;
		bool ocr{ false };
		int leftOut{ 0 };   // characters that are on every page of the site and were not taken
		QString status, error;
		bool ready{ false }, saved{ false };
		bool internal{ false };   // a page inside the own network, as the server saw it
	};

	void Start();
	void ExpandLinks();
	void NextLinks();
	void LinksDone();
	void ProcessNext();
	void ReadPage();
	QString RepeatsKey(const QString& url) const;
	static QString LeftOutNote(const Item& it);
	void OnExtracted(const QJsonObject& o);
	void CleanNext();
	void FinishItem(const QString& status);
	void ShowItem(int row);
	void StoreEdits();
	void RefreshRow(int row);
	void SaveNext();
	void SetBusy(bool busy, const QString& status = {});
	void FillCleanModels();
	void UpdateCleanControls();
	QString CleanProviderLabel() const;
	void UpdateSaveButton();
	void UpdateStartButton();
	void CleanupTempFiles();
	bool ConfirmDiscard(const QString& question);
	static bool IsInternalUrl(const QUrl& url);

	Retriever* m_retriever{};
	QJsonObject m_update;

	QComboBox* m_section{};
	QRadioButton* m_fromUrl{};
	QRadioButton* m_fromFile{};
	QRadioButton* m_fromText{};
	QStackedWidget* m_sourceStack{};
	QPlainTextEdit* m_urls{};
	QPushButton* m_browse{};
	QCheckBox* m_subLinks{};
	QComboBox* m_depth{};
	QCheckBox* m_dropRepeats{};
	QLabel* m_filesLabel{};
	QStringList m_files;
	QPlainTextEdit* m_paste{};
	QCheckBox* m_clean{};
	QComboBox* m_cleanProvider{};
	QComboBox* m_cleanModel{};
	QCheckBox* m_forceOcr{};
	QPushButton* m_start{};
	QListWidget* m_list{};
	QLineEdit* m_title{};
	QPlainTextEdit* m_preview{};
	QLabel* m_status{};
	QPushButton* m_save{};

	QProcess m_proc;
	QProcess m_linkProc;
	QProcess m_repeatProc;
	QTemporaryDir m_repeatDir;
	QHash<QString, QString> m_repeatFiles;   // web folder -> file with the blocks all its pages have
	DocReader m_ocr;
	LlmClient m_llm;
	QList<Item> m_items;
	QStringList m_linkQueue, m_linkStart, m_linkScopes, m_linkProblems;
	QList<LinkPicker::Link> m_links;
	bool m_linkLimited{ false };
	int m_linkOtherSites{ 0 }, m_linkNotPages{ 0 }, m_linkRobots{ 0 };
	int m_cur{ -1 };
	int m_shown{ -1 };
	QStringList m_pieces, m_cleaned;
	QList<bool> m_pieceRetried;
	int m_keptRaw{ 0 };
	int m_piece{ 0 };
	int m_llmId{ 6000000 };
	int m_opId{ 0 };
	QList<int> m_saveQueue;
	QStringList m_saveTempFiles;
	bool m_busy{ false };
	bool m_closeAfterSave{ false };
	bool m_internalAsked{ false };   // the user said that pages of the own network may go to the AI
};
