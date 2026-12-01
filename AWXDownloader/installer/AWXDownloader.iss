; Installer for AWX Downloader, built with Inno Setup (https://jrsoftware.org/isinfo.php).
; Build it with ..\build-installer.ps1, which publishes the app first and passes in the version.
;
; It installs for the current Windows user only, so it never asks for an administrator password.

#ifndef AppVersion
  #define AppVersion "1.1.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\installer-staging"
#endif

#define AppName "AWX Downloader"
#define AppPublisher "Analytica Works"
#define AppExe "AWXDownloader.exe"

[Setup]
; Keep this AppId for every future version: it is how Windows knows an upgrade from a new install.
AppId={{6F0A3E52-7C1B-4E0E-9D5A-2B7A1C4E8F31}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=..\dist
OutputBaseFilename=AWXDownloader-Setup-{#AppVersion}
SetupIconFile=..\src\AWXDownloader.App\app.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "browsers"; Description: "Connect Chrome and Edge to {#AppName}"; GroupDescription: "Browser integration:"
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"; Flags: unchecked
Name: "startup"; Description: "Start {#AppName} when I sign in to Windows"; GroupDescription: "Start-up:"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; Same value the app's own "start with Windows" setting writes, so either can turn it off.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#AppName}"; ValueData: """{app}\{#AppExe}"" --tray"; Tasks: startup; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#AppExe}"; Parameters: "--register-browsers"; Tasks: browsers; Flags: runhidden
Filename: "{app}\{#AppExe}"; Description: "Start {#AppName}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Removes the browser connection, but only if it points at this copy.
Filename: "{app}\{#AppExe}"; Parameters: "--unregister-browsers"; Flags: runhidden; RunOnceId: "UnregisterBrowsers"

[UninstallDelete]
; The browser connection file is written by the app after installation, so Setup does not know about it.
Type: files; Name: "{app}\com.analyticaworks.awxdownloader.json"

[Code]
// Whether a program file is in use. Windows will not let a running program be opened for writing.
function IsInUse(const FileName: String): Boolean;
var
  Stream: TFileStream;
begin
  Result := False;
  if not FileExists(FileName) then Exit;
  try
    Stream := TFileStream.Create(FileName, fmOpenReadWrite or fmShareExclusive);
    Stream.Free;
  except
    Result := True;
  end;
end;

// If the copy installed in this folder is running, asks it to exit and waits for it to let go
// of its files. Another copy of the app running from a different folder is never touched: the
// app only obeys an exit request that comes from its own folder.
// Returns False if this copy is still running after ten seconds.
function CloseInstalledCopy(const Exe: String): Boolean;
var
  ResultCode, Attempt: Integer;
begin
  if IsInUse(Exe) then
  begin
    Exec(Exe, '--exit', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Attempt := 0;
    while IsInUse(Exe) and (Attempt < 40) do
    begin
      Sleep(250);
      Attempt := Attempt + 1;
    end;
  end;
  Result := not IsInUse(Exe);
end;

// Upgrading: the files cannot be replaced while the app is running (it may be in the notification area).
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if not CloseInstalledCopy(ExpandConstant('{app}\{#AppExe}')) then
    Result := '{#AppName} is still running. Right-click its icon near the clock, choose Exit, then run Setup again.';
end;

function InitializeUninstall(): Boolean;
begin
  Result := True;
  if not CloseInstalledCopy(ExpandConstant('{app}\{#AppExe}')) then
  begin
    MsgBox('{#AppName} is still running. Right-click its icon near the clock, choose Exit, then uninstall again.', mbError, MB_OK);
    Result := False;
  end;
end;
