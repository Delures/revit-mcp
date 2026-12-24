; Inno Setup Script for RevitMCP and forks (e.g. BimCore)
; Can be parametrized via ISCC command line:
; iscc /DMcpName=BimCore /DMcpTitle="BimCore MCP" /DAppVersion=4.0.1 installer\RevitMCP.iss

#ifndef McpName
  #define McpName "RevitMCP"
#endif

#ifndef McpTitle
  #define McpTitle "DraftCode Revit MCP"
#endif

#ifndef AppVersion
  #define AppVersion "4.0.3"
#endif

#ifndef AppPublisher
  #define AppPublisher "DraftCode"
#endif

#ifndef AddInGuid
  #define AddInGuid "{D4A8E24E-721D-40EF-8A35-1317A3EE3691}"
#endif

#ifndef DistDir
  #define DistDir "..\dist"
#endif

[Setup]
AppId={{D4A8E24E-721D-40EF-8A35-1317A3EE3691}
AppName={#McpTitle}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={localappdata}\{#McpName}
DisableDirPage=yes
DefaultGroupName={#McpTitle}
DisableProgramGroupPage=yes
OutputBaseFilename={#McpName}-Setup-{#AppVersion}
OutputDir=..\dist-installer
Compression=lzma2/max
SolidCompression=yes
PrivilegesRequired=lowest
CloseApplications=no
RestartApplications=no
WizardStyle=modern
UninstallDisplayName={#McpTitle}
SetupIconFile=..\design\icons\RevitMCP.ico
UninstallDisplayIcon={app}\bin\app\RevitMCP.App.exe

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Files]
; CLI application binaries
Source: "{#DistDir}\bin\cli\*"; DestDir: "{app}\bin\cli"; Flags: ignoreversion recursesubdirs createallsubdirs

; Standalone Desktop App (Activity Monitor, AI Apps setup, Auto-Updater)
Source: "{#DistDir}\bin\app\*"; DestDir: "{app}\bin\app"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist

; Revit Plugins for all built versions
Source: "{#DistDir}\bin\2019\*"; DestDir: "{app}\bin\2019"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "{#DistDir}\bin\2020\*"; DestDir: "{app}\bin\2020"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "{#DistDir}\bin\2021\*"; DestDir: "{app}\bin\2021"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "{#DistDir}\bin\2022\*"; DestDir: "{app}\bin\2022"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "{#DistDir}\bin\2023\*"; DestDir: "{app}\bin\2023"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "{#DistDir}\bin\2024\*"; DestDir: "{app}\bin\2024"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "{#DistDir}\bin\2025\*"; DestDir: "{app}\bin\2025"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "{#DistDir}\bin\2026\*"; DestDir: "{app}\bin\2026"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "{#DistDir}\bin\2027\*"; DestDir: "{app}\bin\2027"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist

[Icons]
; Start-menu shortcut for the standalone Revit MCP Desktop App
Name: "{group}\{#McpTitle}"; Filename: "{app}\bin\app\RevitMCP.App.exe"; Parameters: "--show"; WorkingDir: "{app}\bin\app"; Comment: "Open Revit MCP (Activity monitor, AI apps setup, and updates)"; Flags: createonlyiffileexists

[Registry]
; Start Revit MCP in the system tray when Windows starts (can be toggled in Settings)
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#McpName}"; ValueData: """{app}\bin\app\RevitMCP.App.exe"" --tray"; Flags: uninsdeletevalue

[Run]
Filename: "{app}\bin\app\RevitMCP.App.exe"; Parameters: "--post-install"; Flags: nowait runhidden skipifdoesntexist; Check: WizardSilent
; Register the per-user Task Scheduler check (works without Revit, no elevation).
Filename: "{app}\bin\app\RevitMCP.App.exe"; Parameters: "--register-task"; Flags: nowait runhidden skipifdoesntexist
; Launch Revit MCP after interactive install so user can connect AI apps right away
Filename: "{app}\bin\app\RevitMCP.App.exe"; Parameters: "--show --tab clients"; Flags: nowait postinstall skipifsilent skipifdoesntexist; Description: "Запустить {#McpTitle}"

[UninstallRun]
Filename: "{app}\bin\app\RevitMCP.App.exe"; Parameters: "--unregister-task"; Flags: runhidden waituntilterminated skipifdoesntexist; RunOnceId: "UnregisterUpdateTask"

[Code]

// Best-effort shutdown guard: Windows still lets the user force a shutdown.
const
  WM_QUERYENDSESSION = $0011;
  UpdateTaskName = '{#McpName} Update Check';

function ShutdownBlockReasonCreate(hWnd: HWND; pwszReason: String): Boolean;
  external 'ShutdownBlockReasonCreate@user32.dll stdcall';
function ShutdownBlockReasonDestroy(hWnd: HWND): Boolean;
  external 'ShutdownBlockReasonDestroy@user32.dll stdcall';

procedure BeginShutdownBlock;
begin
  if (WizardForm <> nil) and (WizardForm.Handle <> 0) then
    ShutdownBlockReasonCreate(
      WizardForm.Handle,
      'Revit MCP is installing an update. Do not turn off your computer.');
end;

procedure EndShutdownBlock;
begin
  if (WizardForm <> nil) and (WizardForm.Handle <> 0) then
    ShutdownBlockReasonDestroy(WizardForm.Handle);
end;

// Fallback for a corrupted or already removed updater binary.
procedure UnregisterUpdateTask;
var
  ResultCode: Integer;
begin
  Exec('schtasks.exe', '/Delete /TN "' + UpdateTaskName + '" /F',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

// Terminate a background process via taskkill
procedure KillProcess(const ProcessName: string);
var
  ResultCode: Integer;
begin
  Exec('taskkill.exe', '/F /T /IM ' + ProcessName, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

// Check whether a process is running
function IsProcessRunning(const ProcessName: string): Boolean;
var
  WbemServices: Variant;
  WbemObjectSet: Variant;
begin
  Result := False;
  try
    WbemServices := CreateOleObject('WbemScripting.SWbemLocator');
    WbemServices := WbemServices.ConnectServer('.', 'root\CIMV2');
    WbemObjectSet := WbemServices.ExecQuery('SELECT * FROM Win32_Process WHERE Name = "' + ProcessName + '"');
    Result := (WbemObjectSet.Count > 0);
  except
    Result := False;
  end;
end;

// Check whether .NET 8 Runtime (x64) is installed
function IsDotNet8RuntimeInstalled(): Boolean;
var
  FindRec: TFindRec;
  DotNetDir: string;
begin
  Result := False;
  DotNetDir := ExpandConstant('{pf64}\dotnet\shared\Microsoft.NETCore.App');
  if FindFirst(DotNetDir + '\8.*', FindRec) then
  begin
    try
      Result := True;
    finally
      FindClose(FindRec);
    end;
  end;
end;

// Pre-install checks and preparation
function InitializeSetup(): Boolean;
var
  ErrorCode: Integer;
begin
  Result := True;

  if (not WizardSilent()) and (not IsDotNet8RuntimeInstalled()) then
  begin
    if MsgBox('Revit MCP requires Microsoft .NET 8 Runtime (x64), which was not found on this computer.' + #13#10#13#10 +
              'Click Yes to open the official Microsoft download page now (recommended), or No to continue installation anyway.',
              mbConfirmation, MB_YESNO or MB_DEFBUTTON1) = IDYES then
    begin
      ShellExec('open', 'https://dotnet.microsoft.com/en-us/download/dotnet/8.0', '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
      Result := False;
      Exit;
    end;
  end;

  // Kill background server CLI, desktop app, and legacy updater processes so they do not lock files
  KillProcess('{#McpName}.Cli.exe');
  KillProcess('RevitMCP.Cli.exe');
  KillProcess('RevitMCP.App.exe');
  KillProcess('RevitMCP.Updater.exe');

  // If Revit is running: abort immediately in silent mode to avoid an infinite prompt loop,
  // otherwise ask the user to save the project and close it.
  if IsProcessRunning('Revit.exe') then
  begin
    if WizardSilent() then
    begin
      Result := False;
      Exit;
    end;

    while IsProcessRunning('Revit.exe') do
    begin
      if MsgBox('Autodesk Revit is running.' + #13#10#13#10 +
                'Please save your work and close Revit before continuing the installation.',
                mbConfirmation, MB_OKCANCEL) = IDCANCEL then
      begin
        Result := False;
        Exit;
      end;
    end;
  end;
end;

// Pre-uninstall checks and preparation
function InitializeUninstall(): Boolean;
begin
  Result := True;

  // Kill background CLI, desktop app, and legacy updater processes
  KillProcess('{#McpName}.Cli.exe');
  KillProcess('RevitMCP.Cli.exe');
  KillProcess('RevitMCP.App.exe');
  KillProcess('RevitMCP.Updater.exe');

  // If Revit is running, ask the user to close it
  while IsProcessRunning('Revit.exe') do
  begin
    if MsgBox('Autodesk Revit is running.' + #13#10#13#10 +
              'Please close Revit before removing the add-in.',
              mbConfirmation, MB_OKCANCEL) = IDCANCEL then
    begin
      Result := False;
      Exit;
    end;
  end;
end;

// Escape XML special characters so paths with '&' or '<' in the user name stay valid.
function XmlEscape(const S: string): string;
begin
  Result := S;
  StringChangeEx(Result, '&', '&amp;', True);
  StringChangeEx(Result, '<', '&lt;', True);
  StringChangeEx(Result, '>', '&gt;', True);
end;

function WideCharToMultiByte(CodePage: LongWord; dwFlags: LongWord;
  lpWideCharStr: string; cchWideChar: Integer; lpMultiByteStr: AnsiString;
  cbMultiByte: Integer; lpDefaultChar: Integer; lpUsedDefaultChar: Integer): Integer;
  external 'WideCharToMultiByte@kernel32.dll stdcall';

// Convert a Unicode string to UTF-8 bytes (no BOM).
function Utf8Encode(const S: string): AnsiString;
var
  Len: Integer;
begin
  Len := WideCharToMultiByte(65001, 0, S, Length(S), Result, 0, 0, 0);
  SetLength(Result, Len);
  if Len > 0 then
    WideCharToMultiByte(65001, 0, S, Length(S), Result, Len, 0, 0);
end;

// Write text as real UTF-8 without BOM. SaveStringToFile with a plain string writes
// AnsiString in the system ANSI code page, which corrupts non-ASCII paths (e.g. a
// Cyrillic user name in %LocalAppData%) even though the manifest declares utf-8.
procedure SaveStringToUTF8File(const FileName, S: string);
begin
  if not SaveStringToFile(FileName, Utf8Encode(S), False) then
    RaiseException('Failed to write UTF-8 file: ' + FileName);
end;

// Generate the .addin manifest
procedure CreateAddinManifest(const Year: string);
var
  AddinDir, ManifestPath, DllPath, Content: string;
begin
  AddinDir := ExpandConstant('{userappdata}\Autodesk\Revit\Addins\' + Year);
  DllPath := ExpandConstant('{app}\bin\' + Year + '\RevitMCP.Plugin.dll');

  if not FileExists(DllPath) then
    Exit;

  if not DirExists(AddinDir) then
    ForceDirectories(AddinDir);

  ManifestPath := AddinDir + '\{#McpName}.addin';

  Content := '<?xml version="1.0" encoding="utf-8" standalone="no"?>' + #13#10 +
             '<RevitAddIns>' + #13#10 +
             '  <AddIn Type="Application">' + #13#10 +
             '    <Name>{#McpTitle} Server</Name>' + #13#10 +
             '    <Assembly>' + XmlEscape(DllPath) + '</Assembly>' + #13#10 +
             '    <AddInId>{#AddInGuid}</AddInId>' + #13#10 +
             '    <FullClassName>RevitMCP.Plugin.RevitMcpApp</FullClassName>' + #13#10 +
             '    <VendorId>{#McpName}</VendorId>' + #13#10 +
             '    <VendorDescription>{#McpTitle} Model Context Protocol Server</VendorDescription>' + #13#10 +
             '  </AddIn>' + #13#10 +
             '</RevitAddIns>';

  SaveStringToUTF8File(ManifestPath, Content);
end;

// Post-install: register the manifest in every detected Revit version
procedure CurStepChanged(CurStep: TSetupStep);
var
  Years: array[0..8] of string;
  I: Integer;
begin
  if CurStep = ssInstall then
  begin
    // Kill any background processes that may have restarted while the wizard was open
    KillProcess('{#McpName}.Cli.exe');
    KillProcess('RevitMCP.Cli.exe');
    KillProcess('RevitMCP.App.exe');
    KillProcess('RevitMCP.Updater.exe');
    BeginShutdownBlock;
  end
  else if CurStep = ssPostInstall then
  begin
    // Clean up legacy RevitMCP.Updater files & Start Menu shortcut when upgrading from <= 3.0.2
    DelTree(ExpandConstant('{app}\bin\updater'), True, True, True);
    DeleteFile(ExpandConstant('{group}\{#McpTitle} Updater.lnk'));

    Years[0] := '2019';
    Years[1] := '2020';
    Years[2] := '2021';
    Years[3] := '2022';
    Years[4] := '2023';
    Years[5] := '2024';
    Years[6] := '2025';
    Years[7] := '2026';
    Years[8] := '2027';

    for I := 0 to 8 do
    begin
      if DirExists(ExpandConstant('{app}\bin\' + Years[I])) then
      begin
        CreateAddinManifest(Years[I]);
      end;
    end;
  end
  else if CurStep = ssDone then
  begin
    EndShutdownBlock;
  end;
end;

procedure DeinitializeSetup;
begin
  EndShutdownBlock;
end;

// Uninstall: clean up manifests and ask what to do with user data
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Answer: Integer;
  KeepUserData: Boolean;
  Years: array[0..8] of string;
  I: Integer;
  AddinPath: string;
begin
  if CurUninstallStep = usUninstall then
  begin
    // 0. Remove the scheduled update check (RunOnce handles the normal case)
    UnregisterUpdateTask;

    // 1. Always remove .addin manifests from every Revit version
    Years[0] := '2019';
    Years[1] := '2020';
    Years[2] := '2021';
    Years[3] := '2022';
    Years[4] := '2023';
    Years[5] := '2024';
    Years[6] := '2025';
    Years[7] := '2026';
    Years[8] := '2027';

    for I := 0 to 8 do
    begin
      AddinPath := ExpandConstant('{userappdata}\Autodesk\Revit\Addins\' + Years[I] + '\{#McpName}.addin');
      if FileExists(AddinPath) then
        DeleteFile(AddinPath);
    end;

    // 2. Ask directly and politely whether to keep user data
    Answer := MsgBox(
      'Keep the assistant memory and your accumulated work?' + #13#10 +
      '(activity history, accumulated knowledge and generated tools)' + #13#10#13#10 +
      'Choose Yes if you plan to install the add-in again.',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON1);

    KeepUserData := (Answer = IDYES);

    // Always remove rebuildable cache and legacy downloaded installer cache
    DelTree(ExpandConstant('{app}\cache'), True, True, True);
    DelTree(ExpandConstant('{app}\updates'), True, True, True);

    if not KeepUserData then
    begin
      // Remove persistent user data (new layout + legacy root-level fallback)
      DelTree(ExpandConstant('{app}\data'), True, True, True);
      DelTree(ExpandConstant('{app}\models'), True, True, True);
      DelTree(ExpandConstant('{app}\knowledge'), True, True, True);
      DelTree(ExpandConstant('{app}\tools'), True, True, True);
      DelTree(ExpandConstant('{app}\logs'), True, True, True);
      DelTree(ExpandConstant('{app}\sessions'), True, True, True);
      DelTree(ExpandConstant('{app}\scratch'), True, True, True);
      DeleteFile(ExpandConstant('{app}\update-state.json'));
      DeleteFile(ExpandConstant('{app}\settings.json'));
      DeleteFile(ExpandConstant('{app}\pending-install.json'));
      DeleteFile(ExpandConstant('{app}\activity.jsonl'));
      RemoveDir(ExpandConstant('{app}'));
    end;
  end;
end;
