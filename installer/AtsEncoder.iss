; ATS Encoder installer. Build it with tools\build-installer.ps1, which publishes the app and passes AppVersion,
; SourceDir and OutputDir. Installs for the current user only, so no administrator rights are needed.
#ifndef AppVersion
  #error Run tools\build-installer.ps1 instead of compiling this file directly
#endif

[Setup]
; Never change AppId: it is how an update finds the installed copy.
AppId={{6E0B8C53-2B0E-4C0B-9B61-7C1D5A4F8E21}
AppName=ATS Encoder
AppVersion={#AppVersion}
AppVerName=ATS Encoder {#AppVersion}
AppPublisher=ATS Encoder
VersionInfoVersion={#AppVersion}
VersionInfoDescription=ATS Encoder setup
PrivilegesRequired=lowest
DefaultDirName={autopf}\ATS Encoder
DisableProgramGroupPage=yes
DisableDirPage=auto
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
; The running app's single-instance mutex (SingleInstance.cs): setup asks to close it, so no job is cut off.
AppMutex=ATSEncoder.Instance
SetupMutex=ATSEncoder.Setup
CloseApplications=no
SetupIconFile=..\src\AtsEncoder.App\Assets\AppIcon.ico
UninstallDisplayIcon={app}\ATSEncoder.exe
UninstallDisplayName=ATS Encoder
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
LZMAUseSeparateProcess=yes
OutputDir={#OutputDir}
OutputBaseFilename=ATS-Encoder-Setup-{#AppVersion}

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[InstallDelete]
; Player plugins dropped in a newer version must not stay behind.
Type: filesandordirs; Name: "{app}\libvlc"
; Shortcuts from before the app was renamed (Easy Video Encoder).
Type: files; Name: "{autoprograms}\Easy Video Encoder.lnk"
Type: files; Name: "{autodesktop}\Easy Video Encoder.lnk"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb"
Source: "..\LICENSE"; DestDir: "{app}\licenses"; DestName: "ATS-Encoder-LICENSE.txt"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\ATS Encoder"; Filename: "{app}\ATSEncoder.exe"
Name: "{autodesktop}\ATS Encoder"; Filename: "{app}\ATSEncoder.exe"; Tasks: desktopicon

[Run]
; The app writes its own right-click menu when it starts (ShellMenu.cs).
Filename: "{app}\ATSEncoder.exe"; Description: "{cm:LaunchProgram,ATS Encoder}"; Flags: nowait postinstall skipifsilent

[Code]
{ Removes the right-click menu, but only where it points at this installed copy. Settings, history and compressed
  videos are left alone. }
procedure RemoveMenu(const Parent: String);
var
  Key, Icon: String;
begin
  Key := 'Software\Classes\' + Parent + '\shell\ATSEncoder';
  if RegQueryStringValue(HKEY_CURRENT_USER, Key, 'Icon', Icon) then
    if Pos(Lowercase(ExpandConstant('{app}\ATSEncoder.exe')), Lowercase(Icon)) > 0 then
      RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, Key);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    RemoveMenu('SystemFileAssociations\.mp4');
    RemoveMenu('SystemFileAssociations\.mov');
    RemoveMenu('SystemFileAssociations\.m4v');
    RemoveMenu('SystemFileAssociations\.mkv');
    RemoveMenu('Directory');
  end;
end;
