@echo off
rem Builds Skippy (Release) from a plain command prompt.
call "%~dp0build-env.cmd" || exit /b 1
cd /d "%~dp0"
cmake --preset x64-release || exit /b 1
cmake --build out/build/x64-release || exit /b 1
echo Built: %~dp0out\build\x64-release\Skippy.exe
