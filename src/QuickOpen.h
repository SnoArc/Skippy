#pragma once
#include <QKeySequence>
#include <QObject>
#include <functional>

// A shortcut that works everywhere in Windows while Skippy runs, and the way a second start reaches a Skippy that is
// hidden in the tray. Both arrive at one invisible Windows window. The settings: quickOpen, quickOpenKey, keepRunning.
class QuickOpen : public QObject
{
	Q_OBJECT
	friend struct DevWindowTest;   // developer hook --test-windows
public:
	explicit QuickOpen(QObject* parent = nullptr);
	~QuickOpen() override;

	std::function<void()> onPressed;
	std::function<bool()> onStartedAgain;   // true = the hidden window was shown, the second start is not needed

	bool Listen();      // as set by the user; false = another program has this shortcut
	void Pause();       // while the user chooses another one

	static bool On();
	static QKeySequence Key();
	static bool KeepRunning();
	static void Save(bool on, const QKeySequence& key, bool keepRunning);
	static QString KeyText(const QKeySequence& key) { return key.toString(QKeySequence::NativeText); }
	// One key with Ctrl or Alt; anything less would take a key away from every other program.
	static bool Usable(const QKeySequence& key);
	static bool Free(const QKeySequence& key);

	static bool Running();         // another Skippy of this user
	static bool ShowHidden();      // asks it to come out of the tray

private:
	void* m_window{};              // HWND
	bool m_listening{ false };
};
