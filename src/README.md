# Source layout

The `src/` directory contains the two production projects. It excludes native SDK binaries and generated output.

## Responsibilities and boundaries

| Project | Responsibility | Boundary |
|---|---|---|
| [AppTun.Core](AppTun.Core/README.md) | Configuration, rules, runtime, networking, driver abstraction, logging and monitoring | Must remain independent of WinUI |
| [AppTun.WinUI](AppTun.WinUI/README.md) | Application composition, WinUI pages/view models, localization and Windows shell integration | May depend on Core and Windows App SDK |

The dependency direction is one-way:

```mermaid
flowchart LR
    WinUI["AppTun.WinUI"] --> Core["AppTun.Core"]
    Core --> DotNet[".NET Windows APIs"]
    WinUI --> WASDK["Windows App SDK"]
```

## Inputs, outputs and flow

`AppTun.WinUI` detects the distribution mode and composes Core services. `portable.flag` keeps state beside the executable; otherwise mutable state is placed below `%LOCALAPPDATA%\AppTun`. User actions call Core service contracts; runtime state and monitoring snapshots return through observable view models. Core reaches the native driver only through `INetFilterAdapter`.

Build outputs under `bin/` and `obj/` are generated and not maintained. Ordinary WinUI build output contains framework files for local execution. The supported release script instead creates an allowlisted single-file payload and conditionally includes the native driver files from `vendor/netfilter/x64`.

## Build

Build both projects through the solution:

```powershell
dotnet build AppTun.slnx -c Release
```

## Common changes and risks

- A Core public contract change can affect WinUI and native integration.
- A configuration model change requires migration, strict validation, transfer compatibility, and architecture documentation.
- A WinUI-visible string change requires matching `en` and `zh-Hans` resources.
- Moving files between projects can change target framework, platform access, internal visibility, and deployment content.

Return to the [root project guide](../AGENT.md) or [root user guide](../README.md).
