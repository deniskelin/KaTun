<p align="center">
  <img src="src/AppTun.WinUI/Assets/AppTunLogo.png" alt="AppTun 应用图标" width="180">
</p>

# AppTun

<p align="center">
  <strong>适用于 Windows 的按应用代理工具</strong>
</p>

<p align="center">
  简体中文 · <a href="README.md">English</a>
</p>

<p align="center">
  <a href="https://github.com/immosane/AppTun/actions/workflows/ci.yml"><img src="https://github.com/immosane/AppTun/actions/workflows/ci.yml/badge.svg" alt="CI 状态"></a>
  <a href="https://github.com/immosane/AppTun/releases/latest"><img src="https://img.shields.io/github/v/release/immosane/AppTun?display_name=tag" alt="最新版本"></a>
  <img src="https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?logo=windows" alt="支持 Windows 10 和 Windows 11">
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-yellow.svg" alt="MIT 许可证"></a>
</p>

<p align="center">
  <a href="https://github.com/immosane/AppTun/releases/latest"><strong>下载最新版本</strong></a>
  · <a href="#快速开始">快速开始</a>
  · <a href="#文档与开发">查看文档</a>
  · <a href="https://github.com/immosane/AppTun/issues">反馈问题</a>
</p>

AppTun 是一款适用于 Windows 10/11 x64 的按应用代理工具。它可以让指定程序通过
SOCKS5 或 HTTP CONNECT 代理连接网络，而不修改 Windows 系统代理、系统路由、网关或
网卡 DNS。未匹配规则的程序保持原有网络连接方式。

## AppTun 适合解决什么问题

- 只让浏览器、下载工具或开发工具等指定应用使用代理。
- 让不同应用分别使用不同的代理服务器。
- 在不改变整个系统网络配置的情况下进行进程级网络分流。
- 使用 SOCKS5 转发应用的 TCP、受支持的 UDP 和 DNS 流量。
- 在代理连接失败时阻止匹配流量静默回退为直连。

## 为什么使用 AppTun

下表描述的是这些工具的典型工作方式；具体行为仍取决于软件及其配置。

| 能力 | AppTun | Windows 系统代理 | 典型全局 VPN |
|---|---|---|---|
| 控制粒度 | 按程序、目录或正则规则 | 取决于应用是否遵循系统代理 | 通常按系统路由 |
| 未匹配应用 | 保持原有连接 | 可能使用系统代理 | 通常进入 VPN |
| 每条规则选择不同服务器 | 支持 | 不支持 | 通常不支持 |
| 创建虚拟网卡 | 不创建 | 不创建 | 通常会创建 |
| 修改系统路由 | 不修改 | 不修改 | 通常会修改 |
| SOCKS5 UDP | 支持 | 取决于应用 | 不适用 |
| 代理失败后静默直连 | 不会 | 取决于应用 | 取决于实现 |

## 核心功能

### 应用规则与分流

- 按可执行文件、目录或正则表达式匹配应用。
- 配置多个代理服务器，并为每条规则选择不同服务器。
- 按规则顺序匹配；第一个匹配且已启用的规则生效。
- 可启用无法删除的“代理终端”系统规则，仅代理从 AppTun 打开的 CMD、
  Windows PowerShell 或 PowerShell 7 及其子进程，不影响其他终端。
- 规则和服务器编辑在下一次停止并重新开始过滤后生效。

### 网络能力

- SOCKS5 支持 TCP、受支持的 UDP 和 DNS 流量。
- HTTP CONNECT 支持 TCP。
- 支持自定义 DNS 和内置的常用公共 DNS。
- 代理或 SOCKS5 UDP 关联失败时，不会让已匹配流量静默直连。
- AppTun 自身、Loopback、局域网/私有地址、链路本地地址和组播流量保持直连。

### Windows 桌面体验

- 提供绿色版和安装版。
- 支持系统托盘和登录 Windows 后自动开始过滤。
- 支持简体中文、英文、浅色、深色和跟随系统主题。
- 配置经过版本迁移、验证和原子保存，并保留上一份配置备份。

