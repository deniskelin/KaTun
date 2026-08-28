# AppTun.WinUI

`AppTun.WinUI` is the unpackaged WinUI 3 desktop application and composition root. It targets `net8.0-windows10.0.19041.0`, runs as `win-x64`, uses Windows App SDK `2.2.0`, and references [AppTun.Core](../AppTun.Core/README.md).

## Responsibilities and internal modules

| Path | Responsibility |
|---|---|
| `App.xaml(.cs)` | Applies the saved language before resource initialization, handles elevated helper commands, enforces one instance and launches the window |
| `AppServices.cs` | Detects green/installed paths and creates all Core, startup and logging services |
| `MainWindow.xaml(.cs)` | Navigation shell, theme/title bar, tray behavior, automatic start and awaited shutdown |
| `Pages/` | Page lifecycle, selection and viewport plumbing |
| `ViewModels/` | UI state, commands and orchestration against service contracts |
| `Dialogs/` | Rule editing and validation UI |
| `Services/` | Dialogs, clipboard, pickers, privilege restart, task scheduler, startup preferences, single instance, tray, localization and Windows terminal Job ownership |
| `Infrastructure/` | UI dispatcher abstraction |
| `Controls/`, `Converters/` | Small reusable presentation helpers |
| `Styles/`, `Themes/` | Shared control styles and semantic theme resources |
| `Strings/en/`, `Strings/zh-Hans/` | Localized `.resw` resource sets |
| `Assets/` | Maintained icons and application artwork |

Pages should not acquire driver or persistence dependencies directly. View models use interfaces provided by `AppServices`; UI-thread updates flow through `IUiDispatcher`.
Page empty states keep their icon, title, and supporting hint visually centered even
when wrapped supporting text determines the container width.
The Rules **Proxy terminals** card keeps its title, system-rule badge, ellipsized principle,
master switch, and neutral Settings drop-down on one row. Its anchored flyout keeps shell
choices and the opening method available without a modal transition, saves each selection
immediately, and remains openable but read-only while filtering runs. Terminal updates use
the shared storage lock and a view-model save gate so rapid actions do not overwrite settings.

The shared application-rule editor also exposes the per-rule **Proxy helper processes** switch
in the General section. It is off by default, is persisted with the rule, and controls whether
descendant processes inherit that rule's proxy; the terminal system rule remains separate.

The theme selector remains active while filtering runs. Its event updates the window,
title bar, and theme resources immediately, but the view model retains the selection only
as an in-memory preview until filtering stops and **Save settings** succeeds. Page
navigation preserves a pending preview; process restart without saving reloads the disk value.

Shared semantic button styles reserve Accent for primary/add/save actions, Success and
Warning for enabling or disabling selected rules, and Error for destructive actions.
Neutral navigation, test, refresh, import/export, copy, selection, and terminal-launch
buttons retain the standard WinUI appearance. High Contrast variants use Windows system
colors, system focus visuals, and native disabled resources.

## Startup and shutdown flow

1. `App` reads the initial configuration and applies the saved language override.
2. Elevated `--configure-startup` helper invocations update the per-user scheduled task and exit.
3. The primary process acquires the per-user mutex; later processes signal it to reveal the existing window.
4. `AppServices` starts monitoring and logging, then `MainWindow` composes pages and the notification-area icon.
5. `--autostart` hides the window and starts the saved rule scope with bounded retries.
6. Closing while filtering is active or transitioning hides to the tray. Stop or tray Exit
   with active proxy-terminal Jobs first reports their count. Cancel keeps the Jobs and
   filtering running; confirmation terminates each process tree and waits for zero active
   processes before runtime cleanup. Closing while `Stopped` or `Faulted`, or choosing
   tray Exit, otherwise stops any remaining work and awaits cleanup. Services and pages
   are disposed only after cleanup succeeds; a failure keeps the UI available for another
   Exit attempt.

Language changes are saved immediately but take effect after restart. English and Simplified Chinese must expose identical resource keys and format placeholders.

## Configuration and platform dependencies

The UI reads and writes `data/config.json`, `data/startup.json`, and
`data/window-placement.json` through services. The program root comes from the real
`AppTun.exe` process path, not the .NET single-file extraction directory. A
`portable.flag` beside `AppTun.exe` places these files and `logs/app.log` under the
executable directory; otherwise their root is `%LOCALAPPDATA%\AppTun`. The main config
includes the manual server-test target shown in Settings and the terminal system-rule
selection; filtering startup does not run the server test. The optional
`APPTUN_NETFILTER_DIR` override is consumed by `AppServices` when
it constructs the Core SDK adapter.

The elevated sign-in task targets the current executable and verifies its working
directory. Moving a green edition therefore reports **Needs repair** until the user
re-enables startup from Settings; an installer upgrade keeps the path stable.

`WindowsTerminalProcessTreeService` gives every launch a dedicated kill-on-close Job. In
system-default mode it creates the selected shell suspended, assigns it, and resumes it. In
explicit Windows Terminal mode it opens a new Terminal window with a Windows PowerShell
bootstrap that authenticates over a current-user-only named pipe, waits for Job assignment,
and only then starts the selected shell. `wt.exe` and Terminal's broker remain outside the
Job, so manually created tabs, panes, and windows do not become proxy sessions. Connection
PID routing uses `IsProcessInJob`, and active-process counts retain background descendants
after the shell exits.

The project depends on Windows App SDK, Task Scheduler COM, Win32 notification-area/window
and process/Job APIs, Windows credential protection through Core, and Windows App SDK file
pickers. It has no packaged-AppX deployment.

## Build and run

```powershell
dotnet build .\src\AppTun.WinUI\AppTun.WinUI.csproj -c Release
dotnet run --project .\src\AppTun.WinUI\AppTun.WinUI.csproj -c Release
```

Supported product packages are created through `scripts/publish-release.ps1`; direct
contents of `bin/` are development output and are not a release layout.

## Common changes and risks

- Add visible strings through both `.resw` files and use `x:Uid` or `Loc.GetString`; avoid hard-coded XAML feedback.
- Keep localized placeholder sets identical and remember that language switching requires restart.
- Use shared brushes/styles; direct color or opacity changes can break Light, Dark and High Contrast behavior.
- Keep long-running commands asynchronous, serialized where necessary, cancellable, and routed through the error boundary.
- Changes to close, tray, startup or elevation paths can strand the driver or terminate before cleanup; verify every exit route.
- Terminal changes must preserve assign-before-resume, connection-time Job membership,
  strict containment, immutable Start/Stop snapshots, and close-before-driver-stop order.
- Keep resource and icon content declarations synchronized with the project file.

Return to the [source guide](../README.md), [user-interface guide](../../docs/USER-INTERFACE.md), or [project agent guide](../../AGENT.md).
