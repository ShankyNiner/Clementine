; =============================================================================
; Clementine — Radial drag-and-drop media converter and creative studio
; Copyright (c) 2026 CARBERITE LLC
; Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE.
;
; WHAT THIS FILE DOES:
; Clementine.iss is the instruction manual for Inno Setup 6, the tool that builds
; Clementine-v1.0.0-win-x64-Setup.exe.
;
; It controls every screen of the installation wizard:
;
;   - Lets users install Per-User (no Admin password needed!) OR for All Users.
;   - Packs everything from dist\Clementine EXCEPT portable.txt and dev logs
;     (so installed copies cleanly use %LocalAppData%\Clementine for user data).
;   - Offers optional Desktop shortcut and "Start with Windows" checkboxes.
;   - Politely asks during Uninstall whether the user wants to keep or delete
;     their settings, job history, and logs.
; =============================================================================

; Allow package.ps1 to pass in "/DAppVersion=1.0.0" dynamically; default to 1.0.0 if compiled directly
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

#define AppName "Clementine"
#define AppExeName "Clementine.exe"
#define AppPublisher "CARBERITE LLC"

[Setup]
; Unique permanent GUID so Windows knows future v1.1 / v2.0 upgrades belong to the same app!
; (The double "{{" escapes the opening brace for Inno Setup.)
AppId={{9B7D4E31-6A2C-4F8B-8D95-3C1E8A42F7C1}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppCopyright=Copyright (c) 2026 CARBERITE LLC

; "{autopf}" automatically resolves to %LocalAppData%\Programs (Per-User) or Program Files (All Users)
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes

; Require 64-bit Windows (matches our win-x64 .NET build and bundled 64-bit engines)
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

; Default to Per-User install (no Admin UAC prompt!), while showing a dialog to choose All Users if desired
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog

OutputDir=dist\releases
OutputBaseFilename=Clementine-v{#AppVersion}-win-x64-Setup
SetupIconFile=clementine.ico
UninstallDisplayIcon={app}\{#AppExeName}

; Maximum LZMA2 solid compression shrinks the installer to the smallest possible download size
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern

; Matches MutexName in App.xaml.cs so the installer detects a running Clementine and closes it cleanly before upgrading
AppMutex=Clementine_SingleInstance_Mutex_v1
CloseApplications=force
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
; Optional checkboxes shown during setup
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "startup"; Description: "Start Clementine automatically with Windows (starts hidden in tray)"; GroupDescription: "Startup Options:"

[Files]
; Copy the compiled app & all bundled engines, EXCLUDING portable.txt and local dev state
; so installed copies store user data cleanly in %LocalAppData%\Clementine instead of Program Files!
Source: "dist\Clementine\*"; DestDir: "{app}"; Excludes: "portable.txt,settings.json,history.json,clementine.log,clementine.log.old"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "LICENSE"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
; Start Menu shortcut (always created) + Desktop shortcut (only if user checked "Create a desktop shortcut")
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Registry]
; Always write to Current User (HKCU) Run key so the in-app "Start with Windows" checkbox stays 100% in sync
; Flags: uninsdeletevalue automatically removes this startup entry if the user uninstalls Clementine
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Clementine"; ValueData: """{app}\{#AppExeName}"" --minimized"; Flags: uninsdeletevalue; Tasks: startup

[Run]
; Offer a "Launch Clementine" checkbox on the final Finish screen (skipped during silent enterprise installs)
Filename: "{app}\{#AppExeName}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent

[Code]
// Pascal Script hook that runs automatically right after uninstall finishes.
// If the user's AppData\Local\Clementine folder exists (and this isn't a silent uninstall),
// politely asks whether to delete settings/history/logs—defaulting to "No" (MB_DEFBUTTON2) for safety!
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