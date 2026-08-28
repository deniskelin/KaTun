# AppTun project agent guide

This file is the project-wide source of truth for maintainers and coding agents. It describes the current repository, the boundaries that changes must respect, and the documentation and Git workflow required for every task.

## Project overview

AppTun is a Windows 10/11 x64 desktop application that selectively proxies traffic from configured processes through configured SOCKS5 or HTTP CONNECT servers. It integrates a licensed NetFilter SDK WFP driver without creating a virtual adapter or changing the system route, gateway, adapter DNS, or Windows user proxy.

The project goals are:

- match applications by normalized executable, directory, or regex-derived paths;
- route each enabled rule through its selected server profile;
- proxy TCP and supported UDP/DNS traffic without silently falling back after proxy failure;
- support both a self-contained green directory and an installed application with per-user state;
- keep native driver integration isolated behind a managed contract;
- provide an unpackaged WinUI 3 interface with English and Simplified Chinese resources.
- keep operating-system footprints minimal, explicit, traceable, and removable, with
  user-facing cleanup instructions synchronized with implementation.

Core capabilities and current limitations are documented in the [English project home](README.md), [Simplified Chinese user guide](README.zh-Hans.md), [architecture](docs/ARCHITECTURE.md), [user-interface guide](docs/USER-INTERFACE.md), and [DNS provider catalog](docs/DNS-PROVIDERS.md).

## Architecture

### Module layout

```mermaid
flowchart LR
    UI["AppTun.WinUI<br/>pages, view models, Windows integration"] --> Core["AppTun.Core<br/>configuration, rules, runtime"]
    Core --> Driver["INetFilterAdapter"]
    Driver --> SDK["Licensed NetFilter SDK<br/>nfapi.dll + app_tun_nf.sys"]
    Core --> Proxy["Configured SOCKS5 or HTTP CONNECT server"]
```

`AppTun.WinUI` is the composition root and presentation layer. `AppTun.Core` owns application behavior and must not depend on WinUI. The native SDK is reachable only through `INetFilterAdapter`.

### Key design principles

- Treat the running configuration as an immutable session snapshot. UI edits become active only after the next Stop/Start.
- Treat runtime theme changes as a presentation-only preview: apply them immediately in memory, but persist them only after Stop and an explicit Settings save.
- Fail closed for matched traffic when a proxy or SOCKS5 UDP association fails; do not introduce implicit direct fallback.
- Preserve the bypass boundary for AppTun itself, Loopback, LAN/private, link-local, and multicast traffic.
- Keep UI thread affinity in WinUI dispatch adapters; keep driver, network, persistence, and scanning work asynchronous and cancellable.
- Validate and migrate configuration before use. Save validated snapshots atomically and preserve a `.bak` copy.
- Keep native callbacks rooted until `nf_free` has stopped SDK callback threads, then unregister and wait for the temporary driver service to disappear.
- Never log proxy credentials or full matcher contents in UI lifecycle diagnostics.

## Directory structure

```text
AppTun/
├── src/
│   ├── AppTun.Core/       # Reusable behavior and native boundary
│   └── AppTun.WinUI/      # Unpackaged WinUI 3 application
├── scripts/               # Release build and packaging entry point
├── packaging/             # Green and Inno Setup release definitions
├── .github/workflows/     # CI and tag-driven GitHub Release automation
├── docs/                  # Architecture and behavior references
├── vendor/netfilter/x64/  # External licensed binaries and placement note
├── AppTun.slnx
└── Directory.Build.props
```

Generated `bin/`, `obj/`, and `artifacts/` content, third-party binaries under `vendor/`,
caches, logs, reports, temporary files, and the local `.ai-work/` directory are excluded
from documentation maintenance and must not be treated as source.

### Local AI workspace

`.ai-work/` is the repository-local, Git-ignored workspace for AI investigation notes,
temporary plans, review scratchpads, and other disposable working documents. Agents may
create subdirectories and files there without adding them to Git.

- Never stage `.ai-work/` with `git add -f`.
- Do not make builds, tests, packaging, runtime behavior, or maintained documentation
  depend on anything stored there.
- Move any information required to build, review, maintain, or operate AppTun into the
  appropriate tracked source or documentation file before completing the task.
- Git ignoring is not encryption. Do not store credentials, tokens, private keys, proxy
  passwords, or other secrets in `.ai-work/`.

Major directory guides:

- [English project home](README.md)
- [Simplified Chinese user guide](README.zh-Hans.md)
- [MIT License](LICENSE)
- [Source layout](src/README.md)
- [Core project](src/AppTun.Core/README.md)
- [WinUI project](src/AppTun.WinUI/README.md)
- [Scripts](scripts/README.md)
- [Packaging](packaging/README.md)
- [Documentation center](docs/README.md)

## Core modules and dependencies

