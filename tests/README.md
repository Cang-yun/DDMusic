# 咚咚音乐回归检查

在 Windows 与 .NET 10 SDK 中，从仓库根目录执行。

~~~powershell
dotnet run --project tests/ProtocolChecks/ProtocolChecks.csproj -c Release
dotnet run --project tests/PlaybackChecks/PlaybackChecks.csproj -c Release
dotnet run --project tests/UiChecks/UiChecks.csproj -c Release
dotnet run --project tests/TaskbarChecks/TaskbarChecks.csproj -c Release
~~~

### 音源测速与进程回收

使用单独的 Windows 发布目录，避免正在使用的播放器干扰进程统计。以下命令只用临时歌单和测试脚本，无需导入个人音源、登录账号或连接音乐服务。

~~~powershell
$stage = Join-Path $env:TEMP ("DDMusic-bench-" + [guid]::NewGuid())
dotnet publish CloudLitePlayer/CloudLitePlayer.csproj -c Release -p:PublishProfile=WindowsSetup -o $stage
$exe = Join-Path $stage '咚咚音乐.exe'
1..3 | ForEach-Object { dotnet run --project tests/UiChecks -c Release -- --source-bench $exe }
dotnet run --project tests/UiChecks -c Release -- --source-workers $exe
~~~

每轮先冷启动匹配一首待修复歌曲，同一洛雪脚本下三个平台的搜索延迟分别为 400、300、100 毫秒，只有第三个返回匹配项。随后在同一会话中将另外 12 首切换到第三个平台。取链延迟为 120 毫秒，短音频请求延迟为 50 毫秒。使用实际脚本进程、匹配算法、音频响应检查和 SQLite 写入，以三轮中位数比较。计时不包含原音源失败前的等待及声卡出声时间。

进程测试检查连续调用的全局变量隔离、取消后的应答、前后台并发上限和空闲回收。常规 UiChecks 另外覆盖限流退避、请求合并、取消和恢复。

使用 `dotnet run --project tests/ProtocolChecks -c Release -- --update-live` 只读检查线上正式版。完整更新演练先运行 `.\packaging\Build-Setup.ps1 -IsolatedTest`，再执行 `.\tests\Test-Update.ps1 -Stage "<Build staging 输出目录>" -Compiler "<ISCC.exe 路径>"`。测试使用本地模拟的发布接口，验证 SHA-256 校验、文件完整性、静默覆盖、重启及数据保留。新版本用写入标记后退出的测试程序代替，无需启动真实播放器。

- ProtocolChecks 验证 JS 与 LX 交互、音质参数、请求约束、混合歌单和歌词绑定。
- 歌词检查覆盖多个来源、空结果、无效时间轴、自动匹配、按曲目保存、手动重新匹配及旧请求取消。UiChecks 还检查来源筛选、歌词预览、翻译和缺词时的切换入口。
- PlaybackChecks 使用 BASS 替身验证队列、切歌、预加载、音质和并发重连。
- UiChecks 使用生产 WPF 控件检查多来源曲目区分、播放高亮、重连，以及发现页的音源切换、旧请求取消、结果缓存与到期刷新、完整榜单入口、播放队列、重试和窄窗口布局。
- 本地歌单检查会生成临时 WAV、封面和歌词，验证递归扫描、文件增删、重启恢复、收藏、选取封面、移除文件夹和 BASS 无声解码定位。可用 `dotnet run --project tests/UiChecks -c Release -- --folder-preview artifacts` 导出两种窗口宽度的歌单页以及封面选择、播放页和缓存设置的界面图。
- 播放页检查通过实际 WPF 事件验证房子按钮和鼠标返回键只收起播放页。要额外验证独立桌面歌词窗口，可将 UiChecks 的编译输出复制到系统临时目录中以 `DDMusic-` 开头的全新子目录，创建空文件 `installed.flag`，在该子目录执行 `dotnet UiChecks.dll --desktop-lyrics-check`。这项检查会在该目录写入测试设置并验证开关和鼠标穿透。
- TaskbarChecks 使用真实 Windows 桌面和 DWM 验证任务栏预览及资源释放。

可选的实网检查只生成二维码，并验证 B 站搜索、音轨、BASS 解码与定位。账号扫码确认需要手动操作。

~~~powershell
dotnet run --project tests/ProtocolChecks/ProtocolChecks.csproj -c Release -- --live
~~~

使用已安装的程序进行可选的取链和解码检查。运行时自行提供可信的 HTTPS 脚本地址。此项测试要求脚本声明网易云、QQ 音乐、酷狗、酷我、咪咕和汽水六个平台。

~~~powershell
$testSourceUrl = Read-Host '输入测试脚本的 HTTPS 地址'
dotnet run --project tests/ProtocolChecks/ProtocolChecks.csproj -c Release -- --bundle "$env:LOCALAPPDATA\Programs\DDMusic\咚咚音乐.exe" --import-url "$testSourceUrl" --lx-live
~~~

发现页渲染检查使用临时的测试平台声明，加载酷我和 B 站的真实排行榜，输出默认尺寸和窄窗口 PNG。该检查不下载第三方脚本，也不写入用户的设置、播放记录或歌单。

~~~powershell
dotnet run --project tests/UiChecks -c Release -- --home-preview artifacts/home-preview
~~~

验证五个 LX 配套平台的全部 19 个首页榜单及 B 站音乐热榜、分页与曲目元数据（不播放音频）：

~~~powershell
dotnet run --project tests/ProtocolChecks -c Release -- --charts-live
~~~

用《陀飞轮》和《且听风吟》检查歌词源的实网返回与自动回退，或渲染选词窗口。可用 --bundle 指定发布版的脚本进程。

~~~powershell
dotnet run --project tests/ProtocolChecks -c Release -- --lyrics-live
dotnet run --project tests/UiChecks -c Release -- --lyric-preview artifacts/lyric-preview
~~~
