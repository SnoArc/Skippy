@echo off
rem Builds Skippy with the developer hooks (--test-chat etc.) into out\build\x64-devtools. Not for the installer.
call "%~dp0build-env.cmd" || exit /b 1
cd /d "%~dp0"
cmake --preset x64-devtools || exit /b 1
cmake --build out/build/x64-devtools || exit /b 1
echo Built: %~dp0out\build\x64-devtools\Skippy.exe
