#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

#define AppName "Clementine"
#define AppExeName "Clementine.exe"
#define AppPublisher "CARBERITE LLC"

[Setup]
AppId={{9B7D4E31-6A2C-4F8B-8D95-3C1E8A42F7C1}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppCopyright=Copyright (c) 2026 CARBERITE LLC
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

; Ask at install, defaulting to Per-User (no admin prompt) unless user selects All Users
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog

OutputDir=dist\releases
OutputBaseFilename=Clementine-v{#AppVersion}-win-x64-Setup
SetupIconFile=clementine.ico
UninstallDisplayIcon={app}\{#AppExeName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
AppMutex=Clementine_SingleInstance_Mutex_v1
CloseApplications=force
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "startup"; Description: "Start Clementine automatically with Windows (starts hidden in tray)"; GroupDescription: "Startup Options:"

[Files]
; Exclude portable.txt and local dev state so installed copies use %LocalAppData%\Clementine
Source: "dist\Clementine\*"; DestDir: "{app}"; Excludes: "portable.txt,settings.json,history.json,clementine.log,clementine.log.old"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "LICENSE"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Registry]
; Always register HKCU Run key so the in-app "Start with Windows" checkbox stays in sync
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Clementine"; ValueData: """{app}\{#AppExeName}"" --minimized"; Flags: uninsdeletevalue; Tasks: startup

[Run]
Filename: "{app}\{#AppExeName}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: string;
  Msg: string;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    DataDir := ExpandConstant('{localappdata}\Clementine');
    if DirExists(DataDir) and (not UninstallSilent) then
    begin
      Msg := 'Do you also want to remove your Clementine settings, job history, and logs?' + #13#10 + #13#10 +
             'Folder: ' + DataDir + #13#10 + #13#10 +
             'Choose "No" to keep your settings for future upgrades.';
      if MsgBox(Msg, mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      begin
        DelTree(DataDir, True, True, True);
      end;
    end;
  end;
end;