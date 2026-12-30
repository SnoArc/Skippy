#pragma once
#if !defined(NDEBUG) || defined(SKIPPY_DEV_TOOLS)
#include <QString>

class ChatWindow;

// Developer hook (--test-replay), see DevReplayTest.cpp.
namespace DevReplay
{
	bool Arm(const QString& scenarioPath);   // before the ChatWindow is created: no server, no AI program is started
	void Run(ChatWindow& w, const QString& outPath);
}
#endif
