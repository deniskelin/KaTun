AppTun maintains these x64 runtime files in this directory:

  nfapi.dll
  app_tun_nf.sys

Release packaging copies both files into the portable archive and installer payload and
fails if either is missing.

Local maintainers may supply equivalent authorized files manually or set
APPTUN_NETFILTER_DIR. AppTun fails its startup health check if either file is absent.
Confirm redistribution rights before publishing the resulting package.
