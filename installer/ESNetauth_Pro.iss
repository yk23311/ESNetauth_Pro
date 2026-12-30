; ESNetauth_Pro Windows x64 Inno Setup script
; Build with installer\build_installer.ps1 or:
;   ISCC.exe /DAppVersion=3.1.0-rc8 /DAppNumericVersion=3.1.0.0 /DStagingDir=staging /DOutputDir=out installer\ESNetauth_Pro.iss

#ifndef AppVersion
  #define AppVersion "3.1.0-rc8"
#endif

#ifndef AppNumericVersion
  #define AppNumericVersion "3.1.0.0"
#endif

#ifndef StagingDir
  #define StagingDir "staging"
#endif

#ifndef OutputDir
  #define OutputDir "out"
#endif

[Setup]
AppId={{7B4E2A91-5F3C-4E1B-9D82-3A6C8E1F4B20}
AppName=ESNetauth_Pro
AppVersion={#AppVersion}
VersionInfoVersion={#AppNumericVersion}
VersionInfoProductVersion={#AppNumericVersion}
VersionInfoProductTextVersion={#AppVersion}
AppVerName=ESNetauth_Pro {#AppVersion}
AppPublisher=ESNetauth_Pro
DefaultDirName={autopf}\ESNetauth_Pro
DisableProgramGroupPage=yes
PrivilegesRequired=admin
; Only allow commandline override (/CURRENTUSER) for non-production automated smoke tests;
; production installs always require administrator privileges into Program Files.
PrivilegesRequiredOverridesAllowed=commandline
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=ESNetauth_Pro-Setup-{#AppVersion}-win-x64
Compression=lzma2/normal
SolidCompression=yes
WizardStyle=modern
WizardImageFile=Assets\WizardImage.bmp
WizardSmallImageFile=Assets\WizardSmallImage.bmp
WizardImageBackColor=#F3F8F5
WizardSmallImageBackColor=#FFFFFF
SetupIconFile=..\gui\ESNetauthPro.Gui\Assets\ESNetauth.ico
UninstallDisplayIcon={app}\ESNetauth_Pro.exe
UninstallDisplayName=ESNetauth_Pro {#AppVersion}
AppMutex=Local\ESNetauth_Pro_SingleInstance
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#StagingDir}\ESNetauth_Pro.exe"; DestDir: "{app}"; Flags: ignoreversion restartreplace uninsrestartdelete
Source: "{#StagingDir}\ESNetauthProHost.dll"; DestDir: "{app}"; Flags: ignoreversion restartreplace uninsrestartdelete
Source: "{#StagingDir}\mihomo.dll"; DestDir: "{app}"; Flags: ignoreversion restartreplace uninsrestartdelete
Source: "{#StagingDir}\geoip.metadb"; DestDir: "{app}"; Flags: ignoreversion restartreplace uninsrestartdelete
Source: "{#StagingDir}\rules.txt"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "{#StagingDir}\rules.default.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StagingDir}\bypass_processes.txt"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "{#StagingDir}\bypass_processes.default.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StagingDir}\使用说明.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StagingDir}\SHA256SUMS.txt"; DestDir: "{app}"; Flags: ignoreversion

Source: "{#StagingDir}\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StagingDir}\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\ESNetauth_Pro"; Filename: "{app}\ESNetauth_Pro.exe"
Name: "{autodesktop}\ESNetauth_Pro"; Filename: "{app}\ESNetauth_Pro.exe"; Tasks: desktopicon

[Run]
; Provision only with interactive consent. The helper never starts the core or a hotspot.
Filename: "{app}\ESNetauth_Pro.exe"; Parameters: "--setup-hotspot-driver"; StatusMsg: "Checking optional hotspot driver..."; Flags: waituntilterminated skipifsilent; Check: IsAdminInstallMode
Filename: "{app}\ESNetauth_Pro.exe"; Description: "{cm:LaunchProgram,ESNetauth_Pro}"; Flags: nowait postinstall skipifsilent shellexec

[UninstallRun]
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""ESNetauth_Pro_AutoStart"" /F"; Flags: runhidden; RunOnceId: "RemoveESNetauthAutoStartTask"

[UninstallDelete]
Type: files; Name: "{app}\*.old-upd-*"
Type: filesandordirs; Name: "{app}\.esn-update-*"
