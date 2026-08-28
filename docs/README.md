# AppTun documentation center

This directory contains architecture and product behavior references. Project-wide working rules live in the [project agent guide](../AGENT.md), while installation prerequisites and common commands start in the [English project home](../README.md). The localized user guide is available in [Simplified Chinese](../README.zh-Hans.md). The project license is available in [LICENSE](../LICENSE).

## Document index

| Area | Document | Scope |
|---|---|---|
| Architecture | [Architecture](ARCHITECTURE.md) | Data path, native boundary, configuration and lifecycle decisions |
| User interface | [User interface](USER-INTERFACE.md) | WinUI shell, workflows, themes, localization, tray and MVVM boundaries |
| Network behavior | [Terminal process-tree proxy](TERMINAL-PROCESS-TREE-PROXY.md) | Opt-in system rule, Windows Terminal hosting, Job-based process identity, lifecycle and routing |
| Network behavior | [DNS provider catalog](DNS-PROVIDERS.md) | Built-in classic UDP/53 resolvers and protocol limits |
| Distribution | [Packaging](../packaging/README.md) | Green ZIP, installer payload and release layout |

The project has no external network API, database, migration directory, container configuration, public signing workflow, or updater. Do not create empty API, database, or operations documents until the corresponding implementation exists.

## Navigation and maintenance

- All repository-internal links use relative paths.
- Topic documents link back to this center and the [project agent guide](../AGENT.md).
- Directory guides link upward and back to the project guide.
- When files move, update inbound and outbound links in the same task.
- Verify claims against code and configuration; use the required “Verification pending” note format for facts that cannot be established.

## Related directory guides

- [Source layout](../src/README.md)
- [Core project](../src/AppTun.Core/README.md)
- [WinUI project](../src/AppTun.WinUI/README.md)
- [Scripts](../scripts/README.md)
