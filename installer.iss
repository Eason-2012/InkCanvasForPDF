#ifndef Arch
  ; 未指定架构时默认 x64（Inno Setup GUI 直接编译 / 调试用）；x86、arm64 用命令行 /DArch= 覆盖
  #define Arch "x64"
#endif

#define MyAppName "InkCanvasForPDF"
#define MyAppVersion "v1.0.100.2-Dev"
#define MyAppPublisher "@Eason-2012"
#define MyAppURL "https://github.com/Eason-2012/InkCanvasForPDF"
#define MyAppExeName "InkCanvasForPDF.exe"
#define MyAppAssocName MyAppName + " File"
#define MyAppAssocExt ".myp"
#define MyAppAssocKey StringChange(MyAppAssocName, " ", "") + MyAppAssocExt

[Setup]
; NOTE: The value of AppId uniquely identifies this application. Do not use the same AppId value in installers for other applications.
AppId={{1CFCD324-5CE2-42E6-8A47-C235C9EABD09}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
;AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
DefaultDirName={autopf}\{#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
#if Arch == "x64"
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#elif Arch == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#elif Arch == "x86"
; 32 位程序不进 64 位模式：保证安装器注册表视图与 32 位 app 写入视图一致
ArchitecturesAllowed=x86compatible
#else
#error Arch must be one of: x64 x86 arm64
#endif
ChangesAssociations=yes
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
; Remove the following line to run in administrative install mode (install for all users).
PrivilegesRequired=lowest
; 相对路径基准为脚本所在目录（即项目根目录）
OutputDir=.
OutputBaseFilename=ICPDF_{#Arch}_setup
SolidCompression=yes
WizardStyle=modern dynamic windows11

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "pdfassoc"; Description: "注册 PDF 相关设置项（本步骤不会影响当前默认应用）"; GroupDescription: "附加选项:"
Name: "dotnet10"; Description: "下载并安装 .NET 10 运行时（运行本程序所需）"; GroupDescription: "附加选项:"; Flags: unchecked

[Files]
Source: "bin\Release\net10.0-windows10.0.19041.0\win-{#Arch}\publish\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "bin\Release\net10.0-windows10.0.19041.0\win-{#Arch}\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; NOTE: Don't use "Flags: ignoreversion" on any shared system files
; 覆盖安装保留 Data：本节不登记 Data，安装期也无任何删除逻辑，同 AppId 升级只覆盖已登记文件

[Registry]
Root: HKA; Subkey: "Software\Classes\{#MyAppAssocExt}\OpenWithProgids"; ValueType: string; ValueName: "{#MyAppAssocKey}"; ValueData: ""; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\{#MyAppAssocKey}"; ValueType: string; ValueName: ""; ValueData: "{#MyAppAssocName}"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\{#MyAppAssocKey}\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\{#MyAppExeName},0"
Root: HKA; Subkey: "Software\Classes\{#MyAppAssocKey}\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""
; PDF 关联注册（与运行时 FileAssociationService.Register 写同一组 HKCU 值；不写 UserChoice 与 .pdf 默认值，不影响当前默认应用）
Root: HKA; Subkey: "Software\Classes\InkCanvasForPDF.PDF"; ValueType: string; ValueName: ""; ValueData: "PDF 文档"; Flags: uninsdeletekey; Tasks: pdfassoc
Root: HKA; Subkey: "Software\Classes\InkCanvasForPDF.PDF\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\Resources\pdf.ico"; Tasks: pdfassoc
Root: HKA; Subkey: "Software\Classes\InkCanvasForPDF.PDF\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: pdfassoc
Root: HKA; Subkey: "Software\Classes\.pdf\OpenWithProgids"; ValueType: string; ValueName: "InkCanvasForPDF.PDF"; ValueData: ""; Flags: uninsdeletevalue; Tasks: pdfassoc

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:ProgramOnTheWeb,{#MyAppName}}"; Filename: "{#MyAppURL}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
; 结束页「立即运行本应用」勾框：postinstall 默认勾选（不加 unchecked），点完成时启动；
; skipifsilent 保证 /SILENT /restart=1 与 /VERYSILENT 静默路径不走这里（静默拉起由 CurStepChanged 负责）
Filename: "{app}\{#MyAppExeName}"; Description: "立即运行本应用"; Flags: nowait postinstall skipifsilent

[Code]
var
  AlreadyInstalled: Boolean;
  RestartAfterInstall: Boolean;
  { 持有句柄即持锁（从不关闭），进程退出自动释放 }
  SetupMutexHandle: Cardinal;
  DownloadPage: TDownloadWizardPage;

procedure SleepMs(Milliseconds: Cardinal);
  external 'Sleep@kernel32.dll stdcall';

function CreateMutexInstance(lpMutexAttributes: Integer; bInitialOwner: Integer;
  lpName: String): Cardinal;
  external 'CreateMutexW@kernel32.dll stdcall';

function GetLastWinError: Cardinal;
  external 'GetLastError@kernel32.dll stdcall';

procedure SHChangeNotify(wEventId: Cardinal; uFlags: Cardinal;
  dwItem1: Cardinal; dwItem2: Cardinal);
  external 'SHChangeNotify@shell32.dll stdcall';

{ .NET 10 Desktop Runtime 下载地址与安装包名：按编译期 Arch 宏值取对应架构 }
function GetDotNet10DownloadUrl: String;
begin
  if CompareText('{#Arch}', 'x64') = 0 then
    Result := 'https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe'
  else if CompareText('{#Arch}', 'arm64') = 0 then
    Result := 'https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-arm64.exe'
  else
    Result := 'https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x86.exe';
end;

function GetDotNet10InstallerName: String;
begin
  if CompareText('{#Arch}', 'x64') = 0 then
    Result := 'windowsdesktop-runtime-10.0-win-x64.exe'
  else if CompareText('{#Arch}', 'arm64') = 0 then
    Result := 'windowsdesktop-runtime-10.0-win-arm64.exe'
  else
    Result := 'windowsdesktop-runtime-10.0-win-x86.exe';
end;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), SetupMessage(msgPreparingDesc), nil);
end;

{ 启动：解析 restart 参数 → 检测已安装 → 抢互斥体防多开。
  已安装时由 ShouldSkipPage 跳过全部前向导页直达安装，完成后仍显示结束页（单进程，不换子实例）。 }
function InitializeSetup(): Boolean;
var
  Dir: String;
begin
  Result := True;
  RestartAfterInstall := (ExpandConstant('{param:restart|0}') = '1') or
                         (ExpandConstant('{param:RESTART|0}') = '1');

  // 已安装检测：读卸载注册表 InstallLocation（InitializeSetup 阶段 app 常量尚未初始化，不能用它）
  AlreadyInstalled := RegQueryStringValue(HKCU,
      'Software\Microsoft\Windows\CurrentVersion\Uninstall\{1CFCD324-5CE2-42E6-8A47-C235C9EABD09}_is1',
      'InstallLocation', Dir) and FileExists(AddBackslash(Dir) + '{#MyAppExeName}');

  { 防多开（同名互斥体已存在 = 另一个安装实例正在运行） }
  SetupMutexHandle := CreateMutexInstance(0, 0, 'InkCanvasForPDFSetupMutex');
  if GetLastWinError = 183 then { ERROR_ALREADY_EXISTS }
  begin
    SuppressibleMsgBox('安装程序已在运行，请勿重复启动。', mbError, MB_OK, IDOK);
    Result := False;
  end;
end;

// 向导是否跳过指定页：已安装时跳过全部前页直达安装进度，结束页不跳过（装完照常弹出结束页，含立即运行勾框）；
// 首次安装不跳任何页。/SILENT 下向导页本不显示，此函数无副作用（wpPreparing/wpInstalling
// Inno 不会回调，无需列出）
function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
  if not AlreadyInstalled then
    Exit;
  case PageID of
    wpWelcome, wpLicense, wpPassword, wpInfoBefore, wpSelectDir,
    wpSelectComponents, wpSelectTasks, wpSelectProgramGroup,
    wpReady, wpInfoAfter:
      Result := True;
  end;
end;

{ 等待 InkCanvasForPDF.exe 所有实例退出后才开始写文件（静默/交互都走），上限 60 秒；
  勾选了 dotnet10 时顺带把 .NET 10 运行时安装包下载到 Setup 临时目录（放这里而非 wpReady：
  非首次安装会跳过 wpReady，放这一并覆盖两条路径） }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  I: Integer;
  Rc: Integer;
  Running: Boolean;
begin
  Result := '';
  for I := 1 to 120 do
  begin
    Running := False;
    if Exec(ExpandConstant('{sys}\cmd.exe'),
        '/C "tasklist /NH | findstr /I {#MyAppExeName} >NUL"',
        '', SW_HIDE, ewWaitUntilTerminated, Rc) then
      Running := (Rc = 0);
    if not Running then
      Break;
    SleepMs(500);
  end;
  if Running then
  begin
    Result := '{#MyAppName} 仍在运行，请先退出应用后重试。';
    Exit;
  end;

  { 勾选 .NET 10 运行时：先下载到 Setup 临时目录，ssPostInstall 阶段静默安装 }
  if IsTaskSelected('dotnet10') then
  begin
    Log('Downloading .NET 10 desktop runtime: ' + GetDotNet10DownloadUrl);
    try
      DownloadPage.Clear;
      DownloadPage.Add(GetDotNet10DownloadUrl, GetDotNet10InstallerName, '');
      DownloadPage.Show;
      try
        DownloadPage.Download;
      finally
        DownloadPage.Hide;
      end;
    except
      if DownloadPage.AbortedByUser then
        Result := '.NET 10 运行时下载被取消，安装已中止。'
      else
        Result := Format('下载 .NET 10 运行时失败：%s: %s', [DownloadPage.LastBaseNameOrUrl, GetExceptionMessage]);
    end;
  end;
end;

{ 静默安装已下载到 Setup 临时目录的 .NET 10 运行时安装包：
  管理员模式直接 Exec；非管理员安装模式（本安装器 PrivilegesRequired=lowest）runas 提权；
  安装失败只弹提示不阻断安装流程 }
procedure InstallDotNet10Runtime;
var
  InstallerPath: String;
  ResultCode: Integer;
  LaunchSucceeded: Boolean;
  InstallFailed: Boolean;
begin
  InstallerPath := ExpandConstant('{tmp}\') + GetDotNet10InstallerName;
  if not FileExists(InstallerPath) then
    Exit;
  WizardForm.StatusLabel.Caption := '正在安装 .NET 10 运行时...';
  WizardForm.StatusLabel.Visible := True;
  ResultCode := 0;
  InstallFailed := False;
  if IsAdminInstallMode then
  begin
    LaunchSucceeded := Exec(InstallerPath, '/install /quiet /norestart', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    InstallFailed := (not LaunchSucceeded) or ((ResultCode <> 0) and (ResultCode <> 3010) and (ResultCode <> 1641));
  end
  else
  begin
    { ShellExec 失败时 ResultCode 为 Win32 错误码，成功时不回传子进程退出码，只判是否启动成功 }
    LaunchSucceeded := ShellExec('runas', InstallerPath, '/install /quiet /norestart', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    InstallFailed := not LaunchSucceeded;
  end;
  WizardForm.StatusLabel.Visible := False;
  DeleteFile(InstallerPath);
  if InstallFailed then
    SuppressibleMsgBox(
      Format('未能完成 .NET 10 运行时安装（错误码: %d）。请手动前往 https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0/runtime 下载安装。', [ResultCode]),
      mbError, MB_OK, IDOK);
end;

{ /restart=1 → 仅静默模式装完自动拉起（交互模式由结束页「立即运行本应用」勾框启动，避免重复启动）；
  先装 .NET 运行时再拉起应用，保证拉起时运行时已就绪 }
procedure CurStepChanged(CurStep: TSetupStep);
var
  Rc: Integer;
begin
  if CurStep = ssPostInstall then
  begin
    if IsTaskSelected('dotnet10') then
      InstallDotNet10Runtime;
    if RestartAfterInstall and WizardSilent then
      Exec(ExpandConstant('{app}\{#MyAppExeName}'), '', '', SW_SHOW, ewNoWait, Rc);
  end;
end;

{ 卸载：解绑 .pdf 默认关联（仅当指向本应用）+ 清理自注册 ProgID + 删除整个安装文件夹（含 Data） }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ProgId: String;
  Dummy: Boolean;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    { 1) UserChoice 指向本应用才删除——不动用户其他的默认选择 }
    if RegQueryStringValue(HKCU,
         'Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.pdf\UserChoice',
         'ProgId', ProgId) and (CompareText(ProgId, 'InkCanvasForPDF.PDF') = 0) then
      RegDeleteKeyIncludingSubkeys(HKCU,
        'Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.pdf\UserChoice');

    { 2) HKCU 类 .pdf 默认值指向本应用才删除（否则系统会回落到已删除的 ProgID） }
    if RegQueryStringValue(HKCU, 'Software\Classes\.pdf', '', ProgId) and
       (CompareText(ProgId, 'InkCanvasForPDF.PDF') = 0) then
      RegDeleteValue(HKCU, 'Software\Classes\.pdf', '');

    { 3) 清理本应用运行时自注册的 ProgID 与 .pdf 候选列表项 }
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\InkCanvasForPDF.PDF');
    RegDeleteValue(HKCU, 'Software\Classes\.pdf\OpenWithProgids', 'InkCanvasForPDF.PDF');

    { 4) 通知 Shell 刷新文件图标与打开方式缓存 }
    SHChangeNotify($08000000 {SHCNE_ASSOCCHANGED}, $1000, 0, 0);

    { 5) 删除整个安装文件夹（含 Data、残余文件）；DelTree 返回值忽略，不弹错 }
    Dummy := DelTree(ExpandConstant('{app}'), True, True, True);
  end;
end;
