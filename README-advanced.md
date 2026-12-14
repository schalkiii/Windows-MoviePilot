# MoviePilot-V3 详细说明

> 本文档包含运行环境要求、源码编译、配置项说明（config\app.ini）、命令行用法、补丁包说明、升级机制与配置保护、常见问题及杀毒软件误报说明；快速上手请查看主 [README.md](README.md)。

## 运行环境要求

- Windows 10 / 11 64 位（已在 Windows 24H2 验证）
- 必须安装 **.NET Framework 4.8 运行时**（本程序基于 4.8 构建，缺省会无法启动）

### 检测是否已安装 .NET Framework 4.8

PowerShell 窗口执行：

```powershell
(Get-ItemProperty "HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full" -Name Release).Release -ge 528040
```

返回 `True` 表示已安装 4.8（Release 值大于等于 528040）。

或 CMD 窗口执行：

```cmd
reg query "HKLM\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full" /v Release
```

输出中 `Release` 的十六进制值大于等于 `0x528040`（即 528040）即为已安装 4.8。

未安装时请到微软官网下载：

> https://dotnet.microsoft.com/zh-cn/download/dotnet-framework/net48

### 其他说明

- 建议运行到非系统盘（如 D 盘），避免 Program Files 目录的权限问题
- **本程序不是安装包**：`MoviePilot-V3.exe` 是免安装的绿色单文件程序，直接双击即可运行，无需安装向导；请自行创建运行目录（如 `D:\MoviePilot`）并把 exe 放入其中运行，程序会在 exe 同级目录生成 config、runtime、server、mp-web、logs、tmp 等目录
- 首次启动服务时需要联网下载便携版组件（见下文）
- 系统已安装 **fpcalc**（音频指纹）/ **FFmpeg** 时直接复用系统版本；未安装时自动下载便携版部署到 `runtime`，无需手动配置

## 编译（源码构建）

### 环境准备

- Windows 10 / 11 64 位
- **Visual Studio 2022（建议 17.13 及以上，支持 .slnx 解决方案格式）**，安装时勾选「**.NET 桌面开发**」工作负载（内含 .NET Framework 4.8 目标包与 MSBuild）
- 或单独安装 **.NET Framework 4.8 Developer Pack** + **Build Tools for Visual Studio**（MSBuild 命令行构建）

### 命令行编译

```powershell
# 方式一：MSBuild 构建 Release（产物在 bin\Release\）
msbuild MoviePilot-V3.slnx /p:Configuration=Release /restore

# 方式二：dotnet msbuild（等效）
dotnet msbuild MoviePilot-V3.slnx /p:Configuration=Release /restore
```

