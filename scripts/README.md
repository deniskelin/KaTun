# Scripts

The `scripts/` directory contains the PowerShell release entry point.

## Release packaging

Build release packages with a semantic version:

```powershell
.\scripts\publish-release.ps1 -Version 0.2.0
```

The script requires Inno Setup 6 only for the installer. `-RequireInstaller` makes its
absence an error. Release input and output structure are documented in the
[packaging guide](../packaging/README.md). It writes generated files only below
`artifacts/` and must not print credentials.

Return to the [project agent guide](../AGENT.md) or [packaging guide](../packaging/README.md).
