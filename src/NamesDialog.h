#pragma once
#include <QDialog>
#include <QHash>
#include <QJsonArray>
#include <QStringList>

class PreviewPanel;
class QLabel;
class QLineEdit;
class QPushButton;
class QTableWidget;
class QThread;

// "/names": old and new names of a few files side by side. The names come from the AI, which gets the beginning of each file
// after "Suggest names" was pressed; they can be changed here. "Make the plan" renames nothing by itself.
class NamesDialog : public QDialog
{
	Q_OBJECT
	friend struct DevWindowTest;   // developer hook --test-windows
public:
	// ai: "Claude · Sonnet"; local: it runs on this PC; notAllowed: why file contents may not be sent, empty = they may
	NamesDialog(const QStringList& paths, const QString& ai, bool local, const QString& notAllowed, QWidget* parent = nullptr);
	~NamesDialog() override;

	int Run() const { return m_run; }   // every "Suggest names" has its own number, so a late answer is not taken for a new one
	void SetTexts(int run, const QJsonObject& payload);   // read_for_names
	void SetAnswer(const QString& answer);
	void SetProblem(const QString& text);
	QList<QPair<QString, QString>> Renames() const;   // path, new name

	static constexpr int MaxFiles{ 100 };

signals:
	// recognized: path and text of pictures, which the server checks as it checks the text of files
	void readRequested(int run, const QStringList& paths, const QJsonArray& recognized);
	void askRequested(int run, const QString& system, const QString& question);
	void stopRequested(int run);

protected:
	void done(int result) override;

private:
	enum Col { ColTick, ColOld, ColNew, ColNote, ColCount };
	struct Row { QString path, text, note; };

	void Suggest();
	void Stop();
	void Next();         // reads, recognizes and asks, one step after the other
	void Recognize(int row);
	void Finish(const QString& status);
	void SetNew(int row, const QString& name);
	void SetNote(int row, const QString& note);
	void UpdateButtons();

	QList<Row> m_rows;
	QList<int> m_toRead, m_toRecognize, m_toCheck, m_toAsk;
	QList<int> m_reading, m_asked;   // what the server and the AI were given
	int m_run{ 0 };
	bool m_busy{ false };
	bool m_waitsForThread{ false };   // for the recognition of a run that was stopped
	bool m_filling{ false };
	bool m_local{ false };
	bool m_allowed{ true };
	QThread* m_thread{};
	QTableWidget* m_table{};
	QLineEdit* m_wishes{};
	QLabel* m_status{};
	QPushButton* m_suggest{};
	QPushButton* m_plan{};
	PreviewPanel* m_preview{};
};