Debug 构建将 `Configuration` 改为 `Debug`，产物输出到 `bin\` 目录。也可直接用 Visual Studio 打开 `MoviePilot-V3.slnx` 编译。

### 关于打包

- **面板程序为单文件**：`bin\Release\MoviePilot-V3.exe` 无需附带其他文件即可运行
- `app.ico` 与 `config\` 模板（nginx.conf / common.conf）已作为**嵌入资源**编译进 exe：首次运行自动释放到 exe 同级目录（`app.ico`、`config\` 与 exe 平层），已存在时不再释放（保留本地修改）

## 配置项说明（config\app.ini）

面板「配置」对话框修改后自动保存到 `config\app.ini`（UTF-8 无 BOM，key=value 格式），可直接用记事本编辑。

![配置对话框](img/config-window.png)

| 参数 | 默认值 | 说明 | 生效方式 |
|---|---|---|---|
| `nginx_port` | `3000` | 前端访问端口（浏览器访问地址） | **保存即生效**：nginx 运行中自动重载；未运行时下次启动生效 |
| `backend_port` | `3001` | Python 后端 API 端口（nginx 反代目标） | nginx 侧**保存即生效**；**后端需重启服务**才能更换监听端口 |
| `github_token` | （空） | GitHub Token：下载站点资源、访问 GitHub 时携带认证头，可提高请求限额 | **保存即生效**（下次下载时使用） |
| `proxy_type` | `system` | 代理类型：`system`（默认，自动跟随 Windows 系统代理）/ `http`（手动，需填地址端口）/ 空为关闭（socks5 已移除） | **保存即生效**：立即写入 git 全局代理（`git config --global http.proxy`），程序内所有下载同时走代理 |
| `proxy_host` | （空） | 手动 http 代理的 IP 或域名，**只填地址、不要带协议头**，如 `127.0.0.1`（仅 `proxy_type=http` 时使用） | **保存即生效**（同上） |
| `proxy_port` | `0` | 手动 http 代理端口，如 `10809`（**无用户名 / 密码**，不支持认证型代理；仅 `proxy_type=http` 时使用） | **保存即生效**（同上） |
| `shutdown_timeout_sec` | `30` | 停止服务时等待后端优雅退出的秒数，超时强制结束（插件较多时可调大，判断方法见下文「优雅退出」） | **保存即生效**（下次停止服务时使用） |
| `status_monitor_sec` | `5` | 面板服务状态检测间隔（秒，3~600），检测 nginx / Python 进程是否存活（方式见下文「状态监控」） | **需重启面板** |
| `start_minimized_to_tray` | `False` | 启动面板时直接驻留系统托盘（不显示主窗口） | **需重启面板** |
| `auto_update_on_start` | `False` | 面板启动时自动检查官方更新（有新版本自动升级并重启服务） | **需重启面板** |
| `auto_update_periodic` | `False` | 定时检查官方更新：面板运行期间按间隔检查，发现新版自动升级并重启服务（详见下文「定时自动更新」） | **保存即生效** |
| `auto_update_interval_minutes` | `360` | 定时检查间隔（分钟，5~10080），默认 6 小时 | **保存即生效** |
| `last_auto_update_time` | （空） | 上次定时检查的时间，由面板自动写入（用于计算下次检查时间，手工改可提前 / 延后触发） | 保存即生效 |
| `github_mirror` | `auto` | GitHub 加速镜像：`auto`（按测速结果选用）/ `off`（官方直连）/ `gh-proxy` / `ghproxy` / `geekertao`（详见下文「加速镜像」） | **保存即生效**（下次下载 / git 操作时使用） |
| `github_mirror_preferred` | （空） | GitHub 镜像测速结果，由「测速并选择」写入：镜像 id 或 `direct`（直连更快）；`auto` 模式据此决定实际用哪个 | **保存即生效** |
| `pypi_mirror` | `auto` | Python 包镜像：`auto`（按测速结果）/ `off`（官方 PyPI）/ `aliyun` / `huawei` / `tuna` / `tencent` | **保存即生效**（下次安装依赖时使用） |
| `pypi_mirror_preferred` | （空） | Python 包镜像测速结果，由「测速并选择」写入：镜像 id 或 `official`（官方源更快） | **保存即生效** |
| `last_mirror_test_time` | （空） | 上次镜像测速时间（仅用于界面提示） | 保存即生效 |
| `install_media_tools` | `True` | 首次安装时是否下载媒体工具 ffmpeg（约 188 MB）与 fpcalc（约 4 MB）。关掉可少下约 192 MB，之后用 `-c installmedia` 补装 | **保存即生效**（下次环境准备时使用） |
| `force_update_resources` | `True` | 更新时（「立即升级版本」/「代码冲突时点我」）强制更新前端资源与后端认证 / 站点资源：即使版本号相同也重新下载覆盖（官方可能对同一版本号重新发布不同内容，详见下文「资源强制更新」） | 下次「立即升级版本」/「代码冲突时点我」时生效 |
| `auto_start_services` | `False` | 面板启动时自动启动 nginx / Python 服务 | **需重启面板** |
| `run_version` | `MoviePilot-V3` | 运行版本：标准版 `MoviePilot-V3`（默认）/ freethreaded 版 `MoviePilot-V3-T`（Python 免费线程版，详见下文「运行版本」） | **保存即生效**（下次启动服务时使用） |
| `debug_log` | `False` | 调试日志：开启后显示 uv / pip / git 等子进程命令输出的 DEBUG 日志（默认仅显示 INFO / ERROR 主流程日志） | **保存即生效** |
| `prevent_sleep` | `False` | 阻止 Windows 空闲休眠 / 睡眠（面板运行期间生效，退出面板时自动恢复） | **保存即生效** |

> 说明：`nginx_port` / `backend_port` 修改保存时，面板会更新 nginx 配置模板、同步到 nginx 实际加载的 conf\ 目录并自动重载生效（nginx 未运行时下次启动生效）。
>
> **面板修改端口会重载 nginx，后端端口需重启服务后生效**（MP 后端启动时传入后端端口环境变量 `PORT`）。

### 复制目录做隔离测试

要在不影响正式实例的情况下复制一份测试环境，只改 `nginx_port` / `backend_port` 还不够：

1. 复制整个面板目录；复制时排除 `runtime\Nginx\logs\nginx.pid`，避免测试实例拿着旧 pid 去操作正式 Nginx。
2. 测试副本中关闭 `auto_start_services`、`auto_update_on_start`、`auto_update_periodic` 和 `force_update_resources`，避免打开面板就自动起服务、升级代码或覆盖资源。
3. 同步修改 `config\nginx.conf` 与 `runtime\Nginx\conf\nginx.conf` 的监听端口、upstream 端口；也可以先打开一次测试面板，在配置窗口保存端口，让面板自动同步。
4. 如果要启动 Python 后端，还要检查 `server\MoviePilot-V3\config\app.env` 中的数据库和缓存。只换 HTTP 端口不会隔离 PostgreSQL / Redis；测试副本应使用独立数据库（或独立 schema）和独立 Redis db，否则两个后端会操作同一份数据、下载器和定时任务。
5. 1.3.1 起，单实例锁和命令行日志管道按面板所在目录区分。不同目录的面板可以同时打开，测试目录的 `-c` 命令也只把日志送到本目录面板；进程探测按 `runtime` 路径区分，不会把正式实例的 Nginx / Python 当成测试实例进程。

### 运行版本（run_version）

面板支持两套后端运行版本，在配置窗口「运行版本」下拉框中选择：

- **标准版 `MoviePilot-V3`**（默认）：Python 3.14.7 标准解释器
- **freethreaded 版 `MoviePilot-V3-T`**：Python 3.14.7t 免费线程（free-threaded）解释器，移除 GIL 后可充分利用多核 CPU，适合并行下载等场景（首次使用前需准备本机编译环境：VS C++ 工具链 + Rust + PostgreSQL，详见 [freethreaded 版环境准备指南](README-freethreaded.md)）

两版**共用 nginx、端口与前端资源**，但 Python 解释器（`runtime\Python3.14.7t`）、虚拟环境（`runtime\venv_t`）与后端代码目录（`server\MoviePilot-V3-T`）**完全隔离**，站点资源文件（sites.pyd / user.sites.v3.bin）也按版本区分下载，互不干扰。**一次只运行一个版本**（共用端口），切换版本后下次启动服务时自动停止旧版本并启动新版本。

### 优雅退出（shutdown_timeout_sec）

停止服务时，面板会先向后端发送停机信号（Ctrl+Break），等待其优雅收尾（停止定时任务 → 停止插件 → 关闭模块运行时 → 停止消息队列 → 停止事件处理），超过 `shutdown_timeout_sec` 仍未退出才强制结束进程。

**如何判断是否被强制杀死**：查看后端日志 `server\MoviePilot-V3\config\logs\moviepilot.log`，一次完整的停机日志如下（截取自真实日志）：

```text
【INFO】2026-08-29 15:52:34,045 [-] - monitor.py - 未启用插件文件修改监测，无需停止
【INFO】2026-08-29 15:52:34,047 [-] - monitor.py - 定时监控服务已停止
【INFO】2026-08-29 15:52:34,048 [-] - scheduler.py - 定时任务停止完成
【INFO】2026-08-29 15:52:34,050 [-] - transfer.py - 文件整理 worker 与待处理回放线程已关闭
【INFO】2026-08-29 15:52:34,051 [-] - lifecycle.py - 正在停止所有插件...
【INFO】2026-08-29 15:52:34,052 [-] - lifecycle.py - 正在停止所有插件...
【INFO】2026-08-29 15:52:34,053 [-] - lifecycle.py - 正在停止所有插件...
【INFO】2026-08-29 15:52:34,055 [-] - lifecycle.py - 插件停止完成
【INFO】2026-08-29 15:52:34,056 [-] - module_manager.py - 正在关闭模块运行时...
【INFO】2026-08-29 15:52:34,605 [-] - module_manager.py - 模块运行时关闭完成
【INFO】2026-08-29 15:52:34,608 [-] - message.py - 正在停止消息队列...
【INFO】2026-08-29 15:52:34,608 [-] - message.py - 消息队列已停止
【INFO】2026-08-29 15:52:34,606 [-] - events.py - 正在停止事件处理...
【INFO】2026-08-29 15:52:34,606 [-] - events.py - 事件处理停止完成
```

- 如果日志在中间截断（没走到「事件处理停止完成」），说明停机超时、进程被**强制杀死**，部分任务可能未收尾完毕
- 插件越多，停机收尾耗时越长：请根据后端日志中实际输出的停机耗时，把 `shutdown_timeout_sec` 调整到合理值（略大于日志中的停机总耗时），保存后下次停止服务即生效

### 状态监控（status_monitor_sec）

面板上「Nginx / Python」的服务状态由该参数控制检测频率，默认每 5 秒检测一次，可配置范围 3~600 秒。

检测方式：Nginx 读取其安装目录的 `runtime\Nginx\logs\nginx.pid` PID 文件，仅当 PID 文件存在且对应进程仍存活时才显示「运行中」；Python 后端不依赖 PID 文件，通过系统 PowerShell 查询进程命令行特征（可执行文件位于 `runtime\` 便携版目录且命令行包含 `server\app\main.py`）判断，匹配到任一存活进程即视为运行中。两者都不会把系统里其他同名进程误判为服务。

### 关机 / 重启自动收尾

面板检测到 Windows 关机 / 重启时，会**拦截本次关机请求**并在系统关机界面显示「正在停止 MoviePilot 服务并保存配置，请稍候...」提示，随后转入后台执行收尾：停止服务（WMI 查询 + Ctrl+Break 优雅退出，超时强制结束）→ 终止残留的下载 / 命令子进程 → 恢复系统睡眠设置 → 退出进程，系统检测到无阻止者后自动继续关机 / 重启流程。**注销登录不拦截**，直接放行。

- 面板进程已提升**关机优先级**，确保先于 nginx / Python 服务进程收到系统通知，服务进程仍存活时优雅停止链路才能生效
- 收尾日志同时写入面板 `logs\shutdown.log`（追加式，保留最近一次完整链路），面板进程随即退出、日志区内容会丢失，排查问题时请查看该文件

### 代理（proxy_type / proxy_host / proxy_port）

- 配置窗口「代理类型」三选一：
  - **系统代理（默认，`proxy_type=system`）**：自动跟随 Windows 系统代理设置（设置 → 网络和 Internet → 代理）。代理软件（Clash、v2rayN 等）开启「系统代理」后，面板下载、git、后端请求自动全部走代理，**无需在面板填写任何地址**；代理软件切换端口 / 退出后同样自动跟随，无需改动面板配置
  - **http（`proxy_type=http`）**：手动填写 `proxy_host` / `proxy_port`；只填 IP 或域名，**不要写协议头**（不要填 `http://127.0.0.1`，直接填 `127.0.0.1`）；**无用户名 / 密码**（认证型代理无法使用）
  - **关闭（`proxy_type` 留空）**：全部请求直连
