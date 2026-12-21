# Linux desktop checks

Run the [package checks](../README.md#linux-x64) with GTK 3 and libXtst installed (`libgtk-3-0` and `libxtst6` on Ubuntu 22.04). The test uses a fresh home, Xvfb and an unreachable session bus for each package. It loads the offline worker fixture and launches the extracted Debian app in dark mode and the AppImage in light mode. It opens the file picker from Downloads using the keyboard, cancels with Escape and sends a window manager close request with tray preferences enabled.

Linux uses normal minimize and close behavior. Tray icons, close-to-tray and taskbar progress are Windows features. The test checks that closing exits the app without an indicator host. It does not exercise a real window manager, Wayland, a running desktop portal or a tray extension.

For persistent plugin credentials, install `libsecret-tools` and unlock the desktop keyring. If the helper is missing or a lookup fails, the affected plugin uses memory for the rest of the session. A failed write is reported. Saved credentials cannot be removed while their keyring is inaccessible. Restore access and restart Daunloader before retrying.

`LinuxKeyringTests` uses a temporary helper with fixture values. Before release, use a disposable desktop profile and a test keyring to check save, restart and forget. Also check native file, folder and save dialogs on the target desktop. The automated checks do not cover those live services.
