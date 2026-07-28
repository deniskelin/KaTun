AppTun portable edition
=======================

1. Extract the entire archive to a normal writable directory.
2. Keep portable.flag beside AppTun.exe. It tells AppTun to store configuration and
   logs in the extracted directory.
3. Start AppTun.exe. Windows requests administrator permission only when filtering
   needs to start or when sign-in startup is configured.
4. Move or back up the whole directory to carry the local configuration with it.

Do not run directly from inside the ZIP archive. Do not remove or rename the files
under vendor\netfilter\x64.

The release is unsigned unless its GitHub Release notes explicitly state otherwise.
Windows may therefore show a SmartScreen warning.
