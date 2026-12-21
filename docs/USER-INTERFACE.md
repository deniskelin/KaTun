# AppTun user interface

AppTun uses WinUI 3 with Windows App SDK in an unpackaged, self-contained x64
application.

## Shell

- `NavigationView` is ordered as Overview, Server, Rules, Connections, Logs, and Settings.
- The window uses the native title bar, Mica where supported, and a solid themed
  fallback elsewhere. Native caption text and button colors follow the current
  Light/Dark/System theme without replacing the draggable system title bar.
- System, Light, Dark, and High Contrast themes are applied through runtime
  `ThemeResource` lookup. High Contrast keeps the Windows system color behavior.
- Theme selection remains available while filtering is active and immediately previews the
  window, title bar, and resources. The preview is held in memory across page navigation;
  it writes no configuration until filtering stops and **Save settings** is chosen.
- English and Simplified Chinese `.resw` resources have matching keys and placeholders.
  The saved System/English/Simplified Chinese language mode is applied before XAML
  initialization; changing it requires an application restart.
- A per-user mutex allows one process. A later launch signals the primary process to
  restore and activate its existing window.
- A native notification-area icon can open the window, start or stop filtering, or exit.
  Closing while filtering is active or transitioning hides to the tray. Closing while
  Stopped or Faulted, or choosing tray Exit, awaits runtime and driver cleanup before
  the process closes. If cleanup fails, the window and tray remain available, a warning
  is shown, and the user can choose Exit again to retry cleanup.
- Normal window position and logical size are stored separately in
  `data/window-placement.json`, validated against the nearest current monitor work area,
  and scaled for the current DPI. The 720 x 540 DIP minimum is recalculated whenever
  the window changes monitor or `XamlRoot.RasterizationScale` changes, while small work
  areas are safely clamped. Minimized/maximized state is not restored.

## Visual hierarchy and contrast

AppTun keeps one semantic visual system across pages and dialogs. Text uses
`PrimaryTextBrush`, `SecondaryTextBrush`, `TertiaryTextBrush`, or
`DisabledTextBrush`; page XAML does not weaken those brushes with an additional
container `Opacity`. Primary values, secondary metadata, and status text are
applied through shared styles in `Styles/Controls.xaml`.

Surfaces use `PageBackgroundBrush`, `ContentBackgroundBrush`,
`CardBackgroundBrush`, and `ElevatedCardBackgroundBrush`. The dark Content and
Card surfaces are deliberately more stable over Mica than the page background,
so small text retains a predictable composited contrast while the shell keeps
its Fluent translucency.

Status colors are semantic rather than page-specific:

- Running and Enabled use the shared Success pill, icon, and text styles.
- Stopped and Disabled use the shared Neutral styles.
- Starting, Stopping, and Testing use the shared Progress style.
- Warning and Error use their corresponding foreground/background pairs.

Button colors are also semantic and intentionally selective:

- Accent marks add, save, confirm, and the Overview session action.
- Success marks **Enable selected**, Warning marks **Disable selected**, and Error marks
  rule/server deletion, log clearing, and matcher removal.
- Edit, test, refresh, import/export, copy, select, back, discard, and terminal-launch
  actions keep the standard neutral WinUI button appearance.

Semantic buttons share normal, pointer-over, pressed, system-focus, and disabled states.
Their text, icons, and confirmation dialogs remain the primary meaning, so color is never
the only cue. Disabled states continue to resolve through WinUI's native button resources.

The shared pill styles keep the existing corner radius and compact Fluent
appearance. Icons accompany status text, so color is never the only cue.
Native controls keep their WinUI disabled-state behavior; AppTun does not add another
disabled opacity on top.

High Contrast combinations are intentionally not reduced to fixed RGB ratios:
they resolve to `SystemColorWindowTextColor`, `SystemColorHighlightColor`,
`SystemColorHighlightTextColor`, `SystemColorGrayTextColor`, and related Windows
system resources at runtime.

## Workflows

- Overview shows runtime state and session uptime alongside one focus-stable session
  Accent button that changes between **Start**, **Stop**, and **Retry**; transitional
  states keep that same button disabled and show progress. Informational and success
  feedback closes automatically after about 2.75 seconds (or immediately when the
  requested terminal state arrives), while warnings and errors remain until dismissed or
  replaced. A two-column monitoring grid (stacked in narrower windows) pairs current and
  cumulative download/upload throughput with a rolling 60-second dual-series line chart
  beside the rule card, which shows the enabled rule count and rule chips while stopped
  and the exact rule subset owned by the active session while running (up to eight chips
  plus a remaining-count indicator, without displaying server names). Below that, a
  full-width active connections card reports active TCP connection and matched UDP session
  counts alongside compact single-line rows of active proxied targets (resolved hostnames
  with `Host:Port` / `IP:Port`, process name, matched rule, and duration). The **Proxy
  terminals** card appears at the bottom only when the built-in terminal system rule is
  enabled and exposes only its selected CMD, Windows PowerShell, or PowerShell 7 buttons.
  Buttons remain disabled until the main filtering session is running and a server is
  selected. Each launch freezes that server choice for one Job process tree. Launches
  prefer a new Windows Terminal window when available and automatically fall back to the
  Windows default terminal when Windows Terminal is unavailable or fails to initialize,
  and the card reports the active hosting mode and number of active terminal sessions. Only the
  AppTun-created tab and its process tree are proxied; tabs, panes, and windows created
  manually in Terminal remain outside the proxy session.
  Stop with active sessions asks for confirmation, then closes every process in those Jobs
  before stopping filtering; cancel leaves both filtering and terminals running.
