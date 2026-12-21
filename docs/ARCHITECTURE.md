# AppTun v0.2 architecture

## Data path

For each matched TCP connect request, the NetFilter callback allocates a bounded,
one-shot IPv4 or IPv6 Loopback listener. A normal connection binds it directly to the
original remote endpoint plus the selected server. When the matched application connects
to a recognized local static proxy endpoint, the listener parses the local HTTP CONNECT or
SOCKS5 request, extracts its real destination, and then uses that destination with the
selected server. Application rules that opt in also match a process's descendants by walking
the Windows process ancestry, so an application helper installed outside the package directory
can remain in the same rule scope without matching unrelated instances of that helper.
A connection from an active proxy-terminal Job uses
the server chosen for that terminal launch; otherwise the first matching enabled ordinary
rule selects the server. The rewritten
connection can therefore be accepted in any order without source-port fallback or
cross-connection collision. Listener exhaustion, callback exceptions, missing server
state, and expired accepts block the matched connection. The accepted socket performs
the SOCKS5 or HTTP CONNECT handshake and runs cancellable asynchronous copying in both
directions. EOF half-closes the opposite send side.

For destinations on TCP ports 443 and 8443, the accepted socket first peeks at the initial
TLS record. When the ClientHello carries a valid SNI host name, that name is used for the
upstream SOCKS5 or HTTP CONNECT request so the proxy resolves it remotely; a stale or
locally poisoned address lookup therefore cannot pin the connection to the wrong server.
The peeked bytes are replayed to the upstream stream before normal copying begins. A
ClientHello may span several handshake records; the reader accumulates them up to a
bounded size. Plain TCP, non-TLS traffic, and missing SNI use the original address; a
domain target that the proxy cannot connect to fails closed instead of retrying the
possibly polluted address.

Each session resets lightweight diagnostic counters for blocked TCP connections, blocked
UDP packets, matcher failures, and proxy failures. Logs remain rate-limited on packet
paths and do not contain credentials or full matcher values.

Alongside the flat runtime log, `ConnectionLogService` records structured per-connection
lifecycle entries with process ID, process path, rule, server, target, host name, byte
counters, duration, and outcome (`Active`, `Closed`, `Failed`, `Blocked`,
`DirectFallback`). Records update in place in a bounded 2,000-entry in-memory ring for
the **Connections** page and are mirrored asynchronously to rotating
`logs/connections.jsonl` (10 MiB rotation to `connections.previous.jsonl`). Per-connection
hot-path trace strings were removed from the driver callback, so connection diagnostics no
longer format and scrub log text for every matched connection.

Rule and matcher toggles and edits reload live while filtering runs. `RuleService`
persists the new configuration, then `AppTunRuntime.ReloadAsync` validates it, builds a
new immutable policy snapshot, updates coarse driver rules through
`INetFilterAdapter.UpdateRulesAsync` only when the materialized rule set or UDP filter
flag changed, and swaps the snapshot atomically. Active connections keep the policy they
started with. Rule, server, DNS-policy, timeout, and TLS SNI edits reload through the
same validated live path (via `RuleService`, `ServerService`, and Settings save), all with
rollback to the previous saved configuration and policy on failure. If reload fails, the
previous saved configuration and policy are restored so a running session keeps serving
its last valid rules.

`ApplicationMatcher.Enabled` allows individual matchers inside a rule to be disabled
without deleting them. Disabled matchers are skipped by matcher compilation, driver
materialization, and runtime validation. `RuleDefinition.AllowDirectFallback` is disabled
by default: when enabled for a rule and a matched TCP proxy connection fails, the runtime
logs the failure and connects directly to the original destination instead of failing
closed. For SOCKS5 UDP, the same flag makes a failed UDP association fall back to direct
datagrams for that endpoint, including DNS packets, and records the outcome as
`DirectFallback`. `AppConfig.ResolveTlsServerName` (default enabled) controls whether TLS
ports 443/8443 peek the ClientHello and use SNI for the proxy destination; disabling it
keeps the original destination IP. While filtering runs, the local proxy endpoint catalog
is refreshed immediately after Start and every 15 seconds afterwards; it merges server
loopback profiles, Windows Internet Settings, local PAC files referenced by
`AutoConfigURL`, and loopback `PROXY`/`HTTPS`/`SOCKS` endpoints parsed from remote PAC
documents (fetched at most once per minute with a 3-second timeout). WPAD auto-discovery
is not resolved. Core unit tests live under `tests/AppTun.Core.Tests` and run through
`dotnet test` in CI.

Target UDP sockets remain endpoint-scoped. Direct-policy packets are immediately
re-injected. SOCKS5-policy packets enter a bounded per-endpoint queue backed by one UDP
ASSOCIATE control connection and relay socket; returned datagrams are decoded and
re-injected with their original source endpoint. A failed association remains present
and blocked until the driver reports that endpoint closed. Packets for unknown endpoints
and callback exceptions are also blocked rather than falling back to direct.

