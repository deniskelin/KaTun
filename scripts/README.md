# Scripts

The `scripts/` directory contains the PowerShell release entry point.

## Release packaging

Build release packages with a semantic version:

```powershell
.\scripts\publish-release.ps1 -Version 0.2.0
```

The script produces the portable ZIP. Release input and output structure are documented in
the [packaging guide](../packaging/README.md). It writes generated files only below
`artifacts/` and must not print credentials.

Return to the [project agent guide](../AGENT.md) or [packaging guide](../packaging/README.md).