- Server uses a two-column master-detail layout when space permits. On narrow pages it
  shows the server list first, then opens a full-width editor from mouse/touch item
  activation, Enter, or **Add server**. Re-activating the already selected item also
  opens it. **Back to servers** restores the existing list and selection and requires
  unsaved changes to be saved or discarded first. Proxy-test terminal results are
  brought smoothly into the editor viewport after layout without taking keyboard focus;
  stale tests cannot scroll after a server switch or page deactivation.
- Rules begins with the permanent **Proxy terminals** system item. Its compact row always
  shows the icon, title, system-rule badge, ellipsized summary, and master switch; the full
  summary is also its tooltip. The switch is the only control and is off by default. The item
  cannot be deleted, edited as a matcher, selected for bulk actions, or reordered. Its summary
  makes clear that only AppTun-launched shell Jobs and their descendants are proxied;
  unrelated terminals are unaffected, and edits made while running apply immediately. Rules then opens the complete shared Add/Edit editor directly from one **Add rule** button.
  A new rule starts with an empty matcher collection. The editor groups General settings,
  including the per-rule **Proxy helper processes** switch, a unified OR matcher list, and a
  current-process preview; it becomes a single column in narrower windows. The empty-rule
  message remains horizontally centered with its icon
  and wrapped hint. The list exposes persistent multi-select checkboxes, Select all/Clear
  selection, separate enabled and health status, and contextual bulk actions whose
  labels explicitly target the selected rules. Enabled and disabled rules use dedicated
  theme-aware pills, icons, text, borders, and a leading status bar, so color is not the
  only cue. The page has no top-level status InfoBar: successful changes refresh the list
  directly and failures use dialogs. Selection is restored by rule ID across unrelated
  activation/server refreshes, and **Edit** is enabled only for exactly one selected rule
  while AppTun is Stopped or Faulted. Its tooltip and accessibility help explain that
  AppTun must be stopped before editing.
  Existing rules are copied into an isolated edit draft before any asynchronous work.
  Recoverable legacy defects are normalized only in that draft: empty or duplicate
  matcher IDs receive replacements, missing files and directories remain editable with
  an availability message, invalid regular expressions show an inline error without
  starting that matcher scan, and a removed server leaves the server field unselected
  until the user chooses a replacement. Canceling never mutates the saved rule.
  Current-process previews are best-effort rather than a prerequisite for editing.
  Refreshes are versioned and cancellable, inaccessible processes are counted and
  skipped, and closing the dialog prevents late scan results from updating controls.
- Settings edits UDP, DNS, appearance, timeout, the manual server-test host and port,
  sign-in startup rule scope, and the bounded automatic-start retry count, and imports
  or exports portable configuration.
  Language selection is persisted immediately and reports that restart is required.
  Theme differs from the immutable network/rule snapshot only as a presentation preview:
  it can change while filtering runs, remains pending in the view model, and is persisted
  only by **Save settings** after the configuration becomes editable again.
  Protocol-specific rows and Custom DNS
  collapse when inactive. Proxy testing is independent from filtering startup: it uses
  the visible unsaved server draft and the saved Settings test target without persisting
  the draft. Export uses the visible settings snapshot without silently saving it and
  warns that portable credentials are readable. Import reconciles machine-local startup
  rule references and reports when the selection needs attention.
- Logs presents the shared runtime log with copy and clear actions. Stable local
  timestamps retain date and seconds, message text uses remaining width, and new entries
  auto-scroll only while the user is already at the bottom. UI, startup, configuration,
  and runtime entries are also mirrored to the rotating `logs/app.log` file.
- Connections presents structured per-process connection history with search and outcome
  filters (active, closed, failed, blocked, direct fallback), traffic totals, duration,
  rule/server columns, and a clear action. The same records are written asynchronously to
  `logs/connections.jsonl`.
- Rules can be edited, enabled, or disabled while filtering runs. The rule editor exposes
  a per-matcher enabled checkbox and a **Direct fallback on proxy failure** toggle.
- Settings exposes a **Use the TLS SNI host name when connecting through the proxy**
  toggle under connection settings; it takes effect on the next Start.

The process starts as the current user. Driver activation requests an on-demand elevated
restart only when required. Dialogs use `ContentDialog` with the window `XamlRoot`, and
file operations use `Microsoft.Windows.Storage.Pickers` parented by the current
`AppWindow.Id`. Rule-editor construction, opening, preview, closing, save, and disposal
stages are written to `logs/app.log` with the rule ID and full exception details when a
stage fails; credentials and matcher contents are not logged.
The elevated sign-in task intentionally points to the portable directory. AppTun verifies
both its executable and working directory when reporting task status; moving the portable
directory requires repairing the task from Settings.

## Architecture

Pages bind to view models and contain only view lifecycle, selection plumbing, and
viewport behavior such as focus-neutral bring-into-view.
Runtime and persistence operations are exposed by shared Core services. UI access to
thread-affine state is marshalled through `IUiDispatcher`; long-running scans and runtime
operations remain asynchronous and cancellable. Rule command availability and
`RuleService`, `ServerService`, and Settings save share the editable runtime policy;
the runtime safety boundary is not bypassed by UI command state. `AsyncRelayCommand` serializes each command invocation,
reports delegate failures through an injected error boundary, and restores command state
on success, cancellation, and failure.

Return to the [documentation center](README.md), [WinUI project guide](../src/AppTun.WinUI/README.md),
or [project agent guide](../AGENT.md).