Matched-process UDP/53 is evaluated before the ordinary LAN/Loopback bypass. System DNS
preserves the original resolver, while named or Custom providers replace it with a
same-address-family endpoint. A bounded transaction/question map restores the original
resolver as the apparent response source. This feature does not intercept DNS emitted by
the Windows DNS Client service and does not add special handling for TCP DNS, DoH, or DoQ.

## Native boundary

`INetFilterAdapter` is the only driver-facing contract. `NetFilterSdkAdapter` dynamically
loads the exact `nfapi.dll` path, marshals the documented packed C ABI, validates packed
structure sizes, installs full-path or directory-wildcard TCP/UDP rules, and owns all
callback delegates for the session. Because `nf_init` retains `NF_EventHandler*`, the
callback table is copied to explicitly allocated non-moving memory and its delegates stay
rooted until `nf_free` has stopped all SDK callback threads.

`AppPaths` derives the program directory from the real process executable so compressed
single-file extraction below `.net` is never treated as the installation. Configuration,
logs, and startup preferences are stored in `data/` and `logs/` beside `AppTun.exe`; native
driver files remain below the same directory. The program directory must stay writable.
During a running session Windows necessarily has an `app_tun_nf` kernel-driver service.
Each Start registers/starts that service and installs filtering rules. Each Stop first
removes the rules and releases the native callback boundary, closes application listeners
and sessions, then calls the SDK `nf_unRegisterDriver` export and waits for the service
object to disappear. Direct SCM stop/delete remains a fallback. The runtime exposes a
separate `CleaningDriver` state so the responsive UI can distinguish filtering being off
from the Windows kernel service finishing its unload. A later Start performs registration
again automatically. After an abnormal exit, the next process observes a five-second
NetFilter quiescence window before reconnecting and cleans the orphan service on its next
Stop or normal exit.

When the immutable active snapshot includes the terminal system rule, Core installs a
coarse all-process filter for the complete Start/Stop cycle. At each TCP or UDP callback,
the WinUI-owned terminal service opens the connection PID and tests membership against
each active terminal Job with `IsProcessInJob`. A member uses that Job's server before
ordinary application-rule matching; a non-member continues through ordinary matching or
direct reinjection. The coarse filter therefore observes unrelated terminals but does not
proxy them. Mandatory AppTun and local-network bypasses remain higher priority, except that
a matched connection to a recognized local proxy endpoint uses the local-proxy ingress
path. Loopback proxy endpoints are collected from active server profiles, the current
user's Windows Internet Settings, and local or remote PAC documents referenced by
`AutoConfigURL`, without modifying those settings; WPAD automatic discovery is not
resolved by Core. The source revisions define the coarse filter set and are refreshed when
a live rule reload changes it.

Ordinary application rules carry an explicit child-process proxy flag. Direct process-path
matches always take precedence. Only when a process has no direct match does the runtime
walk its Windows parent chain; the nearest matching ancestor may proxy its descendants only
when that rule has opted in. A nearest matching ancestor with the flag disabled stops the
inheritance boundary. This keeps external WebView helpers attached to an opted-in ChatGPT
process within the rule without matching unrelated Chromium/WebView processes globally.

Each terminal launch owns a dedicated Job configured with `KILL_ON_JOB_CLOSE`, and
descendants inherit its membership. In **System default** mode, AppTun creates the selected
shell suspended, assigns it to the Job, and then resumes it. In explicit **Windows
Terminal** mode, AppTun invokes `wt.exe -w new` with a small Windows PowerShell bootstrap.
The bootstrap authenticates over a current-user-only named pipe with a one-time token,
waits until AppTun has assigned it to the Job, and only then starts the selected shell.
`wt.exe` and the Terminal broker are deliberately outside the Job, so tabs, panes, or
windows that the user later creates in Windows Terminal do not join the proxy session.
The service polls the Job's active-process count to retain background children after the
root shell exits and to remove completed sessions.

The WinUI 3 client uses `NavigationView`, native controls, Windows App SDK pickers, and
`ContentDialog`. View models coordinate shared services; pages contain only view
lifecycle and selection plumbing. Runtime state updates are marshalled through a UI
dispatcher, while driver lifecycle and regex scans remain asynchronous. The window uses
Mica where supported and a solid themed fallback elsewhere, with System/Light/Dark
themes supplied by WinUI resources. English and Simplified Chinese `.resw` sets provide
localized UI text, and a saved language override is applied before XAML resources initialize.
Theme changes are a presentation-only exception to the running snapshot boundary: the
window previews them immediately in memory, while persistence remains disabled until the
runtime stops and the user explicitly saves Settings.
The process is single-instance per Windows user. Closing while filtering is active or
transitioning hides the window to the notification area. Stop or Exit with active terminal
Jobs reports their count and requires confirmation; confirmation terminates the Jobs and
waits for all descendants before driver shutdown, while cancellation leaves the active
session untouched. Closing while `Stopped` or `Faulted`, or choosing tray Exit, is delayed
until runtime and driver cleanup complete.

