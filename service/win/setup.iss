; Inno Setup installer for TicTack File Sync Service
; Requires Inno Setup 6+ (https://jrsoftware.org/isdl.php)
; Build: iscc setup.iss

#define MyAppName "TicTack File Sync"
#define MyAppVersion "2.0.0"
#define MyAppPublisher "TicTack"
#define MyAppExeName "TicTackSv.exe"

[Setup]
AppId={{B8F4C3A1-2D5E-4F7A-9B6C-1D3E5F7A9B0C}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={pf64}\TicTack
DefaultGroupName=TicTack
UninstallDisplayIcon={app}\TicTackSv.exe
Compression=lzma2
SolidCompression=yes
OutputDir=.
OutputBaseFilename=TicTackSetup-{#MyAppVersion}
PrivilegesRequired=admin
AllowNoIcons=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "TicTackSv.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "on-failure.cmd"; DestDir: "{app}"; Flags: ignoreversion
Source: "config.yaml"; DestDir: "{app}"; Flags: ignoreversion onlyifdoesntexist
Source: "TicTackSv.dll"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist
Source: "TicTackSv.deps.json"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist
Source: "TicTackSv.runtimeconfig.json"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist
Source: "e_sqlite3.dll"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist
Source: "Microsoft.Data.Sqlite.dll"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist
Source: "SQLitePCLRaw.batteries_v2.dll"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist
Source: "SQLitePCLRaw.core.dll"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist
Source: "SQLitePCLRaw.provider.e_sqlite3.dll"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist
Source: "YamlDotNet.dll"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist

[Run]
; Lock installation directory & config to SYSTEM + Administrators before starting service
Filename: "{sys}\icacls.exe"; Parameters: """{app}"" /inheritance:r /grant:r ""*S-1-5-18:(OI)(CI)F"" ""*S-1-5-32-544:(OI)(CI)F"""; Flags: runhidden
Filename: "{sys}\icacls.exe"; Parameters: """{app}\config.yaml"" /inheritance:r /grant:r ""*S-1-5-18:F"" ""*S-1-5-32-544:F"""; Flags: runhidden
; Install and start the service with least-privilege token
Filename: "{sys}\sc.exe"; Parameters: "create TicTackSv binPath= ""{app}\TicTackSv.exe"" start= auto obj= LocalSystem DisplayName= ""TicTack File Sync"""; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "description TicTackSv ""Watches folders and syncs files to destinations.""";
Filename: "{sys}\sc.exe"; Parameters: "sidtype TicTackSv unrestricted"; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "privs TicTackSv SeBackupPrivilege/SeRestorePrivilege/SeChangeNotifyPrivilege/SeManageVolumePrivilege"; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "failureflag TicTackSv 1"; Flags: runhidden
Filename: "{sys}\reg.exe"; Parameters: "add HKLM\SYSTEM\CurrentControlSet\Services\TicTackSv /v PreshutdownTimeout /t REG_DWORD /d 180000 /f"; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "sdset TicTackSv ""D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)"""; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "failure TicTackSv reset= 60 actions= restart/5000/restart/10000/restart/30000 command= ""{app}\on-failure.cmd"""; Flags: runhidden
Filename: "{sys}\reg.exe"; Parameters: "add HKLM\SYSTEM\CurrentControlSet\Control /v ServicesPipeTimeout /t REG_DWORD /d 120000 /f"; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "start TicTackSv"; Flags: runhidden

[UninstallRun]
Filename: "{sys}\sc.exe"; Parameters: "stop TicTackSv"; Flags: runhidden; RunOnceId: "StopTicTack"
Filename: "{sys}\sc.exe"; Parameters: "delete TicTackSv"; Flags: runhidden; RunOnceId: "DeleteTicTack"

[Icons]
Name: "{group}\Start TicTack Service"; Filename: "{sys}\sc.exe"; Parameters: "start TicTackSv"
Name: "{group}\Stop TicTack Service"; Filename: "{sys}\sc.exe"; Parameters: "stop TicTackSv"
Name: "{group}\Uninstall TicTack"; Filename: "{uninstallexe}"
