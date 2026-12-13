# Terminal process-tree proxy design

> Status: implemented on `codex/terminal-process-tree-design`.

This document defines an opt-in terminal proxy feature that routes only terminals
opened by AppTun and their descendant processes. It replaces the former
environment-variable-only CMD and PowerShell launch commands. Terminals opened from
the Start menu, Run dialog, Explorer, another application, or an unrelated Windows
Terminal window remain outside the proxy session.

Return to the [documentation center](README.md), [user-interface guide](USER-INTERFACE.md),
or [project agent guide](../AGENT.md).

## Product decisions

- The feature is optional and disabled by default. A user explicitly chooses whether
  to use proxy terminals.
- Rules shows one built-in **Proxy terminals** item. It is a system item:
  it is always present, cannot be deleted, and cannot be reordered among ordinary
  application rules.
- The system item is a single on/off switch. While it is enabled, Overview shows launch
  buttons for CMD, Windows PowerShell, and PowerShell 7 when installed. When it is
  disabled, Overview shows no proxy-terminal card or buttons.
- The terminal proxy has no independent driver lifecycle. It is available only when the
  main Overview filtering session was started with the system item in its immutable rule
  snapshot. It never starts or keeps the driver running by itself.
- Editing the system item while filtering is running affects only the next Stop/Start
  cycle. Overview reflects the active snapshot while running, not a newer saved draft.
- Configurations default to opening proxy terminals in a new Windows Terminal window when
  `wt.exe` is available and automatically fall back to the Windows default terminal when
  `wt.exe` cannot be resolved or fails to initialize; the UI no longer exposes a manual
  opening-mode choice.
- Only the shell instance launched from AppTun and processes descended from that shell
  belong to the proxy session. Matching an executable name or path, such as `cmd.exe`,
  `powershell.exe`, `go.exe`, or `git.exe`, is not sufficient to join the session.
- A proxy-terminal session takes precedence over ordinary user rules for a process that
  is both a member of the session and a match for a normal rule. System bypasses for
  AppTun itself, Loopback, LAN/private, link-local, and multicast traffic remain higher
  priority.
- The former CMD and PowerShell commands that only injected `HTTP_PROXY`, `HTTPS_PROXY`,
  and `ALL_PROXY` have been removed. The old and new launch paths do not coexist.

This feature is called a **terminal process-tree proxy**, not a Windows global proxy. It
does not change Windows proxy settings, adapter configuration, routes, gateways, or DNS.

## Rules experience

The built-in item is presented in Rules because that page owns traffic-selection policy,
but it is not serialized or evaluated as a normal ordered matcher rule. It has no path,
directory, or regular-expression matcher and does not participate in first-match rule
ordering.

The Rules item contains:

- a master **Enable proxy terminals** switch;
- a short process-tree scope summary and tooltip;
- a **System rule** marker and a disabled or absent delete action.

Turning the feature on exposes the Overview launch buttons for CMD, Windows PowerShell, and
installed PowerShell 7; turning it off hides them.

The Rules page explains the behavior without requiring the user to understand Job
Objects or driver filters. The visible copy follows.

### UI copy

**Proxy terminals**

> Only terminals opened from Overview and their child processes use the proxy.

Tooltip:

> Proxies only terminals opened from AppTun Overview and their child processes; other
> terminals are unaffected.

The **System rule** badge means the item cannot be deleted or reordered, and changes made
while running apply after the next Stop/Start.

## Overview experience

While stopped, Overview derives terminal visibility from the saved system item. While
running, it derives both visibility and behavior from the immutable active snapshot:

| System-item and runtime state | Overview behavior |
|---|---|
| System item disabled | Hide the proxy-terminal card and all terminal buttons |
| Terminal enabled, filtering stopped | Show the launch buttons disabled with **Start filtering first** guidance |
| Terminal enabled in the active running snapshot | Enable the launch buttons for installed shells |
| Terminal disabled in a draft changed while running | Keep the active snapshot's buttons until the next Stop/Start cycle |
| PowerShell 7 not installed | Hide its launch button |

Each opened tab receives the visible title **AppTun Proxy** and a short startup banner
stating that the proxy applies to that tab's process tree. Overview
shows the number of active proxy-terminal sessions. A new tab created manually from the
Windows Terminal plus button is an ordinary tab and must not be presented as proxied.

