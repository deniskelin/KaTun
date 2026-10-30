# Distribution packaging

AppTun ships as a single portable Windows x64 ZIP.

## Output layout

```text
artifacts/release/
└── AppTun-<version>-portable.zip
```

Extract the archive to a normal writable directory. Configuration, logs, and startup
preferences are created in `data/` and `logs/` beside `AppTun.exe`, so the directory can be
moved or copied as a unit.

The payload is:

```text
AppTun.exe
Assets/AppTun.ico
README.txt
vendor/netfilter/x64/
├── README.txt
├── nfapi.dll
└── app_tun_nf.sys
```

PDB files, build caches, local configuration, and logs are excluded by the release script's
explicit allowlist. At runtime AppTun resolves this payload relative to the real `AppTun.exe`
path, never relative to the temporary .NET single-file extraction directory.

## Build

Prepare the required native files under `vendor/netfilter/x64`, then run:

```powershell
.\scripts\publish-release.ps1 -Version 0.2.0
```

The GitHub Release workflow runs the same script, writes `SHA256SUMS.txt`, and publishes the
ZIP and checksums for version tags.

Return to the [root user guide](../README.md), [scripts guide](../scripts/README.md), or [project guide](../AGENT.md).
