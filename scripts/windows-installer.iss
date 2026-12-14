#define AppName "LocalBridge"
#define AppExe "LocalBridge.Windows.exe"
#define CopyrightNotice "Copyright (c) 2026 yixi0721 and LocalBridge contributors"

[Setup]
AppId={{0F28F93E-BB35-430E-94F9-7F4F4CE46EB2}
AppName={#AppName}
AppVersion={#AppVersion}
AppCopyright={#CopyrightNotice}
VersionInfoVersion={#AppVersion}
VersionInfoCopyright={#CopyrightNotice}
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
LicenseFile={#RuntimeLicenseFile}
UninstallDisplayIcon={app}\{#AppExe}
OutputBaseFilename={#AppName}-{#AppVersion}-windows-x64-setup
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19045
Compression=lzma2
SolidCompression=yes
RestartApplications=no

[Files]
Source: "{#PublishDirectory}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\THIRD_PARTY_NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\licenses\*"; DestDir: "{app}\licenses"; Flags: ignoreversion recursesubdirs createallsubdirs

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"
Name: "{userdesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; IconFilename: "{app}\{#AppExe}"; IconIndex: 0; Tasks: desktopicon; Check: CanCreateDesktopShortcut

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[Code]
const
  DesktopShortcutPath = '{userdesktop}\{#AppName}.lnk';

function InitializeSetup: Boolean;
begin
  Result := (not WizardSilent) or
    (CompareText(ExpandConstant('{param:AcceptMicrosoftTerms|no}'), 'yes') = 0);
  if not Result then
    Log('Review the Microsoft runtime licenses and use /AcceptMicrosoftTerms=yes for silent installation.');
end;

function ShortcutMatches(const ShortcutPath, AppPath, Arguments: String): Boolean;
var
  Shell, Shortcut: Variant;
begin
  Result := False;
  if not FileExists(ShortcutPath) then
    Exit;
  try
    Shell := CreateOleObject('WScript.Shell');
    Shortcut := Shell.CreateShortcut(ShortcutPath);
    Result := (CompareText(Shortcut.TargetPath, AppPath) = 0) and (Shortcut.Arguments = Arguments);
  except
    Log('Could not inspect the shortcut: ' + ShortcutPath);
  end;
end;

function CanCreateDesktopShortcut: Boolean;
var
  ShortcutPath: String;
begin
  ShortcutPath := ExpandConstant(DesktopShortcutPath);
  Result := (not FileExists(ShortcutPath)) or
    ShortcutMatches(ShortcutPath, ExpandConstant('{app}\{#AppExe}'), '');
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ShortcutPath: String;
begin
  if (CurStep <> ssPostInstall) or WizardIsTaskSelected('desktopicon') then
    Exit;

  ShortcutPath := ExpandConstant(DesktopShortcutPath);
  if ShortcutMatches(ShortcutPath, ExpandConstant('{app}\{#AppExe}'), '') then
    if not DeleteFile(ShortcutPath) then
      Log('Could not remove the desktop shortcut: ' + ShortcutPath);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  AppPath, StartupEntry, ShortcutPath: String;
begin
  if CurUninstallStep <> usUninstall then
    Exit;

  AppPath := ExpandConstant('{app}\{#AppExe}');
  if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', '{#AppName}', StartupEntry) then
    if CompareText(StartupEntry, '"' + AppPath + '" --background') = 0 then
      RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', '{#AppName}');

  ShortcutPath := ExpandConstant('{sendto}\{#AppName}.lnk');
  if ShortcutMatches(ShortcutPath, AppPath, '--send') then
    DeleteFile(ShortcutPath);
end;
