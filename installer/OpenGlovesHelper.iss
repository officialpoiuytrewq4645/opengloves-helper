; OpenGloves Helper installer (Inno Setup 6). Built by tools\build-release.ps1, which passes:
;   /DAppVersion=0.9.0  /DSourceDir=<folder with app\ and driver\opengloves_helper\>  /DOutputDir=<where Setup.exe goes>
; Per-user install (no admin prompt): the app, the SteamVR driver beside it, registered with SteamVR on install and
; unregistered on uninstall (by the app itself: OpenGlovesHelper.exe --register-driver / --unregister-driver).

#ifndef AppVersion
  #define AppVersion "0.9.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\out"
#endif
#ifndef OutputDir
  #define OutputDir "..\out"
#endif

[Setup]
AppId={{7B0E3C55-6F0B-4C7A-9C1E-5A2D8E3F4B91}
AppName=OpenGloves Helper
AppVersion={#AppVersion}
AppVerName=OpenGloves Helper {#AppVersion}
AppPublisher=OpenGloves Helper contributors
AppPublisherURL=https://github.com/officialpoiuytrewq4645/opengloves-helper
AppSupportURL=https://github.com/officialpoiuytrewq4645/opengloves-helper/issues
DefaultDirName={localappdata}\Programs\OpenGloves Helper
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=OpenGlovesHelper-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\OpenGlovesHelper.exe
UninstallDisplayName=OpenGloves Helper
; the helper holds this while running; setup asks to close it
AppMutex=Local\OpenGlovesHelper.Instance
CloseApplications=yes

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked
Name: "disablesteamopengloves"; Description: "Switch off Steam's original OpenGloves driver if it's installed (recommended - it takes both hands at SteamVR start)"

[Files]
Source: "{#SourceDir}\app\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion
Source: "{#SourceDir}\driver\opengloves_helper\*"; DestDir: "{app}\driver\opengloves_helper"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{autoprograms}\OpenGloves Helper"; Filename: "{app}\OpenGlovesHelper.exe"
Name: "{autodesktop}\OpenGloves Helper"; Filename: "{app}\OpenGlovesHelper.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\OpenGlovesHelper.exe"; Parameters: "--register-driver ""{app}\driver\opengloves_helper"""; StatusMsg: "Adding the driver to SteamVR..."; Flags: runhidden waituntilterminated
Filename: "{app}\OpenGlovesHelper.exe"; Parameters: "--disable-steam-opengloves"; StatusMsg: "Switching off Steam's OpenGloves driver..."; Tasks: disablesteamopengloves; Flags: runhidden waituntilterminated
Filename: "{app}\OpenGlovesHelper.exe"; Description: "Start OpenGloves Helper (setup opens on first start)"; Flags: postinstall nowait skipifsilent

[UninstallRun]
Filename: "{app}\OpenGlovesHelper.exe"; Parameters: "--unregister-driver ""{app}\driver\opengloves_helper"""; Flags: runhidden waituntilterminated; RunOnceId: "UnregisterDriver"

[Code]
// SteamVR reads its driver list and settings only at start, and writes them back on exit: change them only while
// it's closed.
function SteamVrRunning(): Boolean;
var
  Locator, Service, Processes: Variant;
begin
  Result := False;
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Service := Locator.ConnectServer('.', 'root\CIMV2');
    Processes := Service.ExecQuery('SELECT Name FROM Win32_Process WHERE Name = ''vrserver.exe'' OR Name = ''vrmonitor.exe''');
    Result := Processes.Count > 0;
  except
    Result := False;
  end;
end;

function WaitForSteamVrClosed(): Boolean;
begin
  Result := True;
  while SteamVrRunning() do
  begin
    if MsgBox('Please close SteamVR first - it rewrites its driver list when it closes.' + #13#10#13#10 +
              'Close SteamVR, then click Retry.', mbInformation, MB_RETRYCANCEL) = IDCANCEL then
    begin
      Result := False;
      Exit;
    end;
  end;
end;

function InitializeSetup(): Boolean;
begin
  Result := WaitForSteamVrClosed();
end;

function InitializeUninstall(): Boolean;
begin
  Result := WaitForSteamVrClosed();
end;