- 旧版 `socks5` 配置自动迁移为手动 http 代理（沿用地址 / 端口）；原代理只支持 socks5 时，请改用支持 http 或系统代理的代理软件
- **系统代理识别范围**：读取 Windows「Internet 设置」中的静态代理（支持 `host:port` 与 `http=...;https=...` 多协议写法，按目标协议取对应条目）；仅配置了 socks 条目时 HTTP 客户端无法使用。配置了 PAC 脚本且未启用静态代理时按 PAC 解析：HTTP 下载按实际目标 URL 解析；git / 后端环境变量注入等**无目标 URL** 的场景，以 GitHub 为探测目标解析出一个固定代理使用（PAC 放行 GitHub 则 git 等全部走该代理；PAC 对 GitHub 返回直连则保持直连），故纯 PAC 模式下 git 同样能走代理
- **不要使用 PAC 代理**：PAC 默认规则下，可能把 **nginx.org 等未命中代理规则的域名（或其解析出的 IP）判为直连**；直连流量不经过代理软件，v2rayN 等代理面板**观察不到**这类连接、无法确认是否被代理，若该域名直连不通会导致下载失败。请在代理软件中改用**自动配置系统代理模式**：该模式下所有连接统一经代理软件转发，v2rayN 等代理面板可直观看到每个连接是被代理还是放行直连，便于确认与排查
- **git 的代理**：git 本身不读取 Windows 系统代理，面板**每次使用 git 前**（环境准备 / 检查更新 / 升级 / 保存配置后）把当前代理写入 git 全局配置（`git config --global http.proxy`），关闭或未配置代理时自动清空——系统代理切换后 git 也自动跟随，无需手工操作
- **Python 后端的代理注入**：启动后端时按当前代理向后端进程注入 `HTTP_PROXY` / `HTTPS_PROXY` / `ALL_PROXY` 环境变量（大小写同时注入），requests / httpx 等网络库自动走代理；同时注入 `NO_PROXY` **排除常规局域网地址**：本机回环（localhost、127.0.0.1、::1）与私有网段（10.0.0.0/8、172.16.0.0/12、192.168.0.0/16）及链路本地（169.254.0.0/16），保证后端访问本机与局域网内服务时不会被代理劫持

