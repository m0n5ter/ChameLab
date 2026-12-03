; AppId and the default directory stay the same across versions and channels.
[Setup]
AppId={{5BF0772A-C8A2-4B65-ABE8-D796F173585B}
AppName=ChameLab
AppVersion={#AppVersion}
VersionInfoVersion={#NumericVersion}
AppPublisher=ChameLab
AppPublisherURL=https://m0n5ter.github.io/ChameLab/
DefaultDirName={localappdata}\Programs\ChameLab
DefaultGroupName=ChameLab
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=chamelab-win-x64-setup
SetupIconFile={#RepoRoot}\software\chamelab\ChameLab\Assets\chameleon.ico
UninstallDisplayIcon={app}\ChameLab.exe
Uninstallable=yes
CreateUninstallRegKey=yes
UninstallDisplayName=ChameLab
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
LicenseFile={#RepoRoot}\LICENSE

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "german"; MessagesFile: "compiler:Languages\German.isl"
Name: "french"; MessagesFile: "compiler:Languages\French.isl"
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "italian"; MessagesFile: "compiler:Languages\Italian.isl"
Name: "portuguese"; MessagesFile: "compiler:Languages\Portuguese.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#InstallMarker}"; DestDir: "{app}"; DestName: ".chamelab-installation"; Flags: ignoreversion

[Icons]
Name: "{group}\ChameLab"; Filename: "{app}\ChameLab.exe"
Name: "{group}\{cm:UninstallProgram,ChameLab}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\ChameLab"; Filename: "{app}\ChameLab.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\ChameLab.exe"; Description: "{cm:LaunchProgram,ChameLab}"; Flags: nowait postinstall skipifsilent

; Remove only our autostart value, and only when it points to this installation.
[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Command: String;
begin
  if CurUninstallStep = usUninstall then
    if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'ChameLab', Command) then
      if Command = '"' + ExpandConstant('{app}\ChameLab.exe') + '" --background' then
        RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'ChameLab');
end;
