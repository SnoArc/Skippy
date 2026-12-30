@echo off
rem Used by build.cmd and build-dev.cmd: finds Visual Studio and Qt.
set "PATH=%PATH%;%ProgramFiles(x86)%\Microsoft Visual Studio\Installer"
set "SKIPPY_VS="
for /f "usebackq delims=" %%v in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "SKIPPY_VS=%%v"
if not defined SKIPPY_VS (
  echo Visual Studio with "Desktop development with C++" was not found.
  exit /b 1
)
call "%SKIPPY_VS%\Common7\Tools\VsDevCmd.bat" -arch=x64 -host_arch=x64 >nul || exit /b 1
rem Qt 6: the folder in SKIPPY_QT, else ..\build-tools\qt. (vcpkg keeps its Qt6 folder in share, the Qt installer in lib\cmake.)
if not defined SKIPPY_QT set "SKIPPY_QT=%~dp0..\build-tools\qt"
if not exist "%SKIPPY_QT%\lib\cmake\Qt6\Qt6Config.cmake" if not exist "%SKIPPY_QT%\share\Qt6\Qt6Config.cmake" (
  echo Qt 6 was not found in "%SKIPPY_QT%". Set SKIPPY_QT to the folder of Qt, for example C:\Qt\6.8.2\msvc2022_64.
  exit /b 1
)
set "SKIPPY_QT=%SKIPPY_QT:\=/%"
exit /b 0