### 加速镜像（github_mirror / pypi_mirror）

国内直连 GitHub 与 PyPI 经常很慢，面板内置了两类加速镜像，在「配置」窗口的「GitHub 加速」「Python 包加速」两项选择，**默认「自动（用测速结果）」**：

| 类别 | 可选镜像 | 作用范围 |
|---|---|---|
| GitHub 加速 | `gh-proxy`（gh-proxy.com）、`ghproxy`（ghproxy.net）、`geekertao`（ghfile.geekertao.top） | **GitHub 下载**（Git / Python / uv / fpcalc / FFmpeg / 前端 dist.zip / 站点资源 / 面板与后端版本包；nginx 来自 nginx.org，不经镜像）与 **git 操作**（克隆后端代码、拉取官方标签、拉取补丁） |
| Python 包 | `aliyun`（阿里云）、`huawei`（华为云）、`tuna`（清华 TUNA）、`tencent`（腾讯云） | 装依赖时的 **pip**（`PIP_INDEX_URL`）与 **uv**（`UV_DEFAULT_INDEX` / `UV_INDEX_URL`） |

**测速并选择**：点配置窗口右侧的「测速并选择」按钮，面板会对每个候选（**包含「直连 / 官方源」**）发一次真实请求——GitHub 探测官方 raw 上的 `version.py`，Python 包探测 PyPI 索引页——按**首个响应字节的耗时**排序，自动选最快的可用项，并把结果切到「自动」模式。测速结果会显示在弹窗里，点「确定」保存。

几条实际行为（避免踩坑）：

