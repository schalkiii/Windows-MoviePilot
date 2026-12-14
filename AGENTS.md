# Windows-MoviePilot

MoviePilot v3 的 Windows 服务管理面板：C# WinForms / WPF，.NET Framework 4.8，单 exe 免安装。
它负责下载便携版依赖（Nginx / Git / Python / uv / tar / ffmpeg / fpcalc）、拉起与守护后端、升级版本、同步前端资源。

## 怎么跑起来

```cmd
rem 编译（需要 VS2022 Build Tools，x64）
msbuild MoviePilot-V3.csproj /p:Configuration=Release /p:Platform="x64" /restore

rem 产物：bin\x64\Release\MoviePilot-V3.exe
MoviePilot-V3.exe                 rem 默认 WPF 控制台
MoviePilot-V3.exe -ui winforms    rem 旧 WinForms 界面
MoviePilot-V3.exe -c start        rem 命令行控制服务（stop / restart / update / autoupdate）
MoviePilot-V3.exe -c selftest     rem 自检，报告写 logs\selftest.txt
MoviePilot-V3.exe -c envcheck     rem 只读体检：组件是否就绪、占多少空间
MoviePilot-V3.exe -c installmedia rem 补装 ffmpeg / fpcalc
MoviePilot-V3.exe -c shot x.png   rem 把界面离屏渲染成 PNG
```

## 技术栈与目录

- .NET Framework 4.8，WPF（`Wpf/ModernShell.cs`，纯代码构建，不用 XAML）+ WinForms（`Form1.cs`、`ConfigForm.cs`）+ `ConsoleBox.cs` 自绘日志控件
- `Services/`：`ProcessProbe.cs`（进程探测，NtQuerySystemInformation）、`ServiceManager.cs`（启停与状态）、`EnvironmentSetup.cs`（下载与解压）、`UpgradeService.cs`（升级与打补丁）、`MirrorService.cs`（GitHub / PyPI 镜像与测速）、`SelfTest.cs`（自检）
- 配置在 `config\app.ini`（key=value），运行时目录 `runtime\`，日志 `logs\`
- 发布：推 `v*` 标签，`.github/workflows/build.yml` 自动构建并创建 GitHub Release

## 约定

- 新增 `.cs` 必须手动加到 `MoviePilot-V3.csproj` 的 `<Compile Include=... />` 列表（非通配）
- 注释写中文，命令与标识符保持英文；不要引入自造缩写
- 状态查询走进程内快通道，不要再 spawn `powershell.exe` 查 WMI
- 改动界面后跑 `-c shot` 出图对比；改动热路径后跑 `-c selftest`，断言必须全绿

## 当前状态（1.3.2）

状态轮询 782 ms → 0.014 ms，每小时子进程 720 → 0；WPF 控制台默认界面，1.3.2 完成状态卡等宽布局、状态色点、内嵌日志面板和复选框样式整理；首次安装组件并发下载，大文件 4 段并发；`install_media_tools` 可跳过 192 MB 媒体工具。1.3.1 起单实例锁和日志管道按安装目录隔离，支持复制目录换端口做并行测试。
下一步方向：首装剩余耗时（Python 362 MB、依赖安装 uv sync）、托盘与配置窗口也迁到 WPF。
