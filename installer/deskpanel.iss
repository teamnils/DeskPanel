; DeskPanel setup (Inno Setup 6). Built by build-windows.ps1:
;   ISCC.exe /DAppVersion=1.8 /DSourceDir=<dist\agent> /DOutDir=<dist> installer\deskpanel.iss
#ifndef AppVersion
  #define AppVersion "0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\agent"
#endif
#ifndef OutDir
  #define OutDir "..\dist"
#endif

[Setup]
AppId={{8F6C1B52-6D3A-4E8B-9C0E-5A7D2B41C3F9}
AppName=DeskPanel
AppVersion={#AppVersion}
AppVerName=DeskPanel {#AppVersion}
AppPublisher=teamnils
AppPublisherURL=https://github.com/teamnils/DeskPanel
AppSupportURL=https://github.com/teamnils/DeskPanel/issues
DefaultDirName={autopf}\DeskPanel
DisableDirPage=no
DisableProgramGroupPage=yes
; Asks "all users (admin)" or "only me". Admin: Program Files, elevated task, firewall rules, sensors.
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; the language follows the system language (German or English), English is the fallback
ShowLanguageDialog=no
LanguageDetectionMethod=uilanguage
UsePreviousLanguage=no
CloseApplications=no
RestartApplications=no
OutputDir={#OutDir}
OutputBaseFilename=DeskPanel-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
LicenseFile=..\LICENSE
UninstallDisplayName=DeskPanel
UninstallDisplayIcon={app}\DeckAgent.exe
UninstallLogMode=append
SetupLogging=yes
UsedUserAreasWarning=no

[Languages]
; English first: it is the fallback for every other system language
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "german"; MessagesFile: "compiler:Languages\German.isl"

[CustomMessages]
english.TaskIcons=Shortcuts:
english.TaskDesktop=Create a desktop shortcut
english.TaskStartMenu=Add to the Start menu
english.TaskAutostart=Start DeskPanel with Windows
english.LaunchApp=Start DeskPanel now
english.KeepData=Keep your settings and plugins (config.json, plugins, logs)?%n%nYes keeps them, No deletes them.
english.SetupFailed=The setup could not finish its configuration (see %TEMP%\DeskPanel-setup.log). DeskPanel may not start automatically.
english.TaskUsb=USB cable support (downloads adb from Google, about 8 MB, Android SDK licence applies)
english.UsbFailed=adb could not be downloaded. DeskPanel works over Wi-Fi as usual; run the setup again to add USB later.
english.UserModeNote=Installed for your user only: the CPU temperature sensors and the firewall rule are not available. Windows may ask once to allow the network.
german.TaskIcons=Verknüpfungen:
german.TaskDesktop=Verknüpfung auf dem Desktop erstellen
german.TaskStartMenu=Im Startmenü anzeigen
german.TaskAutostart=DeskPanel mit Windows starten
german.LaunchApp=DeskPanel jetzt starten
german.KeepData=Einstellungen und Plugins behalten (config.json, Plugins, Logs)?%n%nJa behält sie, Nein löscht sie.
german.SetupFailed=Die Einrichtung konnte nicht abgeschlossen werden (siehe %TEMP%\DeskPanel-setup.log). DeskPanel startet eventuell nicht automatisch.
german.TaskUsb=Unterstützung fürs USB-Kabel (lädt adb von Google, ca. 8 MB, es gilt die Android-SDK-Lizenz)
german.UsbFailed=adb konnte nicht geladen werden. DeskPanel funktioniert wie gewohnt über WLAN; für USB das Setup später erneut ausführen.
german.UserModeNote=Nur für dein Benutzerkonto installiert: CPU-Temperatursensoren und die Firewall-Regel fehlen. Windows fragt evtl. einmal nach der Netzwerkfreigabe.

[Tasks]
Name: "startmenu"; Description: "{cm:TaskStartMenu}"; GroupDescription: "{cm:TaskIcons}"
Name: "desktopicon"; Description: "{cm:TaskDesktop}"; GroupDescription: "{cm:TaskIcons}"; Flags: unchecked
Name: "autostart"; Description: "{cm:TaskAutostart}"
Name: "usbtools"; Description: "{cm:TaskUsb}"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion
Source: "..\uninstall-deskpanel.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "setup-deskpanel.ps1"; DestDir: "{tmp}"; Flags: dontcopy

[InstallDelete]
; upgrade: remove the old program files, user data lives in the data folder and stays
Type: filesandordirs; Name: "{app}\plugins"
Type: files; Name: "{app}\*.dll"
Type: files; Name: "{app}\DeckAgent.exe"

[Icons]
; admin install: the agent has to start elevated, so shortcuts start the scheduled task
Name: "{autoprograms}\DeskPanel"; Filename: "{sys}\schtasks.exe"; Parameters: "/run /tn ""DeskPanel DeckAgent"""; IconFilename: "{app}\DeckAgent.exe"; Tasks: startmenu; Check: IsAdminInstallMode
Name: "{autodesktop}\DeskPanel"; Filename: "{sys}\schtasks.exe"; Parameters: "/run /tn ""DeskPanel DeckAgent"""; IconFilename: "{app}\DeckAgent.exe"; Tasks: desktopicon; Check: IsAdminInstallMode
Name: "{autoprograms}\DeskPanel"; Filename: "{app}\DeckAgent.exe"; Parameters: "--data-dir ""{localappdata}\DeskPanel\data"""; Tasks: startmenu; Check: not IsAdminInstallMode
Name: "{autodesktop}\DeskPanel"; Filename: "{app}\DeckAgent.exe"; Parameters: "--data-dir ""{localappdata}\DeskPanel\data"""; Tasks: desktopicon; Check: not IsAdminInstallMode

[Run]
Filename: "{sys}\schtasks.exe"; Parameters: "/run /tn ""DeskPanel DeckAgent"""; Description: "{cm:LaunchApp}"; Flags: postinstall nowait skipifsilent runhidden; Check: IsAdminInstallMode
Filename: "{app}\DeckAgent.exe"; Parameters: "--data-dir ""{localappdata}\DeskPanel\data"""; Description: "{cm:LaunchApp}"; Flags: postinstall nowait skipifsilent; Check: not IsAdminInstallMode

[UninstallDelete]
Type: filesandordirs; Name: "{app}"

[Code]
function Powershell(const Args: String): Integer;
var Code: Integer;
begin
  if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
      '-NoProfile -ExecutionPolicy Bypass ' + Args, '', SW_HIDE, ewWaitUntilTerminated, Code) then Code := -1;
  Result := Code;
end;

function ModeName: String;
begin
  if IsAdminInstallMode then Result := 'admin' else Result := 'user';
end;

// adb comes straight from Google, a fixed version with a known checksum. Without it only USB is missing.
function AdbArgument: String;
begin
  Result := '';
  if not WizardIsTaskSelected('usbtools') then Exit;
  try
    DownloadTemporaryFile('https://dl.google.com/android/repository/platform-tools_r37.0.4-win.zip', 'platform-tools.zip',
      '03970b47fa3fa4115287c1ed1a47226bbee4d7af467abf42b31ddcdbac02722a', nil);
    Result := Format(' -AdbZip "%s"', [ExpandConstant('{tmp}\platform-tools.zip')]);
  except
    Log(GetExceptionMessage);
    SuppressibleMsgBox(CustomMessage('UsbFailed'), mbInformation, MB_OK, IDOK);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  ExtractTemporaryFile('setup-deskpanel.ps1');
  // upgrade: the running agent (and its plugin helpers) would lock the files
  Powershell(Format('-File "%s" -Action stop -InstallDir "%s"', [ExpandConstant('{tmp}\setup-deskpanel.ps1'), RemoveBackslash(WizardDirValue)]));
end;

procedure CurStepChanged(CurStep: TSetupStep);
var Auto: Integer;
begin
  if CurStep = ssPostInstall then
  begin
    if WizardIsTaskSelected('autostart') then Auto := 1 else Auto := 0;
    if Powershell(Format('-File "%s" -Action configure -InstallDir "%s" -Mode %s -Autostart %d%s', [ExpandConstant('{tmp}\setup-deskpanel.ps1'), RemoveBackslash(ExpandConstant('{app}')), ModeName, Auto, AdbArgument])) <> 0 then
      MsgBox(CustomMessage('SetupFailed'), mbError, MB_OK)
    else if (not IsAdminInstallMode) and (not WizardSilent) then
      MsgBox(CustomMessage('UserModeNote'), mbInformation, MB_OK);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var DataFlag: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    // default is to keep the user's data; a silent uninstall never deletes it
    DataFlag := '-KeepData';
    if (not UninstallSilent) and (MsgBox(CustomMessage('KeepData'), mbConfirmation, MB_YESNO or MB_DEFBUTTON1) = IDNO) then
      DataFlag := '-RemoveData';
    // the cleanup script stops agent and helpers, removes task, firewall, autostart, shortcuts, data; it logs to %TEMP%\DeskPanel-uninstall.log
    Powershell(Format('-File "%s" -InstallDir "%s" -FromInstaller -Quiet %s', [ExpandConstant('{app}\uninstall-deskpanel.ps1'), RemoveBackslash(ExpandConstant('{app}')), DataFlag]));
  end;
end;