- **直连也可能是最快的**：网络本身通畅时测速会把「直连（官方）」选出来，此时面板不改写任何地址，与不加镜像时完全一致
- **失败自动回落**：下载走镜像失败时自动改用官方直连重试（日志会打印「加速镜像下载失败，改为官方直连重试」）；装依赖走镜像失败时自动清掉镜像变量用官方源再装一次——**镜像挂掉不会导致升级 / 部署失败**
- **git 只用支持 git 的镜像**：三个 GitHub 镜像均支持 `git clone` / `fetch` / `ls-remote`；镜像上 git 失败时同样自动回落官方地址（克隆失败会先清掉半成品目录再重试）
- **不改写 GitHub API**：`api.github.com` 各类接口镜像不支持，始终保持直连
- **与代理的关系**：镜像与代理互相独立。已经能稳定访问 GitHub 的代理环境，建议保持「直连」（测速会自动得出这个结论）；纯镜像环境（无代理）用镜像更稳

### 定时自动更新（auto_update_periodic）

勾选配置窗口的「定时检查MP更新（有更新自动升级并重启服务）」后，面板在运行期间会按「检查间隔」定时检查官方版本：

1. 每 60 秒判断一次是否到点（到点时间 = `last_auto_update_time` + `auto_update_interval_minutes`），到点才真正拉取官方标签比对，避免频繁请求
2. **只有检测到新版本才升级**：升级走与配置窗口「检查MP更新」确认后完全相同的流程（停止服务 → 更新代码与补丁 → 安装依赖 → 同步资源 → 重启服务），已是最新版本时**什么都不做**，不重启服务、不打断正在进行的下载与任务
3. **服务未运行时不升级**：如果 MoviePilot 后端本来就没开（例如你主动停掉了），本次检查只记一条日志并跳过升级——自动流程不会把你停掉的服务重新拉起来
4. **与其它流程互斥**：手动升级、修复运行环境、面板自更新、定时自动更新同一时刻只允许一个，宁可等下一个周期也不会并发改代码
5. **结果可见**：写运行日志，并弹出托盘气泡（面板最小化到托盘时也能看到）；升级成功后右上角「MP 有新版本」提示自动撤销

其它注意点：

- 首次勾选该功能时，会从「当前时刻」开始计时，满一个间隔后才检查，不会刚一勾选就升级
- 上次检查时间持久化在 `config\app.ini`，**面板重启不会重置节奏**；面板关了超过一个间隔再打开，会在启动后第一分钟内补做一次检查
- 检查间隔范围 5 分钟 ~ 7 天（默认 360 分钟 = 6 小时）；配置窗口会显示「下次检查」时间
- 不想让面板常驻时，可用命令行 + Windows 计划任务实现同样的效果，见下节 `-c autoupdate`

## 命令行用法

面板托盘图标右键菜单与命令行均可控制服务，命令行方式适合脚本、计划任务调用：

![托盘右键菜单](img/tray-menu.png)

```cmd
MoviePilot-V3.exe -c start     # 启动服务（首次运行自动准备环境：下载组件、建虚拟环境、同步代码与补丁）
MoviePilot-V3.exe -c stop      # 停止全部服务（优雅退出，超时强制结束）
MoviePilot-V3.exe -c restart   # 重启服务（先确保环境就绪 → 停止 → 启动；纯重启，不检查更新）
MoviePilot-V3.exe -c update   # 升级版本（与配置窗口「立即升级版本」一致：停止 → 更新代码与补丁 → 安装依赖 → 同步前端 → 重启服务）
MoviePilot-V3.exe -c autoupdate   # 检测到官方新版本才升级并重启服务；已是最新版本时直接退出、不重启服务
MoviePilot-V3.exe -c selftest  # 自检：逐段计时状态查询并断言，报告写到 logs\selftest.txt
MoviePilot-V3.exe -c envcheck  # 只读体检：组件是否就绪、各占多少空间，不下载任何东西
MoviePilot-V3.exe -c installmedia   # 补装媒体工具（ffmpeg / fpcalc），不受 install_media_tools 开关影响
MoviePilot-V3.exe -c shot [路径]   # 把界面渲染成 PNG（默认 logs\ui-shot.png），用于文档配图或对比
MoviePilot-V3.exe -ui winforms    # 用旧的 WinForms 界面启动（默认已是 WPF 控制台）
```

- 命令执行日志：面板正在运行时实时显示在面板「运行日志」区；面板未运行时写入 `logs\cmd.log`
- `-c` 后接未知命令、或首个参数不是 `-c` 时，提示支持的命令列表后退出
- **autoupdate 适合做计划任务**：面板不必常驻，配合 Windows 任务计划程序每小时跑一次即可；没有新版本时会立刻退出（不重启服务），有新版本才走完整升级并重启服务
- **restart 特例**：若后端配置 `server\config\app.env` 中设置了 `MOVIEPILOT_AUTO_UPDATE=release/dev`，`-c restart` 将先检查官方更新并升级（等效 Docker 容器重启自动更新），再启动服务
- **面板交互**：托盘图标**左键单击**切换主窗口显示 / 隐藏（右键弹出菜单）；点击「重启服务」前会弹出**二次确认对话框**，防止误操作
- 不带参数直接双击即打开可视化面板

## 界面与性能（1.3.0）

