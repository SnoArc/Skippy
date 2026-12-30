#pragma once
#if !defined(NDEBUG) || defined(SKIPPY_DEV_TOOLS)
#include <QString>

class ChatWindow;

// Developer hook (--test-windows), see DevWindowTest.cpp. Returns the number of failed checks.
int RunWindowTests(ChatWindow& w, const QString& outPath, const QString& work, const QString& what);
#endif