Configuration version 8 adds the terminal opening mode. Version 7 added the terminal
system-rule settings. It is disabled during migration, is identified by a stable system ID
for sign-in startup scope, and remains outside the ordinary ordered-rule list. Version 6
retained the version-5 server/rule model
and added a manual server-test host and port owned by Settings. Version 5 replaced the single legacy proxy and single matcher per rule with
named server profiles plus ordered rules. Each rule selects a `ServerId` and owns an
ordered matcher list with OR semantics; the first enabled matching rule wins. Version 2-4
files receive stable server, rule, and matcher identifiers during migration, version 5
receives the default test target, version 6 receives disabled terminal settings, and
version 7 receives the system-default terminal opening mode. All are validated before an
atomic save. Rule,
server, and settings edits run as storage-locked read-modify-write transactions.
`ConfigStore` instances normalize their absolute `config.json` path and share one
case-insensitive in-process lock per path. Full saves deep-copy the caller graph before
waiting, then migrate, validate, serialize, and atomically replace under that lock; targeted
updates perform read-modify-validate-write under the same lock. Both paths preserve `.bak`
and remove `.tmp` after success, failure, or cancellation. The existing per-user
single-instance coordination is the cross-process boundary.
`RuleMaterializer` supplies coarse executable/directory
filters to the native adapter. If any enabled regex matcher or rule with descendant proxying
needs dynamic evaluation, it
installs an all-process coarse filter and the immutable runtime matcher snapshot rejects
non-matches in the callback. Regex matching uses the non-backtracking engine, a 250 ms
timeout, a 128-matcher configuration limit, first-hit short circuiting, and a bounded
normalized-path cache. UI preview scans are
cancellable, skip reparse points and inaccessible entries, search fixed local disks when
no literal prefix is available, and stop at 5,000 results. Edits become active
immediately through the live policy reload described above. Terminal settings obey the
same validated reload boundary.

`ConfigTransferService` serializes servers, rules, matchers, network settings, the manual
test target, and terminal settings in version-8 payloads. Current portable format v4 is passwordless so it remains usable
across Windows accounts and computers; proxy
credentials are consequently readable in the exported file, while the local internal
configuration continues to use DPAPI. A SHA-256 payload checksum detects corruption but
is not presented as authentication. Legacy PBKDF2-SHA256/AES-256-GCM format-v1 backups
and passwordless format-v3 backups remain readable; v3 receives `example.com:443`, a
version-6 format-v4 payload receives disabled terminal settings, and a version-7 payload
receives the system-default terminal opening mode.
Import rejects missing, duplicate, or unknown
fields and invalid versions, names, enums, endpoints, limits, paths, matchers, references,
and logical duplicates before `ConfigStore` performs an atomic save with a `.bak` copy.

Automatic filtering at sign-in uses a per-user, elevated Task Scheduler entry. Machine-local
startup preferences live in `data/startup.json` and contain the enabled-rule scope plus the
number of retries after the first failure. Retries are serialized and use bounded
5/10/20/30-second backoff. Invalid configuration, missing distribution files, insufficient
privileges, and unsupported platforms fail without retrying. Import retains only startup
rule IDs that still refer to enabled imported rules and requires user attention rather than
silently broadening an empty custom selection to all rules.
Filtering startup itself performs no public CONNECT probe. Manual server testing is
independent, uses the visible unsaved server draft, and reads its destination from
Settings. The startup task remains tied to the current executable and working directory;
a moved directory is reported as needing repair. Shutdown disposal is staged and retryable,
so a failed runtime/driver cleanup does not tear down the tray and pages around it.

The vendor directory contains AppTun's NetFilter runtime files and placement instructions.

Release publishing uses one self-contained, compressed single-file WinUI payload. The
portable ZIP contains the payload and its native runtime files; an explicit allowlist keeps
PDBs, caches, local configuration, and logs out of the package.

## Explicit v0.2 exclusions

There is no TUN/TAP/Wintun, route or DNS manipulation, system proxy mutation, automatic
multi-proxy balancing, IP/domain/port split routing, WSL process-tree guarantee, Windows
service, updater, ARM64 build, or public signing workflow.
TCP DNS, DoH/DoQ, and Fake-IP are also excluded.

Return to the [documentation center](README.md), [Core project guide](../src/AppTun.Core/README.md),
or [project agent guide](../AGENT.md).