### 界面换成 WPF 控制台

主窗口由 WinForms 换成 WPF（同样是 .NET Framework 4.8，不需要另装运行时）：左侧快捷操作与运行信息、中间三张状态卡（Nginx / Python 后端 / 加速与自动化）、下方虚拟化日志区（4000 条以上不卡）、托盘常驻与设置窗口保持原样。旧界面仍保留，`MoviePilot-V3.exe -ui winforms` 可切回；WPF 在某些受限环境起不来时会自动退回旧界面。

设置窗口仍是原来的 WinForms 配置对话框（内含 GitHub 加速 / Python 包源 / 测速并选择 / 定时检查更新），从新界面侧栏「设置…」进入。

### 状态查询不再起 PowerShell 子进程

旧实现每次状态查询都起一个 `powershell.exe` 跑 `Get-CimInstance Win32_Process`，再借临时文件中转 PID，本机实测 **单次约 780 毫秒**；面板默认每 5 秒查一次，等于每小时约 720 次 × 0.78 秒 ≈ **9.4 分钟的纯等待 + 720 次进程创建**。

新实现全部在进程内完成，三级通道按成本递增：

1. **跟踪表校验**（面板自己启动的后端，或上次探测命中的 PID）：`OpenProcess` + 零等待存活判断 + 可执行文件路径校验，约 **6 微秒**；
2. **整表快照**（`NtQuerySystemInformation`，一次系统调用）：仅在跟踪表为空时使用，本机约 **20 毫秒**，随后把命中的 PID 记入跟踪表；
3. **PowerShell 兜底**：只有"确实有 python 进程但命令行读不到（提权进程）"时才走老通道，正常情况不会触发。

服务处于停止状态时，空结果按 4 秒 → 8 秒 → 16 秒 → 30 秒退避，启动 / 停止 / 手动刷新会立刻清零，所以"后端由外部拉起"最多晚 30 秒被发现。

本机实测（488~528 个进程、装有安全软件）：

| 指标 | 旧实现 | 新实现 |
| --- | --- | --- |
| 单次状态查询 | 781.8 ms | 0.014 ~ 0.077 ms |
| 每小时轮询总耗时（5 秒间隔） | ≈ 563 秒 | ≈ 0.05 秒（运行中）/ 约 1 秒（停止且退避到 30 秒） |
| 每小时新建进程数 | 720 个 powershell.exe | 0 |
| 冷发现（枚举整表，仅状态变化后一次） | 无此概念 | 约 20~40 ms |

`-c selftest` 会在任意机器上复现这张表的测量过程，并断言"自身进程判定存活""命令行能读到""状态行齐全""IsRunning 与 GetStatus 结论一致""组件并发安装生效"等 15 项；返回非 0 退出码表示有失败项。

### 1.2.1 的界面打磨与日志落盘

状态卡补端口、跑起来时把 PID 写进副标题；页脚显示刷新间隔、定时升级状态和最近一次检查时刻；日志区加"打开日志目录"、空日志给提示语；托盘左键单击切换显示/隐藏；标题栏顶部加 2 像素渐变分隔线。

界面日志现在同时写 `logs\panel-日期.log`（毫秒时间戳 + 等级），由 120 毫秒定时器批量刷盘，不逐行 I/O；崩溃或异常退出后能直接翻文件。冷启动到"控制台已就绪"实测 **951 毫秒**，运行 8 秒期间新建子进程 **0 个**。

### 1.2.1 的组件并发安装

旧流程按 Nginx → Git → Python → uv → fpcalc → ffmpeg 顺序逐个下载，六段网络等待相加。这些组件互不依赖，现在最多 3 个同时下，总耗时接近"最慢的一段"；单个失败只写一条日志，下次启动重试。自检里加了一条可复现断言：3 个各 300 毫秒的步骤并发跑，实测 **310 毫秒**。

### 1.2.2 的排障命令与下载透明化

- `MoviePilot-V3.exe -c envcheck`：只读检查 7 个组件是否就绪、各占多少空间，以及后端代码 / 虚拟环境 / 前端资源 / 当前镜像。不下载任何东西，实测 2.2 秒（目录体积扫描有 1.5 秒上限，超时会标注"实际更大"）。
- 下载日志每 2 秒报一次进度（已下载 X / Y MB、百分比、当前速度），结束补一行"体积 / 用时 / 平均速度"。
- 大文件（≥ 8 MB 且服务端支持 Range）改成 4 段并发下载，逐段校验长度后拼接；任一段失败自动退回单连接重下。
- 面板启动时清掉上次异常退出残留的分片文件（实测残留 2 个 → 启动后 0 个）。

本机实测（2026-12-10，上海）：GitHub 官方直连约 **0.60~0.90 MB/s**，4 路并发小样本 0.91 MB/s，uv 19.4 MB 分段下载 22.1 秒（0.9 MB/s）。这台机器的出口带宽约 1 MB/s 就是上限，多开连接不会变快——分段只在"单连接被限速、总量没跑满"的线路上有效。所以下载速度没有承诺提升 100 倍，那需要换线路。