## Terminal hosting

**System default** mode creates `cmd.exe`, `powershell.exe`, or `pwsh.exe` directly as the
proxy-session root. Windows then selects the configured console host. This mode has no
Windows Terminal prerequisite.

**Windows Terminal** mode resolves `wt.exe` and requests a new window with `-w new`.
AppTun does not change or depend on the system default terminal setting. It starts a small
Windows PowerShell bootstrap in that window and gives it a random one-time token and named
pipe name. The pipe accepts only the current user. The bootstrap authenticates, waits for
AppTun to assign its process to the session Job, and only then creates the selected shell.
The token and pipe carry no proxy credentials or server details.

Launching `wt.exe` and treating the Terminal process itself as the session identity would
be unsafe because Terminal can route commands through its existing broker. AppTun instead
uses the authenticated bootstrap and its descendants as the Job boundary. `wt.exe`, the
Terminal broker, and other Terminal content stay outside that Job. Therefore a tab, pane,
or window created manually—even from the same visible Terminal window—is not proxied.

## Process identity and launch sequence

Each launch creates an independent terminal session containing:

- an opaque session identifier;
- the selected server identifier;
- a dedicated Windows Job Object handle;
- lifecycle state that contains no command contents or credentials.

In system-default mode, the root shell is created suspended, assigned to its Job, and only
then resumed. In explicit Windows Terminal mode, the bootstrap starts only to perform its
local authenticated handshake; it does not start the selected shell until AppTun confirms
Job assignment. Starting the selected shell before membership exists is not acceptable
because it could create a child or network connection outside the session.

By default, descendants inherit the Job. AppTun polls the Job's active-process count for
session lifecycle and calls `IsProcessInJob` at connection time for authorization. It does
not cache a PID authorization decision, so a reused PID cannot inherit a terminated
session's routing.

One Job is used per launched terminal so different terminal windows can use different
servers without ambiguous routing.

## Driver and runtime routing

Per-PID native rules alone cannot provide strict coverage. A descendant can connect before
user mode observes its creation and installs a new PID rule. When the main session starts
with the terminal system item in its immutable snapshot, the driver therefore installs a
coarse outbound filter and keeps it for that complete Start/Stop cycle. The runtime makes
the final decision from process identity.

The connection decision order is:

1. Preserve mandatory AppTun and local-network bypasses.
2. Resolve the connection PID to an active terminal Job.
3. If it belongs to a terminal session, use that session's selected server.
4. Otherwise evaluate the immutable ordinary-rule snapshot.
5. If neither applies, pass the connection directly.

The coarse filter observes non-session connections but does not proxy them. Opening and
closing terminal Jobs changes only runtime session membership; it does not replace the
driver rules or mutate the immutable rule snapshot. The filter remains installed even when
the active snapshot currently has no open terminal Jobs and is removed with the normal
filtering session. TCP and UDP behavior must preserve the existing fail-closed policy for a
process that has positively joined a terminal session.

Process-tree membership is independent from environment variables. AppTun may set a
non-secret marker such as `APPTUN_TERMINAL_SESSION` for titles and diagnostics, but that
marker is never sufficient to authorize proxy routing.

## Lifecycle and failure behavior

- Closing the root shell does not end the session while background descendants remain in
  the Job.
- A confirmed zero active-process count ends the session and removes its runtime
  membership. It does not change the main driver lifecycle.
- Closing the AppTun window to the notification area leaves proxy sessions active.
- Overview displays the active proxy-terminal session count. Stop and Exit can close all
  active sessions after confirmation.
- Proxy failure blocks positively identified session traffic; it does not silently fall
  back to direct routing.
- Selecting **Stop** while proxy-terminal Jobs are active opens a confirmation dialog that
  reports their count and explains that their terminals and background descendants must be
  closed before filtering can stop.
- Cancelling that confirmation leaves the main filtering session and all terminal Jobs
  running. Confirming closes the terminal Jobs, waits until their processes have exited,
  and only then continues normal driver shutdown.
- Tray **Exit** and every other orderly shutdown path use the same active-terminal guard.
  AppTun never silently leaves a previously proxied terminal running with direct access.
