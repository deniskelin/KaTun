# AppTun.Core

`AppTun.Core` contains application behavior independent of WinUI. It targets `net8.0-windows` and enables unsafe code for the native ABI.

## Responsibilities and internal modules

| Directory | Responsibility | Main consumers |
|---|---|---|
| `Configuration/` | Distribution paths, versioned models, v2-v7 migration to version `8`, validation, storage, transfer, server/settings services | Runtime and WinUI |
| `Driver/` | `INetFilterAdapter`, native callback ownership, NetFilter SDK adapter and Windows driver-service cleanup | Runtime |
| `Logging/` | In-memory/runtime entries and rotating `logs/app.log` persistence | WinUI composition |
| `Monitoring/` | Network/interface snapshots and session traffic-rate calculations | WinUI overview |
| `Networking/` | SOCKS5, HTTP CONNECT, local-proxy ingress, TLS ClientHello SNI parsing, TCP pumps, UDP associations and DNS transaction tracking | Runtime |
| `Rules/` | Ordered matching, optional descendant-process inheritance, regex scan, materialization, draft policy, persistence service and directory monitoring | Runtime and rule UI |
| `Runtime/` | Serialized lifecycle, immutable session snapshot, terminal Job-membership contract, TCP/UDP routing and startup retry policy | WinUI |

## Dependencies and contracts

Core uses .NET Windows APIs but has no WinUI dependency. `INetFilterAdapter` is the sole
driver-facing contract, while `ITerminalProcessTreeService` lets the platform layer launch
and identify Windows Job members without moving Win32 terminal hosting into Core.
`IAppTunSessionService`, `ISettingsService`, `IServerService`, `IRuleService`,
`INetworkMonitorService`, and `ILogService` are the principal service boundaries used by
the UI.

The runtime depends on configuration, rule materialization, networking, and the driver adapter. Only `NetFilterSdkAdapter` loads `nfapi.dll` and manages `app_tun_nf.sys`.

## Configuration and data flow

`AppPaths` derives the program directory from the running process executable rather than
the .NET single-file extraction directory. Configuration, logs, and startup preferences are
stored in `data/` and `logs/` beside `AppTun.exe`; the NetFilter runtime remains below the
same directory. The directory must be writable.

`ConfigStore` reads `data/config.json`, migrates versions `2` through `6` to version `7`,
validates the graph, and writes a deep-copied JSON snapshot atomically with a backup.
Server, rule, and settings mutations run as serialized read-modify-write transactions.
Server credentials are DPAPI-protected locally. Each ordinary rule has an ordered matcher
list and a `ServerId`; the first matching enabled rule selects the server. Version `6`
stores the manual server-test host and port. Version `7` stores the disabled-by-default,
stable-ID terminal system rule and its selected shell flags. Version `8` stores whether
terminal launches follow the Windows default or explicitly open Windows Terminal.

`ConfigTransferService` exports portable format `4`, including the manual test target and
version-8 terminal settings. Exported credentials are readable so the file
works across Windows accounts; the checksum is corruption detection, not authentication.
Version-6 format-4 payloads remain importable with terminal proxy disabled, and version-7
payloads receive the system-default opening mode, as do format `3` and older supported
backups. Import validates size, JSON shape, fields, enums, logical
uniqueness, paths, and server/rule references before a caller saves it.

## Runtime flow

On Start, `AppTunRuntime` migrates and validates a private configuration snapshot,
materializes enabled rules, and activates the adapter without contacting an external test
destination. If the terminal system rule is active, a coarse filter stays installed for
the full Start/Stop cycle; connection-time Job membership chooses that terminal launch's
server before ordinary rule matching. A matched TCP callback receives an isolated one-shot
IPv4 or IPv6 Loopback listener. Normal connections bind that listener to their original
target and selected server; connections to a recognized local static proxy endpoint first
parse the client's HTTP CONNECT or SOCKS5 request and then use its real target with the
selected server. A rule with descendant proxying enabled also applies to descendants of a
matched process, allowing packaged applications to keep their helper executables inside the
same application scope without proxying every process with the same helper runtime. Neither
path uses source-port fallback. Callback uncertainty blocks the connection. For TCP ports
443 and 8443 the accepted socket peeks at the first TLS record, recovers a valid SNI host
name, replays the peeked bytes, and asks the proxy to resolve that name remotely. A
ClientHello may span several handshake records; the reader accumulates them up to a
bounded size. Non-TLS and missing-SNI cases use the original address, and a domain target
that the proxy cannot connect to fails closed instead of retrying that address unless the
rule enables direct fallback. TLS SNI resolution can be disabled in Settings.
UDP is directly re-injected, blocked, DNS-rewritten, or queued through SOCKS5 UDP according
to policy; unknown endpoints and failed SOCKS5 associations remain blocked unless the rule
enables direct fallback. Rule, server, DNS, timeout, and SNI edits reload atomically while
running; active connections retain the policy snapshot they started with.

The startup caller token ends with startup; a separate token owns the running session. The
session service refuses Stop while terminal Jobs remain, so UI shutdown first confirms and
closes every Job and waits for its descendants. Runtime Stop then serializes lifecycle
access, removes rules and callbacks, stops listeners and sessions, removes the driver
service, and publishes `Stopped` only after confirmed cleanup. A cleanup failure publishes
`Faulted` and can be retried by the application shutdown path.

## Environment and usage

`APPTUN_NETFILTER_DIR` optionally overrides the licensed SDK directory. The fallback is
`vendor/netfilter/x64` below the real process executable directory. Filtering also
requires Windows x64, the two licensed files, correct packed ABI sizes, and administrator
rights.

Build:

```powershell
dotnet build .\src\AppTun.Core\AppTun.Core.csproj -c Release
```

## Common changes and risks

- Configuration fields require updates to deep copy, migration, validation, storage/transfer shape, and documentation.
- Driver ABI edits can cause process or kernel instability; keep packing, callback rooting, and deactivation order aligned.
- Network changes must retain cancellation, timeout, half-close, bounded queue, DNS restoration and no-direct-fallback behavior.
- Rule changes must preserve normalized full paths, ordered first-match behavior, disabled-rule exclusion, the non-backtracking/128-regex runtime limit, bounded scans and caches, and immutable active snapshots.
- Runtime lifecycle changes require careful manual Start/Stop and failure-cleanup verification.

Return to the [source guide](../README.md), [architecture](../../docs/ARCHITECTURE.md), or [project agent guide](../../AGENT.md).