### 1.3.0 的首次安装体积分级

ffmpeg（约 188 MB）和 fpcalc（约 4 MB）只在用转码、指纹识别时才需要。配置项 `install_media_tools` 改成 `False` 后，首次启动会跳过这两个组件并写一行日志说明，少下约 192 MB、少等几分钟；需要时执行 `MoviePilot-V3.exe -c installmedia` 随时补装，`-c envcheck` 也会显示当前是"会下载"还是"已跳过"。

### 1.3.1 的多目录隔离

单实例互斥锁和命令行日志管道改为按面板目录生成名称。复制出的测试目录可以和正式目录同时运行面板，不会提示“已在运行”，也不会把测试命令日志发到正式面板。配合独立端口、pid 文件和数据库 / Redis，可做不影响正式实例的副本验证。

### 1.3.2 的控制台视觉整理

状态卡改为三列等宽布局，窗口拉宽后不再在右侧留下固定宽度空白；Nginx 和 Python 卡片增加服务标识与状态色点，卡片信息用分隔线分层。日志列表放入独立的深色内嵌面板，日志行增加悬停反馈，自动滚动复选框改为 WPF 自绘样式。窗口最小尺寸调整为 1040×680，根布局补齐不透明背景，离屏截图与实际窗口显示一致。

![WPF 界面前后对比](img/console-before-after.png)

### 日志与绘制

日志按批进入界面（WPF 侧 120 毫秒一批、单批最多 600 条），列表用虚拟化容器，滚动与追加都不再逐行重绘；托盘提示与命令行日志管道按安装目录隔离（`MoviePilotV3.PanelLog.<目录标识>`）。

## 补丁包说明（v3-rebase）

面板在克隆 / 更新后端代码后，会自动合入 **v3-rebase 补丁**（cherry-pick 方式，幂等，已应用过的自动跳过），在官方 MoviePilot 基础上补充以下能力：

1. **Web 端重启**：可在 MoviePilot 网页后台直接重启后端服务，无需回到面板操作
2. **认证与站点资源重启下载**：启动后端前按标记重新下载认证 / 站点资源文件（sites.pyd / user.sites.v3.bin），保证资源版本最新
3. **类似 Docker 的重启自动升级**：重启服务时自动检查官方最新标签，有新版本自动升级并重新打补丁，等效于 Docker 容器重启自动更新
4. **补丁增量更新**：启动 / 升级时对比补丁分支远程最新提交时间与本地记录（`last_rebase_patch_time_v3` / `last_rebase_patch_time_t`，按运行版本目录分开记录，切换版本互不污染），有新补丁自动拉取合入
5. **补丁冲突回退**：补丁合入发生冲突时自动清理残留 cherry-pick 状态、强制重建官方 v3 基线并回退到**官方纯净版**运行，不阻塞服务，下次升级再重试

## 升级机制与配置保护

### 升级方式

- **立即升级**：配置窗口点击「立即升级版本」按钮
- **启动时自动升级**：开启配置项「启动时更新版本」（`auto_update_on_start`），面板启动时自动检查并升级
- **定时自动升级**：开启配置项「定时检查MP更新」（`auto_update_periodic`），面板运行期间按间隔检查，有新版本自动升级并重启服务（详见上文「定时自动更新」）
- **命令行升级**：`MoviePilot-V3.exe -c upgrade`（只看是否有新版本再决定是否升级：`-c autoupdate`）

升级流程：停止服务 → 获取官方（jxxghp）最新版本标签并对比本地代码（本地历史包含官方标签即视为已最新）→ 有新版本则从官方拉取标签、重建 v3 分支并重新合入 v3-rebase 补丁 → 更新 Python 依赖 → 同步前端资源 → 重启服务。官方源无版本标签时回退为 `git pull` 更新。

**升级是安全的**：官方最新版本不可用（网络异常、上游强制覆盖等）或升级失败时自动放弃，继续使用当前版本运行，不会中断服务。补丁合入发生冲突时同样自动回退到官方纯净版基线，保证服务可用。

### 资源强制更新（force_update_resources）

更新时强制更新前端资源和后端认证和站点资源（默认勾选，对应 `force_update_resources=True`）控制是否**强制覆盖**：

