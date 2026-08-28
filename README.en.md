<p align="center">
  <img src="src/AppTun.WinUI/Assets/AppTunLogo.png" alt="AppTun application icon" width="180">
</p>

# AppTun

<p align="center">
  <strong>Per-application proxy routing for Windows</strong>
</p>

<p align="center">
  <a href="README.zh-Hans.md">Simplified Chinese</a> · English
</p>

<p align="center">
  <a href="https://github.com/immosane/AppTun/actions/workflows/ci.yml"><img src="https://github.com/immosane/AppTun/actions/workflows/ci.yml/badge.svg" alt="CI status"></a>
  <a href="https://github.com/immosane/AppTun/releases/latest"><img src="https://img.shields.io/github/v/release/immosane/AppTun?display_name=tag" alt="Latest release"></a>
  <img src="https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?logo=windows" alt="Windows 10 and Windows 11">
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-yellow.svg" alt="MIT License"></a>
</p>

<p align="center">
  <a href="https://github.com/immosane/AppTun/releases/latest"><strong>Download the latest release</strong></a>
  · <a href="#quick-start">Quick start</a>
  · <a href="#documentation-and-development">Documentation</a>
  · <a href="https://github.com/immosane/AppTun/issues">Report an issue</a>
</p>

AppTun is a per-application proxy tool for Windows 10/11 x64. It routes selected programs
through SOCKS5 or HTTP CONNECT proxy servers without changing the Windows system proxy,
system routes, gateway, or adapter DNS. Applications that do not match a rule keep their
original network connection.

## What AppTun is for

- Route only selected applications, such as browsers, download clients, or development tools.
- Assign different proxy servers to different applications.
- Split traffic by process without changing the whole system's network configuration.
- Forward application TCP, supported UDP, and DNS traffic through SOCKS5.
- Prevent matched traffic from silently falling back to a direct connection after proxy failure.

## Why use AppTun

The table describes typical behavior. Exact behavior of other tools depends on their
implementation and configuration.

| Capability | AppTun | Windows system proxy | Typical full-tunnel VPN |
|---|---|---|---|
| Selection scope | Executable, directory, or regex rule | Depends on application support | Usually system routes |
| Unmatched applications | Keep their original connection | May use the system proxy | Usually enter the VPN |
| Different server for each rule | Supported | Not supported | Usually not supported |
| Creates a virtual adapter | No | No | Usually |
| Changes system routes | No | No | Usually |
| SOCKS5 UDP | Supported | Depends on the application | Not applicable |
| Silent direct fallback | Never for matched traffic | Depends on the application | Depends on the implementation |

## Core features

### Application rules and routing

- Match executable files, directories, or regular expressions.
- Configure multiple proxy servers and select a different server for each rule.
- Evaluate rules in order; the first enabled matching rule wins.
- Optionally enable the permanent **Proxy terminals** system rule to proxy
  only AppTun-launched CMD, Windows PowerShell, or PowerShell 7 and their descendants.
- Apply server and rule edits after filtering is stopped and started again.

### Network capabilities

- Use SOCKS5 for TCP, supported UDP, and DNS traffic.
- Use HTTP CONNECT for TCP.
- Select a custom DNS server or a built-in public DNS provider.
- Never silently route matched traffic directly after proxy or SOCKS5 UDP association failure.
- Keep AppTun itself, Loopback, LAN/private, link-local, and multicast traffic direct.

### Windows desktop experience

- Choose between a portable ZIP and an installer.
- Keep AppTun in the system tray and optionally start filtering after Windows sign-in.
- Use Simplified Chinese or English with light, dark, or system themes.
- Migrate, validate, and atomically save configuration while preserving the previous backup.

## Screenshots

### Overview

![AppTun overview showing filtering status, traffic, and active connections](docs/images/apptun-overview.png)

### Server configuration

![AppTun Servers page for configuring SOCKS5 and HTTP CONNECT proxies](docs/images/apptun-servers.png)

### Add a rule

![AppTun add-rule dialog for selecting an application and proxy server](docs/images/apptun-add-rule.png)

## Download and system requirements