## 界面预览

### 概览

![AppTun 概览页，显示过滤状态、流量和活动连接](docs/images/apptun-overview.png)

### 服务器配置

![AppTun 服务器页，配置 SOCKS5 和 HTTP CONNECT 代理](docs/images/apptun-servers.png)

### 新增规则

![AppTun 新增规则窗口，选择应用和代理服务器](docs/images/apptun-add-rule.png)

## 下载与系统要求

从 [GitHub Releases](https://github.com/immosane/AppTun/releases/latest) 下载最新版本。
每个版本同时提供校验文件 `SHA256SUMS.txt`。

| 版本 | 下载文件 | 适合场景 | 配置和日志位置 |
|---|---|---|---|
| 绿色版 | `AppTun-版本号-portable.zip` | 免安装、随目录移动或放在 U 盘 | `AppTun.exe` 所在目录 |
| 安装版 | `AppTun-版本号-setup.exe` | 在当前 Windows 用户下固定安装 | `%LOCALAPPDATA%\AppTun` |

系统要求：

- Windows 10/11 x64。
- 启动过滤时需要管理员权限，以激活临时网络过滤驱动。
- 使用代理功能需要一个可用的 SOCKS5 或 HTTP CONNECT 服务器。

绿色版需要先解压完整文件夹，再运行 `AppTun.exe`；请勿直接在 ZIP 压缩包内运行。
安装版按照安装向导完成安装。升级安装版不会覆盖 `%LOCALAPPDATA%\AppTun` 中的设置。

## 快速开始

1. 打开 **服务器** 页面，添加 SOCKS5 或 HTTP CONNECT 代理服务器。
2. 使用 **测试代理** 确认服务器可以正常连接。
3. 打开 **规则** 页面，添加需要使用代理的程序、目录或正则规则。
4. 为规则选择代理服务器，然后启用规则。
5. 返回概览页，选择 **开始过滤**。
6. Windows 显示权限提示时选择允许。

如果应用把网络工作交给辅助进程，可在规则编辑窗口打开“代理辅助进程”。开启后，
该规则会覆盖匹配进程的子进程和更深层后代；关闭时只代理直接匹配的进程。此选项
按规则单独保存，默认关闭。

如果需要代理终端，可在 **规则** 中启用“代理终端”；卡片会同行显示原理摘要、主开关
和带下拉箭头的“设置”按钮。下拉面板可选择 Shell 与打开方式，点击选项后立即保存。
代理运行时仍可展开查看当前选项，但需停止过滤后才能修改。
开始过滤后，在概览页选择服务器并打开对应终端。打开方式可以跟随系统默认，也可以
明确选择 Windows Terminal；后者无需修改 Windows 的默认终端。只有 AppTun 打开的
标签页及其子进程使用代理，之后在 Terminal 中手动新建的标签页、窗格或窗口不受代理。
停止过滤或退出时，如仍有代理终端及后台子进程，AppTun 会先显示数量并要求确认关闭；
取消会保持过滤和终端继续运行。

代理运行期间仍可在 **设置** 中切换主题并立即预览窗口、标题栏和主题资源。此时不会
写入 `config.json`；停止过滤后点击“保存设置”才会持久化。未保存就退出时，下次启动
仍使用磁盘中原有的主题。

过滤开始后，匹配已启用规则的程序通过指定代理访问网络，其他程序保持原有连接。
关闭正在过滤的 AppTun 窗口会将程序隐藏到系统托盘。需要完全退出时，请停止过滤或在托盘菜单中选择退出。

## 工作原理

```mermaid
flowchart LR
    Matched["匹配规则的应用"] --> Filter["AppTun 规则与网络过滤"]
    Filter --> Proxy["SOCKS5 / HTTP CONNECT"]
    Unmatched["未匹配的应用"] --> Direct["原有网络连接"]
```

AppTun 使用 Windows Filtering Platform（WFP）兼容的 NetFilter SDK 驱动识别匹配进程的
网络连接，并将匹配流量交给对应的代理服务器。它不创建虚拟网卡，也不修改系统代理、
系统路由、网关或网卡 DNS。停止过滤或正常退出时，临时驱动服务会自动卸载。

## 网络支持与限制

- 仅支持 Windows 10/11 x64。
- HTTP CONNECT 仅支持 TCP；需要 UDP 时请使用支持 UDP ASSOCIATE 的 SOCKS5 服务器。
- SOCKS5 UDP 能否工作还取决于代理服务器是否实现并允许 UDP ASSOCIATE。
- 运行中的过滤使用启动时的配置快照；修改服务器、规则或设置后，需要停止并重新开始过滤。
- 代理终端没有独立的启动状态，只在包含该系统规则的主页过滤会话中可用；运行期间的
  Shell 选择修改同样在下一次停止并重新开始后生效。
- 已匹配流量在代理失败后不会自动切换为直连。
- 对于已匹配程序连接到已识别的本机静态 HTTP/SOCKS5 代理端口，AppTun 会解析其中的真实目标，
  再通过该规则选择的代理转发；不会修改 Windows 系统代理设置。PAC 和自动发现代理不会被解析。
- 应用规则可按规则选择是否覆盖匹配程序的子进程。开启后，ChatGPT 使用的系统目录
  WebView 辅助进程可以随 ChatGPT 一起代理；未开启的规则仍只代理直接匹配的进程，
  不会把所有 Chromium/WebView 进程纳入代理。
- 导出的 `.apptun` 配置可能包含可读取的代理密码，请安全保存和传输。

## 常见问题

### AppTun 和 Windows 系统代理有什么区别？

AppTun 按程序、目录或正则规则选择需要代理的应用。Windows 系统代理则需要应用主动遵循
系统代理设置，因此不同应用的行为可能不同。AppTun 不会修改 Windows 系统代理。

### AppTun 会影响没有配置规则的程序吗？

不会。未匹配规则的程序保持原有网络连接方式；AppTun 自身和局域网等保留范围也不会转发到代理。

### 代理终端会影响系统中其他 CMD 或 PowerShell 吗？

不会。AppTun 使用独立的 Windows 进程 Job 识别自己打开的 Shell 及其子进程，而不是按
`cmd.exe`、`powershell.exe` 或 `go.exe` 的名称全局匹配。从开始菜单、运行窗口或其他软件
打开的终端不会加入该 Job，除非另有普通应用规则匹配它们。

### AppTun 支持 UDP 吗？

支持，但需要使用实现了 UDP ASSOCIATE 的 SOCKS5 服务器。HTTP CONNECT 只支持 TCP，
不能用于转发 UDP。

### AppTun 会创建虚拟网卡或修改系统路由吗？

不会。AppTun 通过 WFP 兼容驱动处理匹配应用的连接，不创建虚拟网卡，也不修改系统路由、
网关、系统代理或网卡 DNS。

### 为什么开始过滤时需要管理员权限？

开始过滤需要注册并激活临时网络过滤驱动服务，因此 Windows 会请求管理员权限。
日常界面操作不需要始终以管理员身份运行。

### 代理服务器失效后会自动直连吗？

不会。匹配流量在代理连接或 SOCKS5 UDP 关联失败后不会静默回退为直连，以避免应用在用户
不知情的情况下绕过代理。

### 能让不同应用使用不同代理服务器吗？

可以。先添加多个服务器，再为每条应用规则分别选择服务器。规则按顺序匹配，第一个匹配且
已启用的规则生效。

### 绿色版和安装版有什么区别？

两者提供相同的应用功能。绿色版将配置和日志保存在程序目录中；安装版将程序安装到
`%LOCALAPPDATA%\Programs\AppTun`，并把可变数据保存在 `%LOCALAPPDATA%\AppTun`。

### 移动绿色版目录后为什么需要重新设置登录启动？

登录启动任务保存的是 `AppTun.exe` 的绝对路径。移动绿色版后，请从新目录启动 AppTun，
先关闭再重新启用登录启动，以删除旧任务并登记新路径。

### 如何报告问题？

请前往 [GitHub Issues](https://github.com/immosane/AppTun/issues) 提交问题，并说明 AppTun
版本、Windows 版本、代理类型、复现步骤和已隐藏敏感信息的日志。请勿公开代理密码、
私有地址或导出的 `.apptun` 文件。

## 系统痕迹与彻底清理

AppTun 不使用注册表 `Run` 项或“启动”文件夹实现登录启动，也不会修改系统代理、系统路由、
网关或网卡 DNS。它可能产生的系统痕迹如下：

| 痕迹 | 产生条件 | 位置和清理方式 |
|---|---|---|
| 绿色版程序、配置和日志 | 使用绿色版 | 全部位于 `AppTun.exe` 所在目录；退出后删除整个目录即可 |
| 安装版程序 | 使用安装版 | `%LOCALAPPDATA%\Programs\AppTun`；通过 Windows“已安装的应用”卸载 |
| 安装版配置和日志 | 使用安装版 | `%LOCALAPPDATA%\AppTun`；卸载后如不保留设置，可手动删除 |
| 登录启动计划任务 | 在设置中启用登录启动 | 任务计划程序库中的 `AppTun Startup ...`；在设置中关闭登录启动即可删除 |
| 临时驱动服务 | 正在过滤 | 名称为 `app_tun_nf`；正常停止过滤或退出时自动卸载 |
| 快捷方式和卸载条目 | 使用安装版 | 由安装程序创建，并在正常卸载时删除 |

每个 Windows 用户只使用一个固定名称的登录启动计划任务，重复启用不会持续创建新任务。
任务保存的是 `AppTun.exe` 的绝对路径，因此移动绿色版目录后，旧任务仍指向原目录。
请在新目录启动 AppTun，先关闭再重新启用登录启动，以删除旧任务并用同一任务名称登记新路径。

要彻底清理 AppTun：

1. 停止过滤，确保临时驱动服务正常卸载。
2. 在设置中关闭登录启动，删除计划任务。
3. 从托盘菜单完全退出 AppTun。
4. 绿色版删除整个程序目录；安装版执行卸载，并按需删除 `%LOCALAPPDATA%\AppTun` 中保留的配置和日志。

如果已经直接删除程序，可打开 Windows **任务计划程序**，在“任务计划程序库”中手动删除
`AppTun Startup ...`。删除 `data/startup.json` 只会重置自动启动的规则范围和重试次数，
不会删除 Windows 计划任务。

## 文档与开发

| 文档 | 内容 |
|---|---|
| [文档中心](docs/README.md) | 项目文档索引 |
| [架构说明](docs/ARCHITECTURE.md) | 数据路径、网络运行时、配置和原生驱动边界 |
| [用户界面](docs/USER-INTERFACE.md) | 页面、交互、主题、托盘和本地化 |
| [DNS 服务商](docs/DNS-PROVIDERS.md) | 内置 DNS 列表和协议限制 |
| [源码结构](src/README.md) | Core 与 WinUI 项目职责 |
| [构建与打包](packaging/README.md) | 绿色版、安装版和发布产物 |

从源码构建需要 Windows 10/11 x64、.NET 8 SDK，以及运行真实过滤功能所需的授权版
NetFilter SDK x64 文件：

```powershell
dotnet build AppTun.slnx -c Release
dotnet run --project .\src\AppTun.WinUI\AppTun.WinUI.csproj -c Release
```

项目欢迎通过 [GitHub Issues](https://github.com/immosane/AppTun/issues) 报告可复现的问题或
提出改进建议。涉及行为、配置、界面或部署的更改需要同步更新相关中英文文档。

## AI 辅助说明

本项目由 AI 辅助生成，并由项目维护者审阅、整合和发布。

## 开源许可证

AppTun 自有的源代码、文档和资源采用 [MIT License](LICENSE) 开源。
项目使用的第三方组件仍分别遵循其各自的许可条款。