- **前端资源**（`mp-web\`，各版本共用）：默认按后端 `version.py` 的 `FRONTEND_VERSION` 与 `mp-web\version.txt` 对比，**版本更高才下载覆盖**。注意：官方前端存在**版本号相同、资源内容不同**的情况——同一版本号的发行包可能被重新发布（内容修正 / 重新打包），仅按版本号比较会漏更；勾选后即使版本号相同也会重新下载覆盖，保证拿到最新内容；本地版本高于要求时（自行替换过更高版本前端）不覆盖
- **认证资源**（`sites.cp314-win_amd64.pyd` / `sites.cp314t-win_amd64.pyd`，位于 `server\<运行版本>\app\application\site`，按运行版本区分）：勾选后强制重新下载覆盖
- **站点资源**（同目录 `user.sites.v3.bin`）：勾选后强制重新下载覆盖

强制下载失败时自动恢复原文件并记录日志，不阻塞升级流程（下次更新会重试）。取消勾选则恢复默认行为：前端仅版本更高时下载，认证 / 站点资源仅在缺失或不完整时由启动服务流程补下载。

### 会不会覆盖用户配置

- **面板配置 `config\app.ini`**（端口、代理、Token 等）：位于 exe 同级目录，**不在代码仓库内，升级完全不影响**
- **后端配置 `server\config\app.env`**（后端端口、认证等）：已被代码仓库的 `.gitignore` 忽略，**git 升级不会触碰, 不影响**
- **运行时数据**（`server\config` 下的 logs、cache、cookies、temp、user.db 等）：不参与版本控制，升级不动, 不影响
- **分类配置 `config\category.yaml`**：受面板自动备份保护——停机时、检测到官方新版本升级前都会自动备份到面板 `config\category.yaml`（内容不同才覆盖）；升级成功后若备份含你的修改，会自动恢复覆盖回 `server\config\category.yaml`，修改不丢失
  > **修改方式规范**：`category.yaml` **只允许在 MoviePilot Web 界面中使用官方二级分类策略插件修改**；**不要在面板停止服务后直接编辑源文件 `server\config\category.yaml`**。否则停机期间的手动修改不会被备份捕获（备份反映的是停机前通过 Web 的修改），升级重建分支时将被官方新模板覆盖，修改会丢失
- **未跟踪的残留文件**：升级前自动移出到 `tmp` 目录备份，避免干扰签出

## 常见问题

- **页面 502 / 无法访问**：后端冷启动约需 30~60 秒（初始化数据库、加载插件），稍等片刻刷新即可；也可查看面板日志区的后端启动输出
- **首次下载很慢或失败**：强烈建议先在「配置」中设置好代理与 GitHub Token 再启动服务（国内网络环境几乎必需）
- **端口被占用**：修改 `nginx_port` / `backend_port` 为未占用端口（保存后 nginx 自动重载）
- **排查后端错误（前台运行）**：点击托盘图标右键 →「打开面板目录」，在目录空白处按住 Shift + 鼠标右键 →「在此处打开 PowerShell / 在此处打开 CMD」，输入以下命令，前台运行后端查看报错：

  **标准版 `MoviePilot-V3`**
  ```cmd
  .\runtime\venv\Scripts\python.exe .\server\MoviePilot-V3\app\main.py
  ```

  **freethreaded版 `MoviePilot-V3-T`**
  ```cmd
  .\runtime\venv_t\Scripts\python.exe .\server\MoviePilot-V3-T\app\main.py
  ```

## 关于杀毒软件误报

- **VirScan 多引擎在线扫描全部通过**：本程序未命中任何已知病毒签名
- **VirusTotal 里的Microsoft引擎可能报 `Trojan:Win32/Wacatac.C!ml`，属于误报**：毒名后缀 `!ml` 表示该检测来自 Microsoft 的机器学习引擎——基于文件信誉对未知程序做模型评分，而非命中已知病毒特征库
- **程序向外发送域名的请求**：全部网络请求仅限 **nginx 官网**（下载 [nginx](https://nginx.org/en/download.html)）、**GitHub 官网**（下载 **[Git](https://github.com/git-for-windows/git/releases/tag/v2.55.0.windows.4)**、**[Python](https://github.com/astral-sh/python-build-standalone/releases/tag/20260814)**、**[uv](https://github.com/astral-sh/uv/releases/tag/0.12.5)**、**[Chromaprint fpcalc](https://github.com/acoustid/chromaprint/releases/tag/v1.6.1)**、**[FFmpeg（BtbN 构建）](https://github.com/BtbN/FFmpeg-Builds/releases/tag/latest)**、**[MoviePilot](https://github.com/jxxghp/MoviePilot/releases)**、**[MoviePilot-Frontend](https://github.com/jxxghp/MoviePilot-Frontend)**、**[MoviePilot-Resources](https://github.com/jxxghp/MoviePilot-Resources)**、**[v3-rebase](https://github.com/developer-wlj/MoviePilot/tree/v3-rebase)**）与 **[v3-rebase 国内源](https://gitee.com/vueconfig/MoviePilot/tree/v3-rebase/)**，不包含其他第三方域名；启用加速镜像后会额外访问所选镜像域名（GitHub 加速：gh-proxy.com / ghproxy.net / ghfile.geekertao.top；Python 包：阿里云 / 华为云 / 清华 TUNA / 腾讯云），**默认「直连 / 官方源」时不会访问任何第三方镜像**
- **代码已开源**：完整源码在本仓库，可自行编译复现，也可交给任意 AI 进行代码审查
- **无数字签名证书**：本程序未购买数字签名证书，因此 Windows SmartScreen 与部分杀毒软件可能提示未知发布者；介意者请勿使用，或自行编译源码运行
