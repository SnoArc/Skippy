# Skippy

**English** | [日本語](README.ja.md)

**Skippy is a privacy-first AI chat assistant and file manager for Windows.** You chat with it to find and tidy the files on your PC, and to ask questions about your own documents. By default, the contents of the files it finds are not sent to a cloud AI. It works with Claude, Google Gemini, or an AI that runs entirely on your own computer.

For example, you can type:

- "Find the PDFs I made this year and sort them into folders by month"
- "Check Downloads for duplicates"
- "What does the contract I attached say about cancelling?"

**Nothing on your PC changes until you press Execute.** Skippy shows a plan first, with every file it would move, copy or rename. You can undo moves, copies and renames afterwards, and deleted files go to the Recycle Bin.

## Privacy
- **By default, the contents of files Skippy finds are not sent to a cloud AI.** It gets only details such as names, folders, dates and sizes. The 🔒 mark beside the message box shows and changes this.
- **Some features do send text to the AI you chose:** attachments, project files, knowledge base questions and name suggestions.
- **Private folders:** files in the folders you mark as private are never sent to the AI, and AI plans never move or rename them.
- **Local AI:** with llama.cpp, your chats are processed on your own PC.

## What it can do

### Files
- **Search** by name, date, type or the text inside files such as PDF, Word and Excel.
- **Tidy up:** sort loose files into folders, find duplicates, list old installers and empty folders, and see what takes up space.
- **Name files by their content:** get a clear name for a file like `scan_0043.pdf`.
- **Photos:** sort them by the year and month they were taken, and find near-identical shots.
- **New file alerts:** hear about new files on your Desktop or in Downloads, and get a plan to sort them with one click.
- **Preview** photos, PDFs and documents beside the results.

Skippy only works with files on this PC, not with network folders.

### Chat
- **Attach files:** PDF, Excel, Word, pictures and text.
- **Projects:** keep related chats together, with shared instructions and files.
- **Memory:** tell Skippy something once, such as "I prefer short answers", and every chat knows it.
- **Quick open:** press Ctrl+Alt+K in any app.
- **History:** search and rename your chats, or save them as PDF or text.

### Your own documents
Collect web pages, PDFs, Word and Excel files in a knowledge base and ask questions about them. You can black out private parts, check for updated versions, and back everything up.

## Commands
Type `/` in the message box to see them all. `/help` lets you make your own.

| Command | What it does |
|---|---|
| `/find invoice 2026` | Finds files without using AI |
| `/dupes` | Finds files with the same content |
| `/clean` | Lists old installers, temporary files and empty folders |
| `/space` | Shows what takes up space |
| `/sort`, `/tidy` | Makes a plan to sort files, with subfolders or only the loose ones |
| `/names` | Suggests names based on what is inside the files |
| `/photos`, `/similar` | Sorts photos by date, or finds similar ones |
| `/undo` | Opens recent file operations so you can undo them |
| `/ask` | Asks your knowledge base |
| `/remember`, `/memory` | Remembers something, or shows what is remembered |
| `/project`, `/new`, `/model` | Starts a chat in a project, starts a new chat, or switches the AI |

## Getting started
There is no ready-made download yet, so you build Skippy yourself.

You need:
- 64-bit Windows 10 (1809 or later) or Windows 11
- Visual Studio with "Desktop development with C++"
- Qt 6 (MSVC 64-bit)
- the .NET SDK

Tell the build where Qt is, then build the app and its helper programs:

```bat
set SKIPPY_QT=C:\Qt\6.8.2\msvc2022_64
build.cmd
dotnet build local_mcp\LocalFiles.Mcp -c Release -p:Platform=x64
dotnet build local_mcp\LocalFiles.Startup -c Release -p:Platform=x64
dotnet build local_mcp\RagServer -c Release
```

The app is then at `out\build\x64-release\Skippy.exe`. Without `SKIPPY_QT`, the build looks for Qt in `..\build-tools\qt`. Install the AI you want from Skippy's Settings.

Two parts are not in this repository:
- **Knowledge base search** needs the ONNX models `multilingual-e5-small` and `japanese-reranker-xsmall-v2` in `backend\models`.
- **Reading PDFs and pictures in the app** needs a separate program, `DrawingOcr.exe`. You choose it in Settings.

`build-installer.cmd` makes a setup program. It needs both of these parts and Inno Setup 6.

The app itself is in English or Japanese, which you can change in Settings.

## For developers
Skippy is a Qt 6 Widgets app in C++20, with C# servers (.NET Framework 4.7.2) that search files and documents.

| Folder | Contents |
|---|---|
| `src` | The app |
| `local_mcp\LocalFiles.Mcp` | File search, plans and undo |
| `local_mcp\LocalFiles.Startup` | Updates the file index when you sign in to Windows |
| `local_mcp\RagServer` | Knowledge base |
| `installer` | Setup program and its guides |
| `tests` | App tests and recorded chats |

Run the tests:

```bat
build-dev.cmd
ctest --test-dir out\build\x64-devtools --output-on-failure
python tests\run_replay.py out\build\x64-devtools\Skippy.exe
dotnet test local_mcp\LocalFiles.Mcp.Tests -c Release
```

`run_replay.py` plays back recorded chats and uses no AI.

## License
[MIT](LICENSE). Qt and the other libraries, AI tools and models Skippy uses have their own licenses.
