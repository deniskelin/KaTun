# AppTun project guide

AppTun is a Windows 10/11 x64 per-application proxy. A licensed NetFilter WFP driver
identifies connections from matched processes; the runtime relays matched TCP and supported
UDP through the SOCKS5 or HTTP CONNECT server of the first matching enabled rule and applies
the configured DNS policy. Everything else stays direct. AppTun does not create a virtual
adapter or change system routes, adapter DNS, or the Windows proxy.

This file is the project-wide guide for maintainers and coding agents. Behavior and design
details live in [architecture](docs/ARCHITECTURE.md),
[user interface](docs/USER-INTERFACE.md), and the [documentation center](docs/README.md).

## Layout

| Path | Contents |
|---|---|
| `src/AppTun.Core` | Configuration, rules, runtime, networking, logging, driver abstraction |
| `src/AppTun.WinUI` | WinUI 3 shell, view models, dialogs, tray, localization, Windows integration |
| `scripts/` | Release packaging entry point |
| `packaging/` | Portable ZIP and Inno Setup definitions |
| `docs/` | Architecture and behavior references |
| `vendor/netfilter/x64/` | Licensed NetFilter runtime files |
| `.ai-work/` | Git-ignored scratch space for AI notes |

## Boundaries

- `AppTun.Core` has no WinUI dependency; the native SDK is reachable only through `INetFilterAdapter`.
- A filtering session uses the configuration snapshot captured at Start. Server and rule edits apply on the next Stop/Start; theme preview is the only in-memory exception.
- Matched traffic fails closed when the proxy or SOCKS5 UDP association fails. Keep AppTun, Loopback, LAN/private, link-local, and multicast traffic direct.
- Keep driver, network, file, and regex work asynchronous and cancellable; keep WinUI dispatch on the UI thread. The build enables nullable reference types and treats warnings as errors.
- Configuration is version 8 with v2-v7 migration. Migrate and validate before use, then save atomically with a `.bak` copy.
- Portable `.apptun` transfer (format 4) intentionally carries readable credentials; its SHA-256 checksum only detects corruption.
- User-visible strings live in `.resw` resources with matching English and Simplified Chinese keys.

## State and secrets

- `portable.flag` beside `AppTun.exe` keeps `data/` and `logs/` in the program directory; otherwise they are under `%LOCALAPPDATA%\AppTun`.
- Never commit secrets, live configuration, logs, or `.apptun` exports, and keep proxy credentials out of logs.
- `.ai-work/` is Git-ignored scratch space: keep build- and review-critical notes in tracked files, don't stage it, and don't put secrets there.

## Build and release

```powershell
dotnet build AppTun.slnx -c Release
dotnet run --project .\src\AppTun.WinUI\AppTun.WinUI.csproj -c Release
```

- Real filtering needs Windows 10/11 x64, the .NET 8 SDK, administrator rights, and the licensed NetFilter files under `vendor/netfilter/x64` (or `APPTUN_NETFILTER_DIR`).
- `scripts/publish-release.ps1 -Version <version>` builds the portable ZIP and, when Inno Setup 6 is installed, the installer.

> [!NOTE] Verification pending: the code-signing certificate and NetFilter SDK redistribution rights must be confirmed before public release.

## Documentation

- User-visible behavior or footprint changes update `README.md`, `README.en.md`, and `README.zh-Hans.md`; boundary changes update `docs/ARCHITECTURE.md`.
- Directory guides are named `README.md`; this project guide stays at `AGENT.md`, with `AGENTS.md` pointing here.
- One H1 per document, continuous heading levels, language-tagged code fences, relative links, and backticks for code and paths.
- `bin/`, `obj/`, `artifacts/`, third-party binaries, caches, and logs are generated output, not source.

## Git

- Check `git status` and the branch before editing, and leave unrelated local changes alone.
- Work on a `codex/<slug>` branch rather than directly on `main`, `master`, or `develop`.
- Build affected projects and check Markdown links before reporting.
- Report what changed, what was checked, and anything left undone. Ask before merging, pushing to a protected branch, or discarding someone else's work.

## Start here

- [English project home](README.md)
- [Documentation center](docs/README.md)
- [Architecture](docs/ARCHITECTURE.md)
- [User interface](docs/USER-INTERFACE.md)
- [Source layout](src/README.md)
- [Packaging](packaging/README.md)
