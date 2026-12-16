#ifndef Payload
  #error Supply /DPayload=... with the self-contained WindowsSetup publish directory
#endif
#if !FileExists(Payload + "\installed.flag")
  #error The installation requires installed.flag for app-local storage
#endif
#if !FileExists(Payload + "\DDMusic.Update.exe")
  #error The installation requires DDMusic.Update.exe
#endif
#define PlayerName "咚咚音乐"
#define PlayerExe PlayerName + ".exe"
#define AppVersion GetFileVersion(Payload + "\" + PlayerExe)

[Setup]
AppId={{CADB4844-952D-4FEB-A151-F95B4AB10B8C}
AppName={#PlayerName}
AppVersion={#AppVersion}
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#PlayerName}
VersionInfoDescription={#PlayerName}安装程序
DefaultDirName={localappdata}\Programs\DDMusic
DisableDirPage=no
DefaultGroupName={#PlayerName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
WizardStyle=modern
SetupIconFile=..\CloudLitePlayer\Assets\app.ico
UninstallDisplayIcon={app}\{#PlayerExe}
UninstallDisplayName={#PlayerName}
#ifdef IsolatedTest
AppMutex=Local\DDMusic_Update_IsolatedTest
#else
AppMutex=Local\DDMusic_SingleInstance_Mutex_v1
#endif
CloseApplications=no
RestartApplications=no
OutputDir=..\artifacts
OutputBaseFilename=DDMusic-Setup-win-x64
Compression=lzma2/fast
SolidCompression=yes
#ifdef IsolatedTest
CreateUninstallRegKey=no
UsePreviousAppDir=no
UsePreviousTasks=no
#endif

[Languages]
Name: "zhcn"; MessagesFile: "compiler:Default.isl"

[LangOptions]
LanguageName=简体中文
LanguageID=$0804
DialogFontName=Microsoft YaHei UI
DialogFontSize=9

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"

[Files]
Source: "{#Payload}\*"; DestDir: "{app}"; Excludes: "Data\*,*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Dirs]
Name: "{app}\Data"; Flags: uninsneveruninstall

#ifndef IsolatedTest
[Icons]
Name: "{userprograms}\{#PlayerName}"; Filename: "{app}\{#PlayerExe}"; WorkingDir: "{app}"
Name: "{userdesktop}\{#PlayerName}"; Filename: "{app}\{#PlayerExe}"; WorkingDir: "{app}"; Tasks: desktopicon
#endif

[Run]
Filename: "{app}\{#PlayerExe}"; WorkingDir: "{app}"; Description: "启动 {#PlayerName}"; Flags: nowait postinstall skipifsilent

[Messages]
SetupAppTitle=安装程序
SetupWindowTitle=安装 %1
UninstallAppTitle=卸载程序
UninstallAppFullTitle=卸载 %1
ConfirmTitle=确认
InformationTitle=提示
ErrorTitle=错误
SetupAppRunningError=请先从系统托盘退出 %1，再点击“确定”继续安装。
UninstallAppRunningError=请先从系统托盘退出 %1，再点击“确定”继续卸载。
ErrorCreatingDir=无法创建目录“%1”，请选择有写入权限的位置。
ExitSetupTitle=退出安装
ExitSetupMessage=安装尚未完成。确定退出吗？
ButtonBack=上一步(&B)
ButtonNext=下一步(&N)
ButtonInstall=安装(&I)
ButtonOK=确定
ButtonCancel=取消
ButtonYes=是(&Y)
ButtonNo=否(&N)
ButtonFinish=完成(&F)
ButtonBrowse=浏览…
ButtonWizardBrowse=浏览…
ButtonNewFolder=新建文件夹
BrowseDialogTitle=选择安装位置
BrowseDialogLabel=选择 {#PlayerName} 的安装目录。
WizardSelectDir=选择安装位置
SelectDirDesc=将 {#PlayerName} 安装到哪里？
SelectDirLabel3=程序、歌单、音源和缓存将保存在同一个安装目录中。
SelectDirBrowseLabel=请选择当前账号可写入的文件夹。用户数据保存在该文件夹下的 Data 目录中，更新时会保留。
DiskSpaceMBLabel=安装至少需要 [mb] MB 可用空间。
DiskSpaceGBLabel=安装至少需要 [gb] GB 可用空间。
DirExistsTitle=文件夹已存在
DirExists=文件夹已存在。是否安装到此位置？%n%n%1%n%n同名程序文件将被替换，Data 文件夹中的数据会保留。
DirDoesntExistTitle=新建文件夹
DirDoesntExist=是否创建文件夹“%1”？
WizardSelectTasks=安装选项
SelectTasksDesc=选择快捷方式
SelectTasksLabel2=安装程序会添加开始菜单快捷方式。你也可以在桌面上创建快捷方式。
WizardReady=准备安装
ReadyLabel1=即将安装 {#PlayerName}
ReadyLabel2a=点击“安装”继续，或返回修改安装位置和选项。
ReadyLabel2b=点击“安装”继续。
ReadyMemoDir=安装位置
ReadyMemoTasks=安装选项
WizardPreparing=正在准备
PreparingDesc=正在检查安装环境…
WizardInstalling=正在安装
InstallingLabel=正在安装 {#PlayerName}，请稍候。
StatusCreateDirs=正在创建文件夹…
StatusExtractFiles=正在写入程序文件…
StatusCreateIcons=正在创建快捷方式…
StatusCreateRegistryEntries=正在注册应用…
StatusSavingUninstall=正在保存卸载信息…
StatusRunProgram=即将完成…
StatusRollback=正在撤销安装…
FinishedHeadingLabel={#PlayerName} 已安装
FinishedLabelNoIcons=歌单、设置和缓存保存在安装目录下的 Data 文件夹中。
FinishedLabel=你可以从开始菜单打开 {#PlayerName}。歌单、设置和缓存保存在安装目录下的 Data 文件夹中。
ClickFinish=点击“完成”退出安装程序。
ConfirmUninstall=确定卸载 %1 吗？%n%n安装目录中的 Data 文件夹会保留，原始音乐文件不会删除。
WizardUninstalling=正在卸载
UninstallStatusLabel=正在卸载 %1，请稍候。
UninstalledAll=%1 已卸载。用户数据已保留。
UninstalledMost=%1 已卸载。部分文件仍在使用，用户数据已保留。
ShutdownBlockReasonInstallingApp=正在安装 %1。
ShutdownBlockReasonUninstallingApp=正在卸载 %1。

[Code]
procedure CurStepChanged(CurStep: TSetupStep);
var
  Updates: String;
begin
  { Even older update helpers restart the player without command-line arguments. }
  if (CurStep = ssPostInstall) and WizardSilent then
  begin
    Updates := ExpandConstant('{app}\Data\Updates');
    if CompareText(ExtractFileDir(ExpandConstant('{src}')), Updates) = 0 then
      SaveStringToFile(Updates + '\restart.flag', '{#AppVersion}', False);
  end;
end;