- If terminal-process closure or driver cleanup cannot be confirmed, shutdown remains
  incomplete and the UI stays available for retry instead of silently continuing.

## Known scope boundaries

- A tab created separately in an existing Windows Terminal window is outside the Job.
- A process created through an external broker, service, scheduled task, or elevation flow
  may leave the process tree.
- WSL distribution traffic is not guaranteed to remain attributable to the Windows shell
  Job and is outside the initial support promise.
- Programs that require breakaway or incompatible Job limits may fail to launch when strict
  containment is enabled. CMD, Windows PowerShell, PowerShell 7, Go, Git, npm, package
  managers, build systems, and common compiler toolchains require compatibility testing.
- AppTun or driver failure cannot provide the same guarantee as an orderly fail-closed
  shutdown and must be documented separately from normal operation.

## Implementation references

- [Windows Job Objects](https://learn.microsoft.com/windows/win32/procthread/job-objects)
  describes default child-process membership, breakaway behavior, nested Jobs, and
  `IsProcessInJob`.
- [Windows Terminal command-line behavior](https://learn.microsoft.com/windows/terminal/command-line-arguments)
  documents new-window and existing-window targeting, which is why `wt.exe` is not used
  as the network-session identity.
- [NetFilter SDK `NF_RULE_EX`](https://www.netfiltersdk.com/help/nfsdk_sockfilter/ref_NF_RULE_EX.html)
  defines PID and process-name filter fields.
- [NetFilter SDK rule functions](https://www.netfiltersdk.com/help/nfsdk_wfp/ref_functions.html)
  document rule installation, ordering, and removal.

## Replacement and migration

Implementation removes the existing environment-only terminal launch path, including its
authenticated SOCKS relay ownership where that relay has no remaining consumer. Saved
ordinary rules are not converted into the system item, and existing user-created rules for
`cmd.exe` or PowerShell remain ordinary rules because AppTun cannot infer that users want
their semantics changed.

The new system item is introduced disabled by default. No existing installation starts
intercepting terminal process trees merely because it upgrades.

Configuration version 7 adds the terminal system item and migrates existing installations
with it disabled. Version 8 adds the opening method and gives version-7 installations the
system-default mode. Portable format 4 carries version-8 terminal settings while continuing
to accept version-6 exports without terminal settings and version-7 exports without an
opening method.

## Resolved product decisions

1. Overview selects the proxy server before each launch. Each Job retains that choice, so
   simultaneously open proxy terminals can use different servers.
2. Job containment is strict: AppTun does not grant child-process breakaway. A process that
   cannot run inside the Job is unsupported rather than silently becoming direct.
3. Users may explicitly choose Windows Terminal without making it the system default.
   AppTun opens a new Terminal window and uses an authenticated, assign-before-shell
   bootstrap as the Job root; Terminal itself is not the network-session identity.

## Acceptance criteria

- Enabling CMD exposes its Overview button; disabling the system item hides it.
- A configured terminal button remains disabled while the main filtering session is
  stopped and becomes enabled only when its system item belongs to the active snapshot.
- Opening a proxy terminal never starts an independent driver session.
- Editing terminal selections while running has no effect until the next Stop/Start cycle.
- A CMD opened by AppTun and a `go.exe` child created from it use the selected proxy.
- A CMD and `go.exe` opened independently at the same time remain direct unless an ordinary
  rule explicitly matches them.
- Closing the shell while a background descendant remains does not prematurely disable its
  proxy.
- Reused PIDs cannot inherit a terminated session's routing decision.
- System-default mode follows the Windows terminal setting and does not require
  Windows Terminal.
- Explicit Windows Terminal mode opens a new Terminal window without changing the system
  default, or stops with a clear message when `wt.exe` is unavailable.
- Tabs, panes, and windows manually created in Windows Terminal are not included, including
  content added after AppTun opens its proxy tab.
- Removing the old launcher leaves no environment-variable-only CMD or PowerShell proxy
  path in Overview.
- Stopping or exiting with active proxy-terminal Jobs requires confirmation, closes those
  process trees, and waits for confirmed exit before driver shutdown.
- TCP and supported UDP retain fail-closed behavior for confirmed session members.
