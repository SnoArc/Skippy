cmake_minimum_required(VERSION 3.20)
project(Skippy LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_AUTOMOC ON)

find_package(Qt6 REQUIRED COMPONENTS Core Gui Widgets)

add_executable(Skippy WIN32
    src/main.cpp
    src/ChatWindow.cpp
    src/ChatWindowUi.cpp
    src/ChatWindowLoop.cpp
    src/ChatWindowPlans.cpp
    src/ChatWindowSorting.cpp
    src/ChatWindowRag.cpp
    src/ChatWindowCommands.cpp
    src/CommandsDialog.cpp
    src/MemoryDialog.cpp
    src/QuickOpen.cpp
    src/ChatWindowTray.cpp
    src/ChatWindowProjects.cpp
    src/ChatWindowAlerts.cpp
    src/ChatWindowNames.cpp
    src/ChatWindowPhotos.cpp
    src/PhotosDialog.cpp
    src/NamesDialog.cpp
    src/NewFiles.cpp
    src/Projects.cpp
    src/ProjectDialog.cpp
    src/DocMerge.cpp
    src/ChatWindowDev.cpp
    src/ResultTables.cpp
    src/ToolCalls.cpp
    src/ToolArgs.cpp
    src/ChatText.cpp
    src/ChatHistory.cpp
    src/PlanText.cpp
    src/Bubble.cpp
    src/ChatStore.cpp
    src/ChatExport.cpp
    src/ChatExportPdf.cpp
    src/LlmClient.cpp
    src/NasMcpClient.cpp
    src/Retriever.cpp
    src/SettingsDialog.cpp
    src/HistoryDialog.cpp
    src/SortingDialog.cpp
    src/I18n.cpp
    src/DocReader.cpp
    src/FilePreview.cpp
    src/PreviewPanel.cpp
    src/ImagePdf.cpp
    src/RagPanel.cpp
    src/RagIngest.cpp
    src/LinkPicker.cpp
    src/AiSetup.cpp
    src/SetupDialog.cpp
    src/DevWindowTest.cpp
    src/DevReplayTest.cpp
)
target_include_directories(Skippy PRIVATE src)
target_compile_options(Skippy PRIVATE /utf-8)
target_compile_definitions(Skippy PRIVATE NOMINMAX UNICODE _UNICODE)

# Developer-only CLI hooks (--test-chat, --dump-ui). Always on in Debug; off in Release builds shipped to
# the installed app unless configured with -DSKIPPY_DEV_TOOLS=ON.
option(SKIPPY_DEV_TOOLS "Enable developer CLI hooks (--test-chat, --dump-ui) in Release builds" OFF)
if(SKIPPY_DEV_TOOLS)
    target_compile_definitions(Skippy PRIVATE SKIPPY_DEV_TOOLS)
endif()
target_link_libraries(Skippy PRIVATE Qt6::Core Qt6::Gui Qt6::Widgets Dwmapi Shell32 Ole32 Ws2_32 Windowscodecs windowsapp shcore)

# Fix list 1.1 / 1.2: checks the content-blind filter against real tool results (ContentBlindTest <folder>).
add_executable(ContentBlindTest tests/ContentBlindTest.cpp)
target_include_directories(ContentBlindTest PRIVATE src)
target_compile_options(ContentBlindTest PRIVATE /utf-8)
target_link_libraries(ContentBlindTest PRIVATE Qt6::Core)

# 墨消し: the preview hides the same text as the search server (RagMaskTest <cases.json>).
add_executable(RagMaskTest tests/RagMaskTest.cpp)
target_include_directories(RagMaskTest PRIVATE src)
target_compile_options(RagMaskTest PRIVATE /utf-8)
target_link_libraries(RagMaskTest PRIVATE Qt6::Core)

# what a plan leaves out of a listed folder (PlanSummaryTest, no arguments).
add_executable(PlanSummaryTest tests/PlanSummaryTest.cpp)
target_include_directories(PlanSummaryTest PRIVATE src)
target_compile_options(PlanSummaryTest PRIVATE /utf-8)
target_link_libraries(PlanSummaryTest PRIVATE Qt6::Core)

# repair of tool calls that only lack closing brackets (ToolJsonTest, no arguments).
add_executable(ToolJsonTest tests/ToolJsonTest.cpp)
target_include_directories(ToolJsonTest PRIVATE src)
target_compile_options(ToolJsonTest PRIVATE /utf-8)
target_link_libraries(ToolJsonTest PRIVATE Qt6::Core)

# Model lists of the AIs: reading, newest of a family, efforts (ModelCatalogTest, no arguments).
add_executable(ModelCatalogTest tests/ModelCatalogTest.cpp)
target_include_directories(ModelCatalogTest PRIVATE src)
target_compile_options(ModelCatalogTest PRIVATE /utf-8)
target_link_libraries(ModelCatalogTest PRIVATE Qt6::Core)

# Per-tool compaction, fair batch budgets, and ContentBlind compatibility (ToolResultCompactTest).
add_executable(ToolResultCompactTest tests/ToolResultCompactTest.cpp)
target_include_directories(ToolResultCompactTest PRIVATE src)
target_compile_options(ToolResultCompactTest PRIVATE /utf-8)
target_link_libraries(ToolResultCompactTest PRIVATE Qt6::Core)

# Checklist C6: row numbers, tool calls, what the AI is told of earlier turns, plan answers (ChatLogicTest, no arguments).
add_executable(ChatLogicTest tests/ChatLogicTest.cpp src/ResultTables.cpp src/ToolCalls.cpp src/ToolArgs.cpp
    src/ChatHistory.cpp src/ChatText.cpp src/PlanText.cpp src/DocMerge.cpp src/I18n.cpp)
