#ifndef ProjectRoot
  #define ProjectRoot "D:\UU USB Redirector"
#endif
#define ProductVersion "0.2.0"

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
MinVersion=10.0.22000
OutputDir={#ProjectRoot}\installer
OutputBaseFilename=USB-Relay-{#ProductVersion}-x64-Setup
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

[Files]
Source: "{#ProjectRoot}\scripts\Secure-Installation.ps1"; Flags: dontcopy
Source: "{#ProjectRoot}\build\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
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
Name: "{group}\Uninstall USB Relay"; Filename: "{uninstallexe}"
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
var
  DriverRestartRequired: Boolean;
  GoogleLicensePage: TInputOptionWizardPage;

procedure InitializeWizard();
begin
  GoogleLicensePage := CreateInputOptionPage(wpLicense, 'Android tools and driver', 'Optional Android servicing components',
    'For sharing a phone from this PC, Android drivers are not required. Choose the first option to skip Android components. For receiving Android devices, choose the second option after reading the Google SDK license at https://developer.android.com/tools/releases/platform-tools/ and https://developer.android.com/studio/run/win-usb. Internet is required for the second option.', True, False);
  GoogleLicensePage.Add('Share only / skip Android drivers and tools');
  GoogleLicensePage.Add('Install ADB, Fastboot and Google USB Driver; I accept the Android SDK License Agreement');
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
    WizardForm.StatusLabel.Caption := 'Securing application and driver installation directories...';
    ExtractTemporaryFile('Secure-Installation.ps1');
    if CompareText(GetSHA256OfFile(ExpandConstant('{tmp}\Secure-Installation.ps1')), '{#GetSHA256OfFile(ProjectRoot + "\scripts\Secure-Installation.ps1")}') <> 0 then
      RaiseException('The embedded installation security script failed its integrity check.');
    Parameters := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ExpandConstant('{tmp}\Secure-Installation.ps1') + '" -AppDirectory "' + ExpandConstant('{app}') + '"';
    if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Parameters, '', SW_HIDE, ewWaitUntilTerminated, ExitCode) then
      RaiseException('Could not secure the installation directory.');
    if ExitCode <> 0 then
      RaiseException('Could not secure the installation directory (exit code ' + IntToStr(ExitCode) + '). Select a dedicated product folder on an NTFS drive.');
  end
  else if CurStep = ssPostInstall then
  begin
    WizardForm.StatusLabel.Caption := 'Installing verified USB/IP drivers and Radmin firewall rules...';
    Parameters := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ExpandConstant('{app}\scripts\Install-Drivers.ps1') + '" -AppDirectory "' + ExpandConstant('{app}') + '"';
    if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Parameters, '', SW_HIDE, ewWaitUntilTerminated, ExitCode) then
      RaiseException('The signed driver installer could not be started. See the logs folder beside the application directory.');
    if ExitCode = 3010 then
      DriverRestartRequired := True
    else if ExitCode <> 0 then
      RaiseException('USB/IP driver setup failed (exit code ' + IntToStr(ExitCode) + '). Review logs in the project folder before using sharing or receiving. Run setup again to repair.');
    if GoogleLicensePage.SelectedValueIndex = 1 then
    begin
    WizardForm.StatusLabel.Caption := 'Downloading Android platform-tools and installing signed Google USB driver...';
    Parameters := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ExpandConstant('{app}\scripts\Install-AndroidTools.ps1') + '" -AppDirectory "' + ExpandConstant('{app}') + '"';
    if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Parameters, '', SW_HIDE, ewWaitUntilTerminated, ExitCode) then
      RaiseException('Android component setup could not start.');
    if ExitCode = 3010 then
      DriverRestartRequired := True
    else if ExitCode <> 0 then
      RaiseException('Android component setup failed (exit ' + IntToStr(ExitCode) + '). See the Android setup log in the product logs directory.');
    WizardForm.StatusLabel.Caption := 'Preparing usb_driver in your Documents folder...';
    Parameters := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ExpandConstant('{app}\scripts\Install-AndroidTools.ps1') + '" -Mode CopyDocuments -AppDirectory "' + ExpandConstant('{app}') + '"';
    if not ExecAsOriginalUser(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Parameters, '', SW_HIDE, ewWaitUntilTerminated, ExitCode) then
      RaiseException('Could not copy usb_driver to the installing user Documents folder.');
    if ExitCode <> 0 then
      RaiseException('Documents driver copy failed (exit ' + IntToStr(ExitCode) + ').');
    end;
  end;
end;