| Module | Responsibility | Important dependencies |
|---|---|---|
| `AppTun.Core.Configuration` | Version `8` models, v2-v7 migration, validation, atomic JSON storage, DPAPI secrets, portable transfer, server service | Rules and networking validation |
| `AppTun.Core.Rules` | Ordered rule/matcher evaluation, regex scans, materialization, directory monitoring, rule persistence service | Configuration and runtime editing state |
| `AppTun.Core.Driver` | Managed driver contract, packed native callback table, SDK adapter, service cleanup | Licensed NetFilter SDK and Windows SCM |
| `AppTun.Core.Networking` | SOCKS5, HTTP CONNECT, UDP codec/association, DNS tracking, stream pumps | Configuration models and .NET sockets |
| `AppTun.Core.Runtime` | Start/stop serialization, server/rule snapshots, TCP/UDP routing, DNS policy, retry policy | Configuration, rules, driver, networking, logging |
| `AppTun.Core.Monitoring` | Runtime and host network snapshots, traffic rates | Runtime |
| `AppTun.Core.Logging` | In-memory runtime log and rotating persistent log | Runtime |
| `AppTun.WinUI` | Service composition, pages/view models, dialogs, themes, localization, tray, startup task, single instance | All Core contracts and Windows App SDK |

Do not move Windows UI concepts into Core or call SDK exports outside the driver adapter. When a boundary changes, update both project guides and [architecture](docs/ARCHITECTURE.md).

## Main flows

### Filtering data flow

```mermaid
flowchart TD
    Start["User or sign-in task starts filtering"] --> Load["Load, migrate, and validate config v8"]
    Load --> Materialize["Materialize enabled ordered matchers"]
    Materialize --> Activate["Register driver and install rules"]
    Activate --> Callback{"NetFilter callback"}
    Callback -->|Not matched or bypassed| Direct["Re-inject/direct"]
    Callback -->|Matched TCP| Loopback["Allocate an isolated Loopback listener slot"]
    Loopback --> Connect["Connect through rule's selected server"]
    Callback -->|Matched UDP| Policy{"DNS and UDP policy"}
    Policy --> Direct
    Policy -->|Block| Drop["Do not re-inject"]
    Policy -->|SOCKS5| Relay["Queue through UDP ASSOCIATE"]
```

Stopping first removes driver rules and callbacks, then closes listeners and sessions, unregisters the temporary `app_tun_nf` service, and waits for disappearance. Cleanup failure leaves the runtime in `Faulted`; application shutdown remains retryable instead of disposing the UI around a failed cleanup.

### Configuration flow

```mermaid
flowchart LR
    Disk["data/config.json"] --> Store["ConfigStore"]
    Store --> Migrate["ConfigMigration.ToCurrent"]
    Migrate --> Validate["ConfigValidator"]
    Validate --> Services["Settings, Server, and Rule services"]
    Services --> UI["WinUI view models"]
    UI --> Snapshot["Validated deep-copy save"]
    Snapshot --> Disk
```

Configuration version `8` adds the terminal open mode: follow the Windows default or
explicitly open a new Windows Terminal window without changing that default. Version `7`
added the disabled-by-default terminal system rule and its CMD, Windows PowerShell, and
PowerShell 7 selection. Version `6` introduced the
Settings-owned manual server-test target. Each ordinary rule selects a `ServerId` and
contains ordered matchers with OR semantics; the first matching enabled rule wins. The
terminal system rule is outside that ordering and is captured in the same immutable
Start/Stop snapshot. Server, rule, and settings services update the graph through atomic
read-modify-write transactions. `ConfigStore` instances targeting the same normalized
absolute path share a case-insensitive in-process lock; full and targeted saves validate,
serialize, atomically replace, preserve `.bak`, and clean `.tmp` while holding that lock.
Portable `.apptun` format `4` carries servers, matchers,
rules, UDP/DNS settings, the test target, terminal settings for version-7/8 payloads, and
readable credentials for cross-account portability. Its SHA-256 checksum detects
corruption but does not authenticate the file; version-6 and version-7 format-4 payloads
and format `3` remain importable with safe defaults.

### Application lifecycle

The first process acquires a per-user single-instance mutex and listens for activation
requests. A second process signals the primary instance and exits. Closing while filtering
is active or transitioning hides the window to the notification area. Stop or tray Exit
with active proxy-terminal Jobs first reports their count; cancel leaves filtering and the
process trees running, while confirmation closes the entire Jobs and waits for zero active
processes before driver cleanup. Closing while `Stopped` or `Faulted`, or choosing tray
Exit, otherwise runs the awaited, retryable shutdown path. A per-user elevated Task
Scheduler entry launches `--autostart`, hides the window, applies the saved enabled-rule
scope (including the terminal system rule when selected), and uses bounded retry delays.
Its executable and working directory must still match the current program directory;
moving a green edition requires repairing the task.

## Configuration and sensitive information

`portable.flag` beside the real process executable selects that executable directory as the
state root. This deliberately does not use the .NET single-file extraction directory.
Without the marker,
the state root is `%LOCALAPPDATA%\AppTun`:

