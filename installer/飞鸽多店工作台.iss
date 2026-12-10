; 飞鸽多店工作台安装包（Inno Setup 6）。由 tools\publish.ps1 调用：ISCC /DAppVersion=1.0.0 /DSourceDir=... /DOutputDir=...
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\发布\飞鸽多店工作台"
#endif
#ifndef OutputDir
  #define OutputDir "..\发布\installer"
#endif
#define AppName "电潮抖店客服平台"
; 安装目录、程序文件名和安装包文件名沿用旧名，老用户自动更新时原地覆盖，不会多装一份
#define OldName "飞鸽多店工作台"
#define AppExe "飞鸽多店工作台.exe"

[Setup]
AppId={{EADD0E51-B01C-4919-A8C7-E0075B06B1CC}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=店超
DefaultDirName={localappdata}\Programs\{#OldName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=no
DirExistsWarning=no
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename={#OldName}-安装-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
UninstallDisplayIcon={app}\{#AppExe}
SetupLogging=yes
SetupIconFile=..\FeigeWorkbench\Assets\app.ico

[Languages]
Name: "chs"; MessagesFile: "compiler:Default.isl"

; 本机 Inno Setup 没有中文语言包，常用界面文字在这里改成中文
[Messages]
SetupAppTitle=安装
SetupWindowTitle=安装 - %1
WelcomeLabel1=欢迎安装 [name]
WelcomeLabel2=将在电脑上安装 [name/ver]。%n%n建议先关闭正在运行的软件。
WizardSelectDir=选择安装位置
SelectDirDesc=要将 [name] 安装到哪里？
SelectDirLabel3=安装程序会将 [name] 安装到以下文件夹中。
SelectDirBrowseLabel=点「下一步」继续；如需修改安装位置（如装到 D 盘或 E 盘），请点「浏览…」。
DiskSpaceGBLabel=至少需要 [gb] GB 可用磁盘空间。
DiskSpaceMBLabel=至少需要 [mb] MB 可用磁盘空间。
ButtonBrowse=浏览(&B)…
ButtonWizardBrowse=浏览(&R)…
ButtonNewFolder=新建文件夹(&M)
NewFolderName=新建文件夹
ButtonOK=确定
BrowseDialogTitle=选择安装文件夹
BrowseDialogLabel=请在下方列表中选择安装目标文件夹，然后点「确定」。
InvalidPath=请输入包含盘符的完整路径，例如：%n%nD:\电潮抖店客服平台
DiskSpaceWarningTitle=磁盘空间不足
DiskSpaceWarning=安装至少需要 %1 KB 可用空间，但所选磁盘仅剩 %2 KB。%n%n仍要继续安装吗？
DirExistsTitle=文件夹已存在
DirExists=文件夹：%n%n%1%n%n已存在，确定安装到该文件夹吗？
DirDoesntExistTitle=文件夹不存在
DirDoesntExist=文件夹：%n%n%1%n%n不存在，是否立即创建该文件夹？
WizardSelectTasks=选择附加任务
SelectTasksDesc=需要执行哪些附加任务？
SelectTasksLabel2=选择安装 [name] 时要执行的附加任务，然后点「下一步」。
WizardReady=准备安装
ReadyLabel1=已准备好在电脑上安装 [name]。
ReadyLabel2a=检查下方安装设置，点「安装」开始安装，或点「上一步」修改设置。
ReadyLabel2b=点「安装」开始安装。
ReadyMemoDir=安装位置：
ReadyMemoTasks=附加任务：
StatusCreateDirs=正在创建目录…
WizardInstalling=正在安装
InstallingLabel=正在安装 [name]，请稍候…
FinishedHeadingLabel=[name] 安装完成
FinishedLabel=已安装 [name]，可以从桌面或开始菜单打开。
FinishedLabelNoIcons=已安装 [name]。
RunEntryExec=运行 %1
ButtonBack=< 上一步
ButtonNext=下一步 >
ButtonInstall=安装
ButtonFinish=完成
ButtonCancel=取消
ButtonYes=是
ButtonNo=否
ExitSetupTitle=退出安装
ExitSetupMessage=安装还没完成，确定退出吗？
StatusExtractFiles=正在复制文件…
StatusCreateIcons=正在创建快捷方式…
StatusRunProgram=正在完成安装…
ConfirmUninstall=确定要卸载 %1 吗？（登录资料和消息记录会保留在本机）
UninstallStatusLabel=正在卸载 %1，请稍候…
UninstalledAll=%1 已卸载。

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加图标:"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

; 改名前的快捷方式（旧名字）在升级时删掉，换成新名字的
[InstallDelete]
Type: files; Name: "{userdesktop}\{#OldName}.lnk"
Type: filesandordirs; Name: "{userprograms}\{#OldName}"

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\卸载 {#AppName}"; Filename: "{uninstallexe}"
Name: "{userdesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
; 手动安装：完成页可勾选运行
Filename: "{app}\{#AppExe}"; Description: "运行 {#AppName}"; Flags: nowait postinstall skipifsilent
; 自动更新（/VERYSILENT /RESTARTAPP）：装完自动重新打开
Filename: "{app}\{#AppExe}"; Flags: nowait; Check: IsRestartApp

[Code]
const
  WebView2Key = 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';
  WebView2Url = 'https://go.microsoft.com/fwlink/p/?LinkId=2124703';

function IsRestartApp: Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), '/RESTARTAPP') = 0 then Result := True;
end;

function HasWebView2: Boolean;
var
  V: String;
begin
  Result :=
    (RegQueryStringValue(HKLM64, WebView2Key, 'pv', V) and (V <> '') and (V <> '0.0.0.0')) or
    (RegQueryStringValue(HKLM32, WebView2Key, 'pv', V) and (V <> '') and (V <> '0.0.0.0')) or
    (RegQueryStringValue(HKCU, WebView2Key, 'pv', V) and (V <> '') and (V <> '0.0.0.0'));
end;

{ 没有 Edge WebView2 运行时（部分 Windows 10）时，从微软官网下载引导程序静默安装 }
procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  if (CurStep = ssPostInstall) and not HasWebView2 then
  begin
    try
      DownloadTemporaryFile(WebView2Url, 'MicrosoftEdgeWebview2Setup.exe', '', nil);
      Exec(ExpandConstant('{tmp}\MicrosoftEdgeWebview2Setup.exe'), '/silent /install', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    except
      MsgBox('没能自动安装 Microsoft Edge WebView2 运行时，请到微软官网搜索“WebView2 Runtime”下载安装后再运行本软件。', mbInformation, MB_OK);
    end;
  end;
end;
