; VpnCampusGuard Inno Setup 6 安装脚本
; 版本号与目录由 build.ps1 通过 /DAppVersion /DNumericVersion /DAppDir /DOutputDir /DRepoRoot 注入

#ifndef AppVersion
  #error "Missing /DAppVersion parameter"
#endif
#ifndef NumericVersion
  #define NumericVersion AppVersion + ".0"
#endif
#ifndef AppDir
  #define AppDir "..\dist\app"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif
#ifndef RepoRoot
  #define RepoRoot ".."
#endif

#define MyAppName "VPN 与专门网络互斥卫士"
#define MyAppExeName "VpnCampusGuard.exe"
#define MyAppPublisher "VpnCampusGuard Open Source"
#define MyAppURL "https://github.com/AIXIM51/VpnCampusGuard"

[Setup]
; 固定唯一 AppId，保障覆盖升级自动识别历史安装目录且不产生重复卸载条目
AppId={{B4E7F2A1-6C93-4D58-8E1A-9F3C2B7D4E61}
AppName={#MyAppName}
AppVerName={#MyAppName} v{#AppVersion}
AppVersion={#AppVersion}
VersionInfoVersion={#NumericVersion}
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#AppVersion}
VersionInfoDescription={#MyAppName} 安装程序
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={autopf}\VpnCampusGuard
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
UsePreviousAppDir=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
OutputDir={#OutputDir}
OutputBaseFilename=VpnCampusGuard-Setup-win-x64
SetupIconFile={#RepoRoot}\Assets\VpnCampusGuard.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
Uninstallable=yes

[Languages]
#ifdef ExternalChineseIsl
Name: "chinesesimplified"; MessagesFile: "compiler:Default.isl,{#ExternalChineseIsl}"
#else
Name: "chinesesimplified"; MessagesFile: "compiler:Default.isl,Languages\ChineseSimplified.isl"
#endif

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#AppDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[InstallDelete]
; 清理可能遗留的旧版更新备份文件
Type: files; Name: "{app}\{#MyAppExeName}.bak"
Type: filesandordirs; Name: "{app}\.update_backup"

[UninstallDelete]
Type: files; Name: "{app}\.installed"
Type: files; Name: "{app}\{#MyAppExeName}.bak"
Type: filesandordirs; Name: "{app}\.update_backup"

[Run]
; 交互式安装：提供默认勾选的立即运行选项
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent
; 静默覆盖升级（如应用内在线更新 /VERYSILENT）：装完自动拉起新版（传入 /NOLAUNCH 可禁止）
Filename: "{app}\{#MyAppExeName}"; Flags: nowait skipifnotsilent; Check: ShouldAutoLaunchSilent

[Code]
function HasParam(const ParamName: String): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
  begin
    if CompareText(ParamStr(I), ParamName) = 0 then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

function ShouldAutoLaunchSilent(): Boolean;
begin
  Result := not HasParam('/NOLAUNCH');
end;

procedure StopRunningGuardProcesses();
var
  ResultCode: Integer;
  PsExe: String;
  PsArgs: String;
begin
  PsExe := ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe');
  if not FileExists(PsExe) then
    Exit;

  // 先结束看门狗进程（--watchdog）杜绝拉起复活，再结束主进程
  PsArgs :=
    '-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -Command "' +
    '$list = Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object { $_.Name -ieq ''VpnCampusGuard.exe'' }; ' +
    'foreach ($p in $list) { if ($p.CommandLine -like ''*--watchdog*'') { Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue } }; ' +
    'Start-Sleep -Milliseconds 150; ' +
    'Get-Process -Name VpnCampusGuard -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue; ' +
    'Start-Sleep -Milliseconds 300"';

  Exec(PsExe, PsArgs, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function GetUserDataDir(): String;
var
  UserProfile: String;
begin
  UserProfile := Trim(GetEnv('USERPROFILE'));
  if UserProfile <> '' then
    Result := AddBackslash(UserProfile) + 'VpnCampusGuard'
  else
    Result := '';
end;

procedure RunEmergencyUnlockAndRemoveAutoStart();
var
  DataDir: String;
  UnlockBat: String;
  FileSize: Int64;
  ResultCode: Integer;
  PsExe: String;
  PsArgs: String;
begin
  DataDir := GetUserDataDir();
  PsExe := ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe');
  if (DataDir <> '') and FileExists(PsExe) then
  begin
    UnlockBat := AddBackslash(DataDir) + '应急解除网络锁定.bat';
    if FileExists(UnlockBat) and FileSize64(UnlockBat, FileSize) and (FileSize > 0) then
    begin
      // 应急脚本末尾含 pause，必须重定向标准输入并立即关闭以跳过 pause，同时施加 15 秒硬超时防卸载卡死
      PsArgs :=
        '-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -Command "' +
        '$dir = Join-Path $env:USERPROFILE ''VpnCampusGuard''; ' +
        '$bat = Join-Path $dir ([string]([char[]]@(0x5E94,0x6025,0x89E3,0x9664,0x7F51,0x7EDC,0x9501,0x5B9A)) + ''.bat''); ' +
        'if (Test-Path -LiteralPath $bat) { ' +
        '$psi = [Diagnostics.ProcessStartInfo]::new((Join-Path $env:SystemRoot ''System32\cmd.exe'')); ' +
        '$psi.Arguments = ''/d /c call "'' + $bat + ''"''; ' +
        '$psi.WorkingDirectory = $dir; ' +
        '$psi.UseShellExecute = $false; ' +
        '$psi.CreateNoWindow = $true; ' +
        '$psi.RedirectStandardInput = $true; ' +
        '$proc = [Diagnostics.Process]::Start($psi); ' +
        'if ($null -ne $proc) { ' +
        'try { $proc.StandardInput.WriteLine(); $proc.StandardInput.Close(); if (-not $proc.WaitForExit(15000)) { try { $proc.Kill() } catch {} } } finally { $proc.Dispose() } ' +
        '} }"';
      Exec(PsExe, PsArgs, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    end;
  end;

  // 静默移除计划任务自启（任务不存在时忽略返回码）
  Exec(ExpandConstant('{sys}\schtasks.exe'), '/Delete /TN "VpnCampusGuard_AutoStart" /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopRunningGuardProcesses();
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  MarkerPath: String;
begin
  if CurStep = ssPostInstall then
  begin
    MarkerPath := ExpandConstant('{app}\.installed');
    SaveStringToFile(MarkerPath, 'installed=1' + #13#10, False);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
  Answer: Integer;
begin
  if CurUninstallStep = usUninstall then
  begin
    StopRunningGuardProcesses();
    RunEmergencyUnlockAndRemoveAutoStart();
  end
  else if CurUninstallStep = usPostUninstall then
  begin
    DataDir := GetUserDataDir();
    if (not UninstallSilent()) and (DataDir <> '') and DirExists(DataDir) then
    begin
      Answer := MsgBox(
        '是否同时删除您的个人配置文件与日志？' + #13#10 + #13#10 +
        '目录位置：' + DataDir + #13#10 + #13#10 +
        '选择“否”将保留您的校园网规则与偏好设置，方便日后重新安装时直接沿用。',
        mbConfirmation, MB_YESNO or MB_DEFBUTTON2);
      if Answer = IDYES then
      begin
        DelTree(DataDir, True, True, True);
      end;
    end;
  end;
end;