| Path or setting | Location | Purpose and sensitivity |
|---|---|---|
| `data/config.json` | State root | Versioned settings; server passwords are DPAPI-protected for the current Windows user |
| `data/config.json.bak` | State root | Previous configuration; treat like the active configuration |
| `data/startup.json` | State root | Machine-local startup scope and retry count |
| `data/window-placement.json` | State root | Machine-local UI state |
| `logs/app.log` | State root | Rotating diagnostics; must not contain credentials or private matcher content |
| `vendor/netfilter/x64/` | Program root | Native runtime files and placement notes |
| `.apptun` export | User-selected | Portable transfer contains readable proxy credentials; store and transmit securely |

The only project-defined environment variable is:

| Name | Required | Purpose | Example placeholder |
|---|---|---|---|
| `APPTUN_NETFILTER_DIR` | No | Overrides the directory containing the licensed x64 `nfapi.dll` and `app_tun_nf.sys` | `C:\path\to\licensed-sdk` |

Do not commit passwords, tokens, keys, cookies, private addresses, exported `.apptun` files, live configs, logs, or unapproved SDK binaries. The two approved runtime files under `vendor/netfilter/x64` are tracked release inputs and must retain their documented SHA-256 hashes. Document environment variables by name and purpose only, with placeholders.

## Local development

### Prerequisites

- Windows 10/11 x64.
- A .NET 8 SDK capable of building `net8.0-windows`.
- The licensed x64 NetFilter SDK files when running filtering.
- Administrator rights for real driver activation.

### Build and run

```powershell
dotnet build AppTun.slnx -c Release
dotnet run --project .\src\AppTun.WinUI\AppTun.WinUI.csproj -c Release
```

The WinUI project is an unpackaged `win-x64` application with a self-contained Windows App SDK dependency. `scripts/publish-release.ps1` creates the green ZIP and, with Inno Setup 6, the installer. GitHub Actions runs CI on pull requests and creates both assets plus SHA-256 checksums for version tags.

> [!NOTE] Verification pending: the code-signing certificate and NetFilter SDK redistribution rights must be confirmed before public release.

## Development and change constraints

- C# uses nullable reference types, implicit usings, latest language version, deterministic builds, and warnings as errors through `Directory.Build.props`.
- Preserve existing asynchronous and cancellation boundaries. Do not block the UI thread on driver, network, file, or scan work.
- Use dependency interfaces at platform boundaries.
- Preserve configuration migration, strict validation, deep-copy session isolation, and atomic writes when changing models.
- Keep XAML visible text in `.resw` resources. Add matching English and Simplified Chinese keys.
- Reuse shared theme brushes and styles when colors or semantic text styles change.
- Do not edit generated output or third-party files as if they were maintained source.
- Any change to behavior, interfaces, configuration, data models, directory structure, dependencies, flow, build, deployment, security, or permissions requires synchronized documentation in the same task.

## Documentation maintenance

All project documentation uses UTF-8 Markdown. Apply these rules:

- The project guide is always `AGENT.md`; a directory guide is always `README.md`.
- Each document has exactly one level-one heading, continuous heading levels, and fenced code blocks with language identifiers.
- Use backticks for code, commands, paths, environment variables, and identifiers.
- Use relative links for repository-internal navigation and update all affected links after moves.
- Use concise Mermaid diagrams only when they make dependencies or flows clearer, and keep them synchronized with code.
- Never record secrets. Mark unverified facts exactly as `> [!NOTE] Verification pending: specific issue`.
- Explain why a component exists, how it runs, and what a change can affect; do not merely repeat filenames.
- Any user-visible behavior, installation or portable-edition behavior, operating-system
  footprint, cleanup procedure, requirement, or limitation change must update both root
  user guides, `README.md` and `README.en.md`, in the same task.

At minimum, every change must check:

- this `AGENT.md`;
- the affected directory `README.md`;
- relevant topic documents under `docs/`.

## Git workflow

1. Inspect the current branch and all staged, unstaged, and untracked files.
2. Treat pre-existing working-tree changes as user work. Do not delete, overwrite, restore, stash, stage, commit, or clean unrelated changes.
3. Create an independent task branch from the safe current state before editing. Prefer `codex/<task-slug>`.
4. Do not implement directly on `main`, `master`, `develop`, or another shared primary branch.
5. Implement in small, traceable stages and keep code, directory documentation, and topic documentation synchronized.
6. Build the affected projects, then verify Markdown structure and relative links.
7. Report changes, impact, checks, failures or omissions, risks, unresolved items, current branch, and proposed target branch.
8. Ask for explicit permission before merge. Without permission, do not merge, rebase onto the target, push a protected branch, delete the task branch, clean the worktree, or mark the task as merged.

If existing work conflicts with a task or a safe branch cannot be created, stop the affected modification and report the blocker instead of risking user data.

## Documentation navigation

- [English project home](README.md)
- [Simplified Chinese user guide](README.zh-Hans.md)
- [MIT License](LICENSE)
- [Documentation center](docs/README.md)
- [Architecture](docs/ARCHITECTURE.md)
- [User interface](docs/USER-INTERFACE.md)
- [DNS provider catalog](docs/DNS-PROVIDERS.md)
- [Source layout](src/README.md)
- [Scripts](scripts/README.md)
- [Packaging](packaging/README.md)
