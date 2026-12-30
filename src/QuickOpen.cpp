#include "QuickOpen.h"

#include <QCoreApplication>
#include <QSettings>

#include <string>

#include <windows.h>

namespace
{
	constexpr int HotkeyId{ 1 };
	constexpr UINT StartedAgain{ WM_APP + 1 };
	const wchar_t* const ClassName{ L"SkippyQuickOpen" };

	// Settings and test profiles are told apart by the title, so a test never reaches the user's Skippy.
	std::wstring Title() { return QCoreApplication::organizationName().toStdWString(); }

	bool ToWindows(const QKeySequence& key, UINT* mods, UINT* vk)
	{
		if (key.count() != 1) return false;
		const QKeyCombination c{ key[0] };
		*mods = MOD_NOREPEAT;
		if (c.keyboardModifiers() & Qt::ControlModifier) *mods |= MOD_CONTROL;
		if (c.keyboardModifiers() & Qt::AltModifier) *mods |= MOD_ALT;
		if (c.keyboardModifiers() & Qt::ShiftModifier) *mods |= MOD_SHIFT;
		if (c.keyboardModifiers() & Qt::MetaModifier) return false;   // Windows keeps the Windows key for itself
		if (!(*mods & (MOD_CONTROL | MOD_ALT))) return false;
		const int k{ c.key() };
		if (k >= Qt::Key_F1 && k <= Qt::Key_F24) *vk = VK_F1 + (k - Qt::Key_F1);
		else if (k == Qt::Key_Space) *vk = VK_SPACE;
		else if ((c.keyboardModifiers() & Qt::KeypadModifier) && k >= Qt::Key_0 && k <= Qt::Key_9) *vk = VK_NUMPAD0 + (k - Qt::Key_0);
		else if (k > 0x20 && k < 0x7f)
		{
			const bool letter{ k >= 'A' && k <= 'Z' };
			const SHORT s{ VkKeyScanW((wchar_t)(letter ? k + 32 : k)) };   // also "!" of Ctrl+Shift+1, by the user's keyboard
			if (s == -1) return false;
			*vk = LOBYTE(s);
			if (!letter && (HIBYTE(s) & 1)) *mods |= MOD_SHIFT;   // a sign that is only there with Shift
		}
		else return false;
		// These belong to Windows or to every program.
		const UINT m{ *mods & ~UINT(MOD_NOREPEAT) };
		if (m == MOD_ALT && (*vk == VK_F4 || *vk == VK_SPACE)) return false;
		if (m == MOD_CONTROL && (*vk == 'C' || *vk == 'V' || *vk == 'X' || *vk == 'Z' || *vk == 'A' || *vk == 'S')) return false;
		return true;
	}

	LRESULT CALLBACK WindowProc(HWND h, UINT msg, WPARAM w, LPARAM l)
	{
		auto* self{ reinterpret_cast<QuickOpen*>(GetWindowLongPtrW(h, GWLP_USERDATA)) };
		if (self && msg == WM_HOTKEY) { if (self->onPressed) self->onPressed(); return 0; }
		if (self && msg == StartedAgain) return self->onStartedAgain && self->onStartedAgain() ? 1 : 0;
		return DefWindowProcW(h, msg, w, l);
	}

	HWND NextOther(HWND after)
	{
		HWND h{ after };
		while ((h = FindWindowExW(HWND_MESSAGE, h, ClassName, Title().c_str())))
		{
			DWORD pid{ 0 };
			GetWindowThreadProcessId(h, &pid);
			if (pid != GetCurrentProcessId()) return h;
		}
		return nullptr;
	}
}

QuickOpen::QuickOpen(QObject* parent)
	: QObject(parent)
{
	WNDCLASSW c{};
	c.lpfnWndProc = WindowProc;
	c.hInstance = GetModuleHandleW(nullptr);
	c.lpszClassName = ClassName;
	RegisterClassW(&c);   // fails when it exists already, which is fine
	const HWND h{ CreateWindowExW(0, ClassName, Title().c_str(), 0, 0, 0, 0, 0, HWND_MESSAGE, nullptr, c.hInstance, nullptr) };
	if (h) SetWindowLongPtrW(h, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(this));
	m_window = h;
}

QuickOpen::~QuickOpen()
{
	Pause();
	if (!m_window) return;
	SetWindowLongPtrW((HWND)m_window, GWLP_USERDATA, 0);
	DestroyWindow((HWND)m_window);
}

bool QuickOpen::Listen()
{
	Pause();
	UINT mods{ 0 }, vk{ 0 };
	if (!On() || !ToWindows(Key(), &mods, &vk)) return true;   // nothing to listen for
	m_listening = m_window && RegisterHotKey((HWND)m_window, HotkeyId, mods, vk);
	return m_listening;
}

void QuickOpen::Pause()
{
	if (m_listening) UnregisterHotKey((HWND)m_window, HotkeyId);
	m_listening = false;
}

bool QuickOpen::On() { return QSettings().value("quickOpen", true).toBool(); }

QKeySequence QuickOpen::Key()
{
	const QKeySequence saved{ QSettings().value("quickOpenKey").toString(), QKeySequence::PortableText };
	return Usable(saved) ? saved : QKeySequence(Qt::CTRL | Qt::ALT | Qt::Key_K);
}

bool QuickOpen::KeepRunning() { return QSettings().value("keepRunning", false).toBool(); }

void QuickOpen::Save(bool on, const QKeySequence& key, bool keepRunning)
{
	QSettings s;
	s.setValue("quickOpen", on);
	if (Usable(key)) s.setValue("quickOpenKey", key.toString(QKeySequence::PortableText));
	s.setValue("keepRunning", keepRunning);
}

bool QuickOpen::Usable(const QKeySequence& key)
{
	UINT mods{ 0 }, vk{ 0 };
	return ToWindows(key, &mods, &vk);
}

bool QuickOpen::Free(const QKeySequence& key)
{
	UINT mods{ 0 }, vk{ 0 };
	if (!ToWindows(key, &mods, &vk) || !RegisterHotKey(nullptr, HotkeyId, mods, vk)) return false;
	UnregisterHotKey(nullptr, HotkeyId);
	return true;
}

bool QuickOpen::Running() { return NextOther(nullptr) != nullptr; }

bool QuickOpen::ShowHidden()
{
	for (HWND h{ NextOther(nullptr) }; h; h = NextOther(h))
	{
		DWORD pid{ 0 };
		GetWindowThreadProcessId(h, &pid);
		AllowSetForegroundWindow(pid);   // this start came from the user, so the other one may come to the front
		DWORD_PTR shown{ 0 };
		if (SendMessageTimeoutW(h, StartedAgain, 0, 0, SMTO_ABORTIFHUNG, 3000, &shown) && shown == 1) return true;
	}
	return false;
}
