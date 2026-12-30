; Skippy installer (Inno Setup 6). Build with build-installer.cmd, which stages the files first.
; Installs for all users into Program Files (administrator). The AI CLIs (Claude, Antigravity) and the local
; LLM are NOT included: each user installs only the ones they want from Settings.
#define AppName "Skippy"
#define AppDisplayName "Skippy"
#define AppVersion "1.1.0"
#define Stage "..\out\installer\stage"
#define VcRedist "..\out\installer\vc_redist.x64.exe"

[Setup]
AppId={{DE32DA53-175E-4475-A2DA-DA71BE37217A}
AppName={#AppDisplayName}
AppVersion={#AppVersion}
AppPublisher=Skippy
DefaultDirName={commonpf64}\{#AppName}
DefaultGroupName=Skippy
UninstallDisplayName={#AppDisplayName}
UninstallDisplayIcon={app}\Skippy.exe
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Goes there: the setup program and the guides (make-guide.ps1).
OutputDir=..\out\Skippy-{#AppVersion}
OutputBaseFilename=Skippy-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
DisableProgramGroupPage=yes
; As few questions as possible: no folder page, no tasks page, and the language follows Windows.
DisableDirPage=yes
ShowLanguageDialog=auto
CloseApplications=yes
; Windows 10 1809 or later: has .NET Framework 4.7.2 and curl.exe, which Skippy uses.
MinVersion=10.0.17763
; Optional code signing: build-installer.cmd passes /DSign when SKIPPY_SIGN_THUMBPRINT is set.
#ifdef Sign
SignTool=skippy
SignedUninstaller=yes
#endif

[Languages]
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "{#VcRedist}"; Flags: dontcopy
#ifdef Sign
Source: "{#Stage}\Skippy.exe"; DestDir: "{app}"; Flags: ignoreversion signonce
Source: "{#Stage}\local_mcp\LocalFiles.*.exe"; DestDir: "{app}\local_mcp"; Flags: ignoreversion signonce
Source: "{#Stage}\rag\RagServer.exe"; DestDir: "{app}\rag"; Flags: ignoreversion signonce
Source: "{#Stage}\DrawingOcr\DrawingOcr.exe"; DestDir: "{app}\DrawingOcr"; Flags: ignoreversion signonce
Source: "{#Stage}\*"; DestDir: "{app}"; Excludes: "\Skippy.exe,\local_mcp\LocalFiles.*.exe,\rag\RagServer.exe,\DrawingOcr\DrawingOcr.exe"; Flags: recursesubdirs createallsubdirs ignoreversion
#else
Source: "{#Stage}\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion
#endif

[Icons]
Name: "{autoprograms}\{#AppDisplayName}"; Filename: "{app}\Skippy.exe"
Name: "{autodesktop}\{#AppDisplayName}"; Filename: "{app}\Skippy.exe"

[Run]
Filename: "{app}\Skippy.exe"; Description: "{cm:LaunchProgram,{#AppDisplayName}}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallRun]
; The optional "update the index at logon" task must not stay behind.
Filename: "{app}\local_mcp\LocalFiles.Startup.exe"; Parameters: "--unregister-startup"; Flags: runhidden; RunOnceId: "UnregisterStartup"

[CustomMessages]
japanese.VcStatus=Microsoft Visual C++ ランタイムを準備しています...
english.VcStatus=Preparing the Microsoft Visual C++ runtime...
japanese.VcFailed=Microsoft Visual C++ ランタイムをインストールできませんでした（コード %1）。PC を再起動してから、もう一度インストールしてください。
english.VcFailed=The Microsoft Visual C++ runtime could not be installed (code %1). Restart the PC, then run this setup again.

[Code]
var
  RestartForRuntime: Boolean;

// Skippy, RagServer, DrawingOcr and llama-server do not start without the Visual C++ runtime. Install the bundled one
// when the PC has none or an older one.
function VcRuntimeNeeded: Boolean;
var
  Installed, Major, Minor, Bld: Cardinal;
  Key: String;
  Have, Bundled: Int64;
begin
  Key := 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64';
  Result := True;
  if not RegQueryDWordValue(HKLM64, Key, 'Installed', Installed) or (Installed <> 1) then Exit;
  if not RegQueryDWordValue(HKLM64, Key, 'Major', Major) then Exit;
  if not RegQueryDWordValue(HKLM64, Key, 'Minor', Minor) then Exit;
  if not RegQueryDWordValue(HKLM64, Key, 'Bld', Bld) then Exit;
  Have := PackVersionComponents(Major, Minor, Bld, 0);
  if not GetPackedVersion(ExpandConstant('{tmp}\vc_redist.x64.exe'), Bundled) then Exit;
  // The registry has no revision number: compare major.minor.build only.
  Result := (Have shr 16) < (Bundled shr 16);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  Result := '';
  ExtractTemporaryFile('vc_redist.x64.exe');
  if not VcRuntimeNeeded then
  begin
    Log('Visual C++ runtime: already installed');
    Exit;
  end;
  WizardForm.PreparingLabel.Caption := CustomMessage('VcStatus');
  WizardForm.PreparingLabel.Visible := True;
  if not Exec(ExpandConstant('{tmp}\vc_redist.x64.exe'), '/install /quiet /norestart', '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Code := -1;
  Log('Visual C++ runtime: installer exit code ' + IntToStr(Code));
  // 1638: a newer one is already there. 3010: installed, but a restart is needed. On any other code, look again: an older
  // runtime that is still there does not count, Skippy may not start with it.
  RestartForRuntime := Code = 3010;
  if (Code <> 0) and (Code <> 1638) and (Code <> 3010) and VcRuntimeNeeded then
    Result := FmtMessage(CustomMessage('VcFailed'), [IntToStr(Code)]);
end;

// Asks for the restart on the last page. (The NeedsRestart of PrepareToInstall only counts when the setup stops there.)
function NeedRestart: Boolean;
begin
  Result := RestartForRuntime;
end;

// Settings, chat history, indexes and downloaded models stay in each user's own folders and are kept on uninstall.
