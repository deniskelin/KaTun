<p align="center">
  <img src="src/AppTun.WinUI/Assets/AppTunLogo.png" alt="AppTun logo" width="180">
</p>

<p align="center">
  <a href="README.md">简体中文</a> · English
</p>

# AppTun

AppTun is a Windows application proxy tool. It lets you choose which applications use
a SOCKS5 or HTTP proxy without changing the proxy settings for the whole system.

## ✨ Features

- Route selected applications through a proxy without affecting other programs.
- Match executable files, folders, or regular expressions.
- Configure multiple proxy servers and select a different server for each rule.
- Use SOCKS5 for TCP and UDP, or HTTP CONNECT for TCP.
- Choose a custom DNS server or a common public DNS provider.
- Choose between a portable ZIP and an installer.
- Use Simplified Chinese or English with light, dark, or system themes.
- Keep AppTun in the system tray and optionally start filtering after Windows sign-in.
- Never silently switch to a direct connection when the proxy fails.
- Keep system footprints explicit, traceable, and fully documented for removal.

## 🖼️ Screenshots

### Overview

![AppTun overview page](docs/images/apptun-overview.png)

### Server configuration

![AppTun server configuration page](docs/images/apptun-servers.png)

### Add a rule

![AppTun add-rule dialog](docs/images/apptun-add-rule.png)

## 📦 Download and install

Download the latest version from the GitHub Releases page:

- **Portable edition**: download `AppTun-version-portable.zip`, extract the complete
  folder, and run `AppTun.exe`. Do not run it directly from inside the ZIP archive.
- **Installer edition**: download `AppTun-version-setup.exe` and follow the setup wizard.

The portable edition keeps its configuration and logs beside the application, making it
easy to move or carry on a USB drive. The installed edition stores configuration and logs
under `%LOCALAPPDATA%\AppTun`, so upgrades do not overwrite your settings.

## 🚀 How to use

1. Open **Servers** and add a SOCKS5 or HTTP CONNECT proxy server.
2. Optionally select **Test Proxy** to confirm that the server can connect.
3. Open **Rules** and add the application or folder that should use the proxy.
4. Select a proxy server for the rule and enable the rule.
5. Return to the home page and select **Start filtering**.
6. Allow the Windows permission prompt. Administrator access is used only when required,
   such as when filtering starts.

After filtering starts, applications matched by an enabled rule use the selected proxy.
Other applications keep their normal network connection.

Closing the AppTun window while filtering is active hides it in the system tray. To exit
completely, stop filtering first or select Exit from the tray menu.

## ⚠️ Important notes

- AppTun supports Windows 10/11 x64 only.
- HTTP CONNECT does not support UDP. Use SOCKS5 when an application requires UDP.
- Exported `.apptun` files may contain readable proxy passwords. Store them securely.
- If you move the portable folder, sign-in startup may need to be enabled again in Settings.

## 🧹 System footprint and complete removal

AppTun does not use the registry `Run` key or the Startup folder for sign-in startup. It
also does not change the system proxy, system routes, gateway, or adapter DNS. Its
possible system footprints are:

| Footprint | When created | Location and removal |
|---|---|---|
| Portable program, configuration, and logs | Portable edition | All remain beside `AppTun.exe`; exit and delete the complete directory |
| Installed program | Installed edition | `%LOCALAPPDATA%\Programs\AppTun`; uninstall through Windows Installed apps |
| Installed configuration and logs | Installed edition | `%LOCALAPPDATA%\AppTun`; delete manually after uninstall if settings should not be retained |
| Sign-in startup task | Enabled in Settings | `AppTun Startup ...` in Task Scheduler Library; disable sign-in startup in Settings to remove it |
| Temporary driver service | While filtering | Named `app_tun_nf`; automatically removed after a normal Stop or application exit |
| Shortcuts and uninstall entry | Installed edition | Created by Setup and removed by a normal uninstall |

Each Windows user has at most one sign-in startup task with a stable name, so repeatedly
enabling it does not accumulate new entries. The task stores the absolute path to
`AppTun.exe`, so moving the portable directory leaves the existing task pointed at the
old location. Start AppTun from the new directory, disable sign-in startup, and enable it
again to remove the old task and register the new path under the same task name.

To remove AppTun completely:

1. Stop filtering so the temporary driver service can be removed normally.
2. Disable sign-in startup in Settings to delete the scheduled task.
3. Exit AppTun completely from the notification-area menu.
4. Delete the complete portable directory, or uninstall the installed edition and
   optionally delete retained configuration and logs under `%LOCALAPPDATA%\AppTun`.

If the program was already deleted, open Windows **Task Scheduler**, select **Task
Scheduler Library**, and manually delete `AppTun Startup ...`. Deleting
`data/startup.json` resets only the startup rule scope and retry count; it does not remove
the Windows scheduled task.

## 🤖 AI assistance

This project was created with AI assistance and reviewed, integrated, and released by
the project maintainer.

## 📄 License

AppTun-owned source code, documentation, and assets are available under the
[MIT License](LICENSE).

Third-party components used by the project remain subject to their respective licenses.
