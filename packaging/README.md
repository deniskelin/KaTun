# Distribution packaging

This directory defines the two supported Windows x64 product forms.

## Output layout

```text
artifacts/release/
├── AppTun-<version>-portable.zip
└── AppTun-<version>-setup.exe
```

The portable archive contains `portable.flag`, so AppTun stores `data/` and `logs/` beside the executable. The installer deliberately omits that marker and installs program files below `%LOCALAPPDATA%\Programs\AppTun`; mutable state is stored separately below `%LOCALAPPDATA%\AppTun`.

The installer always creates an AppTun shortcut in the current user's Start menu and
offers a selected-by-default task to create a desktop shortcut. Windows 10/11 taskbar
pinning remains a user action from the Start menu or the running application's taskbar
icon; Setup does not use unsupported taskbar-pin automation.

Both products contain the same application and native runtime payload:

```text
AppTun.exe
Assets/AppTun.ico
vendor/netfilter/x64/
├── README.txt
├── nfapi.dll
└── app_tun_nf.sys
```

PDB files, build caches, local configuration and logs are excluded by the release script's explicit allowlist.
At runtime both products resolve this payload relative to the installed or extracted
`AppTun.exe`, never relative to the temporary .NET single-file extraction directory.

## Build

Prepare the required native files under `vendor/netfilter/x64`, then run:

```powershell
.\scripts\publish-release.ps1 -Version 0.2.0
```

The script always produces the portable ZIP. It also builds the installer when Inno Setup 6 is available. Pass `-RequireInstaller` to fail when the compiler is unavailable. The GitHub Release workflow pins Inno Setup 6.7.1 and installs its matching Simplified Chinese language file from the official Inno Setup source repository before compilation.

GitHub Actions verifies the two repository native files against fixed SHA-256 hashes before invoking this script.

Return to the [root user guide](../README.md), [scripts guide](../scripts/README.md), or [project guide](../AGENT.md).
