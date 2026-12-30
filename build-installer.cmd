@echo off
rem Builds Skippy (release), its servers, stages the files and fills out\Skippy-<version> (setup program and guides).
cd /d "%~dp0"
call "%~dp0build.cmd" || exit /b 1
dotnet build local_mcp\LocalFiles.Mcp -c Release -p:Platform=x64 || exit /b 1
dotnet build local_mcp\LocalFiles.Startup -c Release -p:Platform=x64 || exit /b 1
dotnet build local_mcp\RagServer -c Release || exit /b 1
powershell -NoProfile -ExecutionPolicy Bypass -File installer\stage.ps1 || exit /b 1
rem Code signing (optional): set SKIPPY_SIGN_THUMBPRINT to the SHA-1 thumbprint of your code-signing certificate.
if defined SKIPPY_SIGN_THUMBPRINT (
  for /f "delims=" %%s in ('dir /b /s /on "%ProgramFiles(x86)%\Windows Kits\10\bin\signtool.exe" ^| findstr /i "\\x64\\"') do set "SIGNTOOL=%%s"
)
if defined SKIPPY_SIGN_THUMBPRINT if not defined SIGNTOOL (
  echo signtool.exe not found: install the Windows SDK.
  exit /b 1
)
if defined SKIPPY_SIGN_THUMBPRINT (
  "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe" /DSign "/Sskippy=$q%SIGNTOOL%$q sign /sha1 %SKIPPY_SIGN_THUMBPRINT% /fd sha256 /tr http://timestamp.digicert.com /td sha256 $f" installer\Skippy.iss || exit /b 1
) else (
  "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe" installer\Skippy.iss || exit /b 1
)
powershell -NoProfile -ExecutionPolicy Bypass -File installer\make-guide.ps1 || exit /b 1
for /d %%d in (out\Skippy-*) do echo Setup program: %~dp0%%d
