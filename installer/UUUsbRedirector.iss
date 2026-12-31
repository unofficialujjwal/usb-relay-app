; The package inside the setup window (src/UUUsbRedirector.Setup), which runs it silently and shows its progress.
#ifndef ProjectRoot
  #define ProjectRoot "D:\UU USB Redirector"
#endif
#define ProductVersion "0.2.4"

[Setup]
AppId={{FF38AF85-B886-4913-85FA-747E0D59DAC9}
AppName=USB Relay
AppVersion={#ProductVersion}
AppPublisher=Unofficial Ujjwal
AppComments=Native USB sharing and receiving over Radmin VPN. Engineering preview; hardware validation pending.
DefaultDirName={autopf}\UU USB Redirector\app
DefaultGroupName=USB Relay
DisableProgramGroupPage=yes
AllowNoIcons=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
; Windows 10 version 2004. USBip needs 1903, and removing a leftover controller needs pnputil from 2004.
MinVersion=10.0.19041
OutputDir={#ProjectRoot}\build\engine
OutputBaseFilename=USB-Relay-Package
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
WizardSizePercent=110
SetupLogging=yes
UninstallLogging=yes
UninstallDisplayIcon={app}\UUUsbRedirector.exe
SetupIconFile={#ProjectRoot}\src\UUUsbRedirector.App\Resources\app.ico
CloseApplications=yes
CloseApplicationsFilter=UUUsbRedirector.exe
RestartApplications=no
ChangesEnvironment=yes
DisableWelcomePage=no
LicenseFile={#ProjectRoot}\installer\LICENSE-AND-NOTICES.txt
InfoBeforeFile={#ProjectRoot}\installer\INSTALL-NOTES.txt
VersionInfoVersion={#ProductVersion}.0
VersionInfoDescription=USB Relay Setup
VersionInfoCompany=Unofficial Ujjwal
VersionInfoProductName=USB Relay

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"; Flags: checkedonce

[InstallDelete]
; Start every installation from clean program files, so that nothing from an older version stays behind.
Type: files; Name: "{app}\*.dll"
Type: files; Name: "{app}\*.json"
Type: files; Name: "{app}\scripts\*"
Type: files; Name: "{app}\docs\*"
Type: files; Name: "{app}\dependencies\*"

[Files]
Source: "{#ProjectRoot}\scripts\Secure-Installation.ps1"; Flags: dontcopy
Source: "{#ProjectRoot}\build\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#ProjectRoot}\build\uninstall\Uninstall.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#ProjectRoot}\dependencies\*"; DestDir: "{app}\dependencies"; Flags: ignoreversion
Source: "{#ProjectRoot}\scripts\Install-Drivers.ps1"; DestDir: "{app}\scripts"; Flags: ignoreversion
Source: "{#ProjectRoot}\scripts\Install-AndroidTools.ps1"; DestDir: "{app}\scripts"; Flags: ignoreversion
Source: "{#ProjectRoot}\scripts\Remove-AppConfiguration.ps1"; DestDir: "{app}\scripts"; Flags: ignoreversion
Source: "{#ProjectRoot}\scripts\Secure-Installation.ps1"; DestDir: "{app}\scripts"; Flags: ignoreversion
Source: "{#ProjectRoot}\installer\LICENSE-AND-NOTICES.txt"; DestDir: "{app}\docs"; Flags: ignoreversion
Source: "{#ProjectRoot}\installer\INSTALL-NOTES.txt"; DestDir: "{app}\docs"; Flags: ignoreversion
Source: "{#ProjectRoot}\README.md"; DestDir: "{app}\docs"; Flags: ignoreversion skipifsourcedoesntexist
Source: "{#ProjectRoot}\TESTING.md"; DestDir: "{app}\docs"; Flags: ignoreversion skipifsourcedoesntexist
Source: "{#ProjectRoot}\research\ENGINE-RESEARCH.md"; DestDir: "{app}\docs"; Flags: ignoreversion skipifsourcedoesntexist
Source: "{#ProjectRoot}\LICENSE"; DestDir: "{app}\docs"; Flags: ignoreversion skipifsourcedoesntexist

[Icons]
Name: "{group}\USB Relay"; Filename: "{app}\UUUsbRedirector.exe"; WorkingDir: "{app}"
Name: "{group}\Uninstall USB Relay"; Filename: "{app}\Uninstall.exe"
Name: "{autodesktop}\USB Relay"; Filename: "{app}\UUUsbRedirector.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
; The app requires administrator rights. CreateProcess cannot start it (error 740), and running it as the
; original non-elevated user would fail the same way, so launch it through ShellExecute from the elevated setup.
Filename: "{app}\UUUsbRedirector.exe"; Description: "Open USB Relay"; Flags: nowait postinstall skipifsilent shellexec

[UninstallRun]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File ""{app}\scripts\Remove-AppConfiguration.ps1"""; Flags: runhidden waituntilterminated; RunOnceId: "RemoveUUUsbRedirectorConfiguration"

[UninstallDelete]
; Downloaded by Install-AndroidTools.ps1 after setup, so the uninstaller does not know these files.
Type: filesandordirs; Name: "{app}\platform-tools"
Type: filesandordirs; Name: "{app}\android"

[Code]
// Numbers shared with src/UUUsbRedirector.Setup/SetupWindow.xaml.cs.
const
  MsgPhase = 1;
  MsgProgress = 2;
  MsgFailure = 3;
  PhaseSecure = 1;
  PhaseFiles = 2;
  PhaseDrivers = 3;
  PhaseAndroid = 4;
  PhaseDocuments = 5;
  PhaseClosing = 11;
  PhaseRemoving = 12;
  PhaseRemoved = 13;
  UninstallKey = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{FF38AF85-B886-4913-85FA-747E0D59DAC9}_is1';

var
  DriverRestartRequired: Boolean;
  FailureExitCode: Integer;
  NotifyWindow, NotifyMessage: Longint;
  GoogleLicensePage: TInputOptionWizardPage;

procedure Notify(Kind, Value: Longint);
begin
  if NotifyWindow <> 0 then
    PostMessage(NotifyWindow, NotifyMessage, Kind, Value);
end;

// RaiseException after the files are copied shows a dialog even in silent mode and still ends with exit code 0.
// Unattended runs report the failure through the setup window and the exit code (20 + phase) instead.
procedure Fail(Phase, ExitCode: Integer; Text: String);
begin
  if (ExitCode < 0) or (ExitCode > 65535) then
    ExitCode := 1;
  Log('Failed: ' + Text);
  Notify(MsgFailure, Phase * 65536 + ExitCode);
  // Only a convenience copy; the driver itself is installed. The setup window mentions it.
  if Phase = PhaseDocuments then
    Exit;
  if (Phase = PhaseSecure) or not WizardSilent then
    RaiseException(Text);
  FailureExitCode := 20 + Phase;
end;

function GetCustomSetupExitCode(): Integer;
begin
  Result := FailureExitCode;
  // /RESTARTEXITCODE is not applied when this function exists and returns 0, so tell the setup window here.
  if (Result = 0) and DriverRestartRequired and (NotifyWindow <> 0) then
    Result := 3010;
end;

// Windows opens the uninstall window in the app's design. Unattended runs keep using Inno Setup's uninstaller,
// without the plain window that /SILENT would show.
procedure RegisterUninstallWindow();
begin
  RegWriteStringValue(HKLM64, UninstallKey, 'UninstallString', '"' + ExpandConstant('{app}\Uninstall.exe') + '"');
  RegWriteStringValue(HKLM64, UninstallKey, 'QuietUninstallString', '"' + ExpandConstant('{uninstallexe}') + '" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG');
end;

function RmStartSession(var Session: DWORD; Flags: DWORD; Key: String): DWORD;
  external 'RmStartSession@rstrtmgr.dll stdcall delayload uninstallonly';
function RmRegisterResources(Session: DWORD; FileCount: UINT; Files: TArrayOfString; AppCount: UINT; Apps: Longint; ServiceCount: UINT; Services: Longint): DWORD;
  external 'RmRegisterResources@rstrtmgr.dll stdcall delayload uninstallonly';
function RmShutdown(Session: DWORD; Flags: DWORD; Status: Longint): DWORD;
  external 'RmShutdown@rstrtmgr.dll stdcall delayload uninstallonly';
function RmEndSession(Session: DWORD): DWORD;
  external 'RmEndSession@rstrtmgr.dll stdcall delayload uninstallonly';

// Asks the app to close the way Windows and the installer do, so that it can end its USB sessions first.
function CloseApp(): Boolean;
var
  Session, Code: DWORD;
  Files: TArrayOfString;
begin
  Result := True;
  Session := 0;
  if RmStartSession(Session, 0, StringOfChar(#0, 64)) <> 0 then
    Exit;
  try
    SetArrayLength(Files, 1);
    Files[0] := ExpandConstant('{app}\UUUsbRedirector.exe');
    Code := RmRegisterResources(Session, 1, Files, 0, 0, 0, 0);
    if Code = 0 then
      Code := RmShutdown(Session, 0, 0);
    Log('Closing USB Relay: ' + IntToStr(Code));
    Result := Code = 0;
  finally
    RmEndSession(Session);
  end;
end;

function InitializeUninstall(): Boolean;
begin
  Result := True;
  NotifyWindow := StrToIntDef(ExpandConstant('{param:notify|0}'), 0);
  if NotifyWindow <> 0 then
    NotifyMessage := RegisterWindowMessage('UUUsbRedirector.Setup.Progress');
  if not UninstallSilent then
    Exit;
  Notify(MsgPhase, PhaseClosing);
  Result := CloseApp();
  if not Result then
    Notify(MsgFailure, PhaseClosing * 65536);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    Notify(MsgPhase, PhaseRemoving)
  else if CurUninstallStep = usPostUninstall then
    Notify(MsgPhase, PhaseRemoved);
end;

procedure CurInstallProgressChanged(CurProgress, MaxProgress: Integer);
begin
  if MaxProgress > 0 then
    Notify(MsgProgress, Round(1000.0 * CurProgress / MaxProgress));
end;

procedure InitializeWizard();
begin
  NotifyWindow := StrToIntDef(ExpandConstant('{param:notify|0}'), 0);
  if NotifyWindow <> 0 then
    NotifyMessage := RegisterWindowMessage('UUUsbRedirector.Setup.Progress');
  GoogleLicensePage := CreateInputOptionPage(wpLicense, 'Android tools and driver', 'Optional Android servicing components',
    'For sharing a phone from this PC, Android drivers are not required. Choose the first option to skip Android components. For receiving Android devices, choose the second option after reading the Google SDK license at https://developer.android.com/tools/releases/platform-tools/ and https://developer.android.com/studio/run/win-usb. Internet is required for the second option.', True, False);
  GoogleLicensePage.Add('Share only / skip Android drivers and tools');
  GoogleLicensePage.Add('Install ADB, Fastboot and Google USB Driver; I accept the Android SDK License Agreement');
  if ExpandConstant('{param:android|0}') = '1' then
    GoogleLicensePage.SelectedValueIndex := 1
  else
    GoogleLicensePage.SelectedValueIndex := 0;
end;

function NeedRestart(): Boolean;
begin
  Result := DriverRestartRequired;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ExitCode: Integer;
  Parameters: String;
begin
  if CurStep = ssInstall then
  begin
    Notify(MsgPhase, PhaseSecure);
    WizardForm.StatusLabel.Caption := 'Securing application and driver installation directories...';
    ExtractTemporaryFile('Secure-Installation.ps1');
    if CompareText(GetSHA256OfFile(ExpandConstant('{tmp}\Secure-Installation.ps1')), '{#GetSHA256OfFile(ProjectRoot + "\scripts\Secure-Installation.ps1")}') <> 0 then
      RaiseException('The embedded installation security script failed its integrity check.');
    Parameters := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ExpandConstant('{tmp}\Secure-Installation.ps1') + '" -AppDirectory "' + ExpandConstant('{app}') + '"';
    if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Parameters, '', SW_HIDE, ewWaitUntilTerminated, ExitCode) then
      Fail(PhaseSecure, 0, 'Could not secure the installation directory.');
    if ExitCode <> 0 then
      Fail(PhaseSecure, ExitCode, 'Could not secure the installation directory (exit code ' + IntToStr(ExitCode) + '). Select a dedicated product folder on an NTFS drive.');
    Notify(MsgPhase, PhaseFiles);
  end
  else if CurStep = ssPostInstall then
  begin
    RegisterUninstallWindow();
    Notify(MsgPhase, PhaseDrivers);
    WizardForm.StatusLabel.Caption := 'Installing verified USB/IP drivers and Radmin firewall rules...';
    Parameters := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ExpandConstant('{app}\scripts\Install-Drivers.ps1') + '" -AppDirectory "' + ExpandConstant('{app}') + '"';
    if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Parameters, '', SW_HIDE, ewWaitUntilTerminated, ExitCode) then
    begin
      Fail(PhaseDrivers, 0, 'The signed driver installer could not be started. See the logs folder beside the application directory.');
      Exit;
    end;
    if ExitCode = 3010 then
      DriverRestartRequired := True
    else if ExitCode <> 0 then
    begin
      Fail(PhaseDrivers, ExitCode, 'USB/IP driver setup failed (exit code ' + IntToStr(ExitCode) + '). Review logs in the project folder before using sharing or receiving. Run setup again to repair.');
      Exit;
    end;
    if GoogleLicensePage.SelectedValueIndex <> 1 then
      Exit;
    Notify(MsgPhase, PhaseAndroid);
    WizardForm.StatusLabel.Caption := 'Downloading Android platform-tools and installing signed Google USB driver...';
    Parameters := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ExpandConstant('{app}\scripts\Install-AndroidTools.ps1') + '" -AppDirectory "' + ExpandConstant('{app}') + '"';
    if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Parameters, '', SW_HIDE, ewWaitUntilTerminated, ExitCode) then
    begin
      Fail(PhaseAndroid, 0, 'Android component setup could not start.');
      Exit;
    end;
    if ExitCode = 3010 then
      DriverRestartRequired := True
    else if ExitCode <> 0 then
    begin
      Fail(PhaseAndroid, ExitCode, 'Android component setup failed (exit ' + IntToStr(ExitCode) + '). See the Android setup log in the product logs directory.');
      Exit;
    end;
    Notify(MsgPhase, PhaseDocuments);
    WizardForm.StatusLabel.Caption := 'Preparing usb_driver in your Documents folder...';
    Parameters := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ExpandConstant('{app}\scripts\Install-AndroidTools.ps1') + '" -Mode CopyDocuments -AppDirectory "' + ExpandConstant('{app}') + '"';
    if not ExecAsOriginalUser(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Parameters, '', SW_HIDE, ewWaitUntilTerminated, ExitCode) then
      Fail(PhaseDocuments, 0, 'Could not copy usb_driver to the installing user Documents folder.')
    else if ExitCode <> 0 then
      Fail(PhaseDocuments, ExitCode, 'Documents driver copy failed (exit ' + IntToStr(ExitCode) + ').');
  end;
end;
