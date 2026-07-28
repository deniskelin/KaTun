AppTun maintains these x64 runtime files in this directory:

  nfapi.dll
  app_tun_nf.sys

For reproducible GitHub Releases, the workflow verifies both files against the SHA-256
hashes documented in the repository root README.md before packaging.

Local maintainers may supply equivalent authorized files manually or set
APPTUN_NETFILTER_DIR. AppTun fails its startup health check if either file is absent.
Confirm redistribution rights before publishing the resulting package.