Download the latest version from [GitHub Releases](https://github.com/immosane/AppTun/releases/latest).
Each release also includes `SHA256SUMS.txt` for file verification.

| Edition | Download | Best for | Configuration and log location |
|---|---|---|---|
| Portable | `AppTun-version-portable.zip` | No installation, movable folders, or USB drives | Beside `AppTun.exe` |
| Installer | `AppTun-version-setup.exe` | A fixed per-user installation | `%LOCALAPPDATA%\AppTun` |

System requirements:

- Windows 10/11 x64.
- Administrator permission when filtering starts, so the temporary network filtering driver can be activated.
- A working SOCKS5 or HTTP CONNECT server for proxy routing.

For the portable edition, extract the complete folder before running `AppTun.exe`; do not
run the program from inside the ZIP archive. For the installed edition, follow the setup
wizard. Upgrading does not overwrite settings stored under `%LOCALAPPDATA%\AppTun`.

## Quick start

1. Open **Servers** and add a SOCKS5 or HTTP CONNECT proxy server.
2. Select **Test Proxy** to confirm that the server can connect.
3. Open **Rules** and add an executable, directory, or regex rule.
4. Select a proxy server for the rule and enable the rule.
5. Return to Overview and select **Start filtering**.
6. Allow the Windows permission prompt.

If an application delegates network work to helper processes, enable **Proxy helper
processes** in the rule editor. The rule then covers child and deeper descendant processes;
when disabled, only the directly matched process is proxied. This setting is saved per rule
and is disabled by default.

For proxy terminals, enable **Proxy terminals** in Rules. Its inline summary, master switch,
and neutral **Settings** drop-down remain visible. The drop-down edits shell choices and the
open mode, and each selection is saved immediately. While filtering runs, it remains available
for read-only review. After filtering starts, select a server on Overview and open the corresponding
shell. The open mode can follow the Windows default or explicitly use Windows Terminal;
explicit mode does not change the system default. Only the tab opened by AppTun and its
child processes are proxied. Tabs, panes, or windows created manually in Terminal remain
outside the proxy. Stop or Exit reports active proxy-terminal process trees and asks before
closing their terminals and background descendants; cancel keeps them and filtering running.

The theme selector remains available while filtering runs and previews the window, title bar,
and theme resources immediately without writing `config.json`. Stop filtering and choose
**Save settings** to persist the preview. Exiting without saving restores the disk theme on
the next launch.

After filtering starts, applications matched by an enabled rule use the selected proxy.
Other applications keep their original network connection. Closing the AppTun window
while filtering is active hides it in the system tray. To exit completely, stop filtering
or select Exit from the tray menu.

## How it works

```mermaid
flowchart LR
    Matched["Application matching a rule"] --> Filter["AppTun rules and network filtering"]
    Filter --> Proxy["SOCKS5 / HTTP CONNECT"]
    Unmatched["Unmatched application"] --> Direct["Original network connection"]
```

AppTun uses a Windows Filtering Platform (WFP)-compatible NetFilter SDK driver to identify
connections from matched processes and route them to the selected proxy. It does not
create a virtual network adapter or change the system proxy, system routes, gateway, or
adapter DNS. The temporary driver service is removed when filtering stops or AppTun exits
normally.

## Network support and limitations

- AppTun supports Windows 10/11 x64 only.
- HTTP CONNECT supports TCP only. Use a SOCKS5 server with UDP ASSOCIATE for UDP traffic.
- SOCKS5 UDP also depends on the proxy server implementing and allowing UDP ASSOCIATE.
- A filtering session uses the configuration snapshot captured when it starts. Stop and start filtering after editing servers, rules, or settings.
- Proxy terminals have no independent driver state. They are available only inside an
  Overview filtering session whose immutable snapshot includes the terminal system rule.
- Matched traffic never switches automatically to a direct connection after proxy failure.
- When a matched application connects to a recognized local static HTTP or SOCKS5 proxy
  endpoint, AppTun extracts the real destination and forwards it through that rule's
  selected proxy without changing Windows proxy settings. PAC and auto-discovered proxy
  endpoints are not resolved.
- Application rules can opt in to covering descendants of a matched process. When enabled,
  ChatGPT's WebView helpers can follow ChatGPT without proxying every Chromium/WebView
  process on the system; disabled rules cover only the directly matched process.
- Exported `.apptun` files may contain readable proxy passwords. Store and transfer them securely.

## Frequently asked questions

### How is AppTun different from the Windows system proxy?

AppTun selects applications by executable, directory, or regex rule. The Windows system
proxy depends on each application choosing to honor that setting, so behavior can vary.
AppTun does not change the Windows system proxy.

### Does AppTun affect applications without a rule?

No. Applications that do not match a rule keep their original network connection. AppTun
itself and reserved destinations such as LAN addresses also remain direct.

### Does a proxy terminal affect other CMD or PowerShell windows?

No. A dedicated Windows Job identifies the shell opened by AppTun and its descendants;
AppTun does not globally match process names such as `cmd.exe`, `powershell.exe`, or
`go.exe`. Terminals opened from Start, Run, or another application stay outside that Job
unless an ordinary application rule separately matches them.

### Does AppTun support UDP?

Yes, when used with a SOCKS5 server that implements UDP ASSOCIATE. HTTP CONNECT supports
TCP only and cannot forward UDP.

### Does AppTun create a virtual adapter or change system routes?

No. AppTun handles matched connections through a WFP-compatible driver. It does not create
a virtual network adapter or change system routes, the gateway, system proxy, or adapter DNS.

### Why is administrator permission required when filtering starts?

Starting filtering registers and activates a temporary network filtering driver service,
which requires administrator permission. Everyday UI operations do not require AppTun to
run permanently as administrator.

### Does AppTun connect directly if the proxy fails?

No. Matched traffic does not silently fall back to a direct connection after a proxy
connection or SOCKS5 UDP association fails.

### Can different applications use different proxy servers?

Yes. Add multiple servers and select one for each application rule. Rules are evaluated in
order, and the first enabled matching rule wins.

### What is the difference between the portable and installed editions?

Both editions provide the same application features. The portable edition stores
configuration and logs beside the program. The installed edition places the application
under `%LOCALAPPDATA%\Programs\AppTun` and mutable data under `%LOCALAPPDATA%\AppTun`.

### Why must sign-in startup be repaired after moving the portable folder?

The sign-in task stores the absolute path to `AppTun.exe`. After moving the portable
folder, start AppTun from its new location, disable sign-in startup, and enable it again
to remove the old task and register the new path.

### How do I report a problem?

Open a [GitHub issue](https://github.com/immosane/AppTun/issues) and include the AppTun
version, Windows version, proxy type, reproduction steps, and logs with sensitive values
removed. Never publish proxy passwords, private addresses, or exported `.apptun` files.

## System footprint and complete removal

AppTun does not use the registry `Run` key or the Startup folder for sign-in startup. It
also does not change the system proxy, system routes, gateway, or adapter DNS. Its
possible system footprints are:

| Footprint | When created | Location and removal |
|---|---|---|
| Portable program, configuration, and logs | Portable edition | All remain beside `AppTun.exe`; exit and delete the complete directory |
| Installed program | Installed edition | `%LOCALAPPDATA%\Programs\AppTun`; uninstall through Windows Installed apps |
| Installed configuration and logs | Installed edition | `%LOCALAPPDATA%\AppTun`; delete manually after uninstall if settings should not be retained |
| Sign-in startup task | Enabled in Settings | `AppTun Startup ...` in Task Scheduler Library; disable sign-in startup in Settings to remove it |
| Temporary driver service | While filtering | Named `app_tun_nf`; automatically removed after a normal Stop or application exit |
| Shortcuts and uninstall entry | Installed edition | Created by Setup and removed by a normal uninstall |

Each Windows user has at most one sign-in startup task with a stable name, so repeatedly
enabling it does not accumulate new entries. The task stores the absolute path to
`AppTun.exe`, so moving the portable directory leaves the existing task pointed at the
old location. Start AppTun from the new directory, disable sign-in startup, and enable it
again to remove the old task and register the new path under the same task name.

To remove AppTun completely:

1. Stop filtering so the temporary driver service can be removed normally.
2. Disable sign-in startup in Settings to delete the scheduled task.
3. Exit AppTun completely from the notification-area menu.
4. Delete the complete portable directory, or uninstall the installed edition and optionally delete retained configuration and logs under `%LOCALAPPDATA%\AppTun`.

If the program was already deleted, open Windows **Task Scheduler**, select **Task
Scheduler Library**, and manually delete `AppTun Startup ...`. Deleting
`data/startup.json` resets only the startup rule scope and retry count; it does not remove
the Windows scheduled task.

## Documentation and development

| Document | Scope |
|---|---|
| [Documentation center](docs/README.md) | Index of maintained project documentation |
| [Architecture](docs/ARCHITECTURE.md) | Data path, network runtime, configuration, and native driver boundary |
| [User interface](docs/USER-INTERFACE.md) | Pages, workflows, themes, tray behavior, and localization |
| [DNS providers](docs/DNS-PROVIDERS.md) | Built-in DNS catalog and protocol limitations |
| [Source layout](src/README.md) | Responsibilities of the Core and WinUI projects |
| [Build and packaging](packaging/README.md) | Portable ZIP, installer, and release artifacts |

Building from source requires Windows 10/11 x64, the .NET 8 SDK, and the licensed x64
NetFilter SDK files when running real filtering:

```powershell
dotnet build AppTun.slnx -c Release
dotnet run --project .\src\AppTun.WinUI\AppTun.WinUI.csproj -c Release
```

Use [GitHub Issues](https://github.com/immosane/AppTun/issues) to report reproducible
problems or suggest improvements. Changes to behavior, configuration, UI, or distribution
must keep the related English and Simplified Chinese documentation synchronized.

## AI assistance

This project was created with AI assistance and reviewed, integrated, and released by
the project maintainer.

## License

AppTun-owned source code, documentation, and assets are available under the
[MIT License](LICENSE). Third-party components remain subject to their respective licenses.