target_include_directories(ChatLogicTest PRIVATE src)
target_compile_options(ChatLogicTest PRIVATE /utf-8)
target_link_libraries(ChatLogicTest PRIVATE Qt6::Core)

# Checklist C2: everything a tool needs is there (ToolTableTest <repository folder>).
add_executable(ToolTableTest tests/ToolTableTest.cpp)
target_include_directories(ToolTableTest PRIVATE src)
target_compile_options(ToolTableTest PRIVATE /utf-8)
target_link_libraries(ToolTableTest PRIVATE Qt6::Core)

# Checklist C4 / D2: a chat that cannot be read is not an empty chat; search, rename, export (ChatStoreTest, no arguments).
add_executable(NewFilesTest tests/NewFilesTest.cpp src/NewFiles.cpp src/I18n.cpp)
target_include_directories(NewFilesTest PRIVATE src)
target_compile_options(NewFilesTest PRIVATE /utf-8)
target_compile_definitions(NewFilesTest PRIVATE NOMINMAX UNICODE _UNICODE)
target_link_libraries(NewFilesTest PRIVATE Qt6::Core)
add_executable(FileNamesTest tests/FileNamesTest.cpp src/I18n.cpp)
target_include_directories(FileNamesTest PRIVATE src)
target_compile_options(FileNamesTest PRIVATE /utf-8)
target_link_libraries(FileNamesTest PRIVATE Qt6::Core)
add_executable(ChatStoreTest tests/ChatStoreTest.cpp src/ChatStore.cpp src/ChatExport.cpp src/PlanText.cpp src/Projects.cpp src/I18n.cpp)
target_include_directories(ChatStoreTest PRIVATE src)
target_compile_options(ChatStoreTest PRIVATE /utf-8)
target_link_libraries(ChatStoreTest PRIVATE Qt6::Core)

# All of them: ctest --test-dir out/build/x64-devtools --output-on-failure.
enable_testing()
set(FIXTURES "${CMAKE_SOURCE_DIR}/tests/fixtures")
add_test(NAME ContentBlind COMMAND ContentBlindTest "${FIXTURES}/contentblind")
add_test(NAME ToolResultCompact COMMAND ToolResultCompactTest "${FIXTURES}/contentblind")
add_test(NAME RagMask COMMAND RagMaskTest "${FIXTURES}/ragmask/cases.json")
add_test(NAME PlanSummary COMMAND PlanSummaryTest)
add_test(NAME ToolJson COMMAND ToolJsonTest)
add_test(NAME ModelCatalog COMMAND ModelCatalogTest)
add_test(NAME ChatLogic COMMAND ChatLogicTest)
add_test(NAME ToolTable COMMAND ToolTableTest "${CMAKE_SOURCE_DIR}")
add_test(NAME ChatStore COMMAND ChatStoreTest)
add_test(NAME NewFiles COMMAND NewFilesTest)
add_test(NAME FileNames COMMAND FileNamesTest)

# Copy Qt runtime DLLs and plugins next to the exe when using an external vcpkg install
if(NOT DEFINED VCPKG_TOOLCHAIN AND DEFINED VCPKG_INSTALLED_DIR)
    file(GLOB QT_RUNTIME_DLLS "${VCPKG_INSTALLED_DIR}/${VCPKG_TARGET_TRIPLET}/bin/*.dll")
    add_custom_command(TARGET Skippy POST_BUILD
        COMMAND ${CMAKE_COMMAND} -E copy_if_different ${QT_RUNTIME_DLLS} "$<TARGET_FILE_DIR:Skippy>")
endif()

if(DEFINED VCPKG_INSTALLED_DIR)
    set(QT_PLUGINS "${VCPKG_INSTALLED_DIR}/${VCPKG_TARGET_TRIPLET}$<$<CONFIG:Debug>:/debug>/Qt6/plugins")
    foreach(dir platforms styles)
        add_custom_command(TARGET Skippy POST_BUILD
            COMMAND ${CMAKE_COMMAND} -E copy_directory "${QT_PLUGINS}/${dir}" "$<TARGET_FILE_DIR:Skippy>/${dir}")
    endforeach()
endif()

# A Qt folder of its own (CMAKE_PREFIX_PATH, no vcpkg): Qt's own tool puts the DLLs and plugins next to the exe.
if(NOT DEFINED VCPKG_TOOLCHAIN AND NOT DEFINED VCPKG_INSTALLED_DIR)
    find_program(WINDEPLOYQT NAMES windeployqt windeployqt6 PATHS "${Qt6_DIR}/../../../bin" "${Qt6_DIR}/../../tools/Qt6/bin" NO_DEFAULT_PATH)
    if(WINDEPLOYQT)
        add_custom_command(TARGET Skippy POST_BUILD
            COMMAND "${WINDEPLOYQT}" --verbose 0 --no-translations --no-compiler-runtime "$<TARGET_FILE:Skippy>")
        if(SKIPPY_DEV_TOOLS)   # the recorded chats run without a window (QT_QPA_PLATFORM=offscreen)
            add_custom_command(TARGET Skippy POST_BUILD
                COMMAND ${CMAKE_COMMAND} -E copy_if_different "${Qt6_DIR}/../../../plugins/platforms/qoffscreen.dll"
                    "$<TARGET_FILE_DIR:Skippy>/platforms")
        endif()
    else()
        message(WARNING "windeployqt not found: Skippy.exe will not start without Qt on PATH")
    endif()
endif()
