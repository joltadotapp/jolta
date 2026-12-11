; Jolta Windows Installer (Inno Setup 7)
; Compiled by scripts/release.ps1 via ISCC.exe with:
;   /DMyAppVersion=0.7.17
;   /DMyFileVersion=0.7.17.0
;   /DMyAppArch=arm64|x64
;   /DMyStageDir=C:\...\target\release-stage-arm64
;   /DMyOutputDir=C:\...\dist\windows
;   /DMyOutputBase=Jolta-Setup-0.7.17.0-arm64

#ifndef MyAppVersion
  #define MyAppVersion "0.1.0"
#endif
#ifndef MyFileVersion
  #define MyFileVersion "0.1.0.0"
#endif
#ifndef MyAppArch
  #define MyAppArch "arm64"
#endif
#ifndef MyStageDir
  #error MyStageDir must be defined
#endif
#ifndef MyOutputDir
  #error MyOutputDir must be defined
#endif
#ifndef MyOutputBase
  #define MyOutputBase "Jolta-Setup"
#endif

[Setup]
AppId={{8A2F4D1C-9B7E-4C6A-B5E2-1F3A8C7D9E01}}
AppName=Jolta
AppVersion={#MyAppVersion}
AppVerName=Jolta {#MyAppVersion}
VersionInfoVersion={#MyFileVersion}
AppPublisher=Layer7
AppPublisherURL=https://jolta.app
AppSupportURL=https://jolta.app
AppUpdatesURL=https://jolta.app
DefaultDirName={autopf}\Jolta
DefaultGroupName=Jolta
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
#if MyAppArch == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif
OutputDir={#MyOutputDir}
OutputBaseFilename={#MyOutputBase}
SetupIconFile=Assets\jolta.ico
UninstallDisplayIcon={app}\Jolta.exe
UninstallDisplayName=Jolta
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
CloseApplications=force
CloseApplicationsFilter=Jolta.exe,jolta-ai.exe,jolta-mcp.exe
RestartApplications=no
ChangesEnvironment=yes
#ifdef MySignTool
; scripts/release.ps1 passes the signtool command with /S, so the uninstaller
; Setup.exe writes into {app} carries the same signature as the app.
SignTool={#MySignTool}
SignedUninstaller=yes
#endif

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "addtopath"; Description: "Add jolta CLI to your PATH"; GroupDescription: "Command-line tools:"

[Files]
Source: "{#MyStageDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Jolta"; Filename: "{app}\Jolta.exe"; AppUserModelID: "app.jolta.windows"
Name: "{autodesktop}\Jolta"; Filename: "{app}\Jolta.exe"; AppUserModelID: "app.jolta.windows"; Tasks: desktopicon

[Registry]
; Register Jolta as a mailto: handler in Windows Default Apps (per-user HKCU).
Root: HKA; Subkey: "Software\Classes\Jolta.mailto"; ValueType: string; ValueName: ""; ValueData: "Jolta Mail"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\Jolta.mailto\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\Jolta.exe,0"
Root: HKA; Subkey: "Software\Classes\Jolta.mailto\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\Jolta.exe"" ""%1"""
Root: HKA; Subkey: "Software\Clients\Mail\Jolta"; ValueType: string; ValueName: ""; ValueData: "Jolta"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Clients\Mail\Jolta\Capabilities"; ValueType: string; ValueName: "ApplicationName"; ValueData: "Jolta"
Root: HKA; Subkey: "Software\Clients\Mail\Jolta\Capabilities"; ValueType: string; ValueName: "ApplicationDescription"; ValueData: "Fast, keyboard-first, local-first email"
Root: HKA; Subkey: "Software\Clients\Mail\Jolta\Capabilities\URLAssociations"; ValueType: string; ValueName: "mailto"; ValueData: "Jolta.mailto"
Root: HKA; Subkey: "Software\RegisteredApplications"; ValueType: string; ValueName: "Jolta"; ValueData: "Software\Clients\Mail\Jolta\Capabilities"; Flags: uninsdeletevalue

[Run]
Filename: "{app}\Jolta.exe"; Description: "Launch Jolta"; Flags: nowait postinstall skipifsilent
Filename: "{app}\Jolta.exe"; Flags: nowait runasoriginaluser; Check: WizardSilent

[UninstallDelete]
Type: files; Name: "{app}\.jolta-installed"

[Code]
const
  EnvKey = 'Environment';

function GetEnvRootKey: Integer;
begin
  if IsAdminInstallMode then
    Result := HKLM
  else
    Result := HKCU;
end;

function GetEnvSubKey: string;
begin
  if IsAdminInstallMode then
    Result := 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment'
  else
    Result := EnvKey;
end;

procedure AddToPath(DirToAdd: string);
var
  Paths: string;
  UpperPaths, UpperDir: string;
begin
  if not RegQueryStringValue(GetEnvRootKey, GetEnvSubKey, 'Path', Paths) then
    Paths := '';

  UpperPaths := ';' + Uppercase(Paths) + ';';
  UpperDir := ';' + Uppercase(DirToAdd) + ';';
  if Pos(UpperDir, UpperPaths) > 0 then
    Exit;

  if (Length(Paths) > 0) and (Paths[Length(Paths)] <> ';') then
    Paths := Paths + ';';
  Paths := Paths + DirToAdd;
  RegWriteExpandStringValue(GetEnvRootKey, GetEnvSubKey, 'Path', Paths);
end;

procedure RemoveFromPath(DirToRemove: string);
var
  Paths, NewPaths, Part: string;
  P: Integer;
begin
  if not RegQueryStringValue(GetEnvRootKey, GetEnvSubKey, 'Path', Paths) then
    Exit;

  NewPaths := '';
  while Length(Paths) > 0 do
  begin
    P := Pos(';', Paths);
    if P = 0 then
    begin
      Part := Paths;
      Paths := '';
    end
    else
    begin
      Part := Copy(Paths, 1, P - 1);
      Delete(Paths, 1, P);
    end;

    if (Length(Part) > 0) and (CompareText(Part, DirToRemove) <> 0) then
    begin
      if Length(NewPaths) > 0 then
        NewPaths := NewPaths + ';';
      NewPaths := NewPaths + Part;
    end;
  end;

  RegWriteExpandStringValue(GetEnvRootKey, GetEnvSubKey, 'Path', NewPaths);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    SaveStringToFile(ExpandConstant('{app}\.jolta-installed'), 'installed', False);
    if WizardIsTaskSelected('addtopath') then
      AddToPath(ExpandConstant('{app}\bin'));
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RemoveFromPath(ExpandConstant('{app}\bin'));
end;
