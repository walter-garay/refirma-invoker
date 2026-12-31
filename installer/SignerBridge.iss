; Inno Setup Script for ReFirma Invoker (SignerBridge) - Windows 10+ x64, per-user, no admin required
#ifndef MyAppName
  #define MyAppName "ReFirma Invoker"
#endif
#ifndef MyAppVersion
  #define MyAppVersion "1.4.0"
#endif
#ifndef MyAppPublisher
  #define MyAppPublisher "MPFN / SignerBridge"
#endif
#ifndef MyAppExeName
  #define MyAppExeName "ReFirmaInvoker-win-x64.exe"
#endif
#ifndef PublishDir
  #define PublishDir "..\publish\win-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\publish\installer"
#endif

[Setup]
AppId={{8F6C2B4E-7D1A-4A5B-9E3C-2D1F8A9C01E2}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\ReFirmaInvoker
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=ReFirmaInvoker-Setup-win-x64
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=force
CloseApplicationsFilter=*.exe

[Languages]
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"

[Tasks]
Name: "autostart"; Description: "Iniciar {#MyAppName} automáticamente en segundo plano al encender Windows"; GroupDescription: "Opciones de inicio:"
Name: "desktopicon"; Description: "Crear un acceso directo en el Escritorio"; GroupDescription: "Accesos directos:"; Flags: unchecked

[Files]
Source: "{#PublishDir}\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\appsettings.json"; DestDir: "{app}"; Flags: onlyifdoesntexist

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Comment: "Agente de firma digital en segundo plano para ReFirma PDF"
Name: "{group}\Desinstalar {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; Auto-start with Windows (enabled by default; keeps exact ValueName "SignerBridge" used by TrayApplicationContext)
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "SignerBridge"; ValueData: """{app}\{#MyAppExeName}"""; Tasks: autostart; Flags: uninsdeletevalue
; Custom URI protocol signer-bridge://
Root: HKCU; Subkey: "Software\Classes\signer-bridge"; ValueType: string; ValueName: ""; ValueData: "URL:SignerBridge Protocol"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\signer-bridge"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\signer-bridge\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"",0"
Root: HKCU; Subkey: "Software\Classes\signer-bridge\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""

[Run]
; Enable Java Access Bridge for ReFirma PDF embedded JRE if present
Filename: "{%USERPROFILE}\AppRENIEC\common\jre\jre-8\bin\jabswitch.exe"; Parameters: "-enable"; Flags: runhidden skipifdoesntexist
Filename: "{app}\{#MyAppExeName}"; Description: "Iniciar {#MyAppName} en segundo plano ahora"; Flags: nowait postinstall skipifsilent
