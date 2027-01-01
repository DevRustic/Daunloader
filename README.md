# Daunloader

Daunloader is an open-source download manager for Windows and Linux. Queue files, resume interrupted transfers when the server supports it, and unpack split archives. Your queue and settings stay on your computer. No Daunloader account is required.

**[Download for Windows and Linux](../../releases/latest)** · [All releases](../../releases) · [Changelog](CHANGELOG.md)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/downloads-dark.png">
  <img src="docs/images/downloads-light.png" alt="Daunloader showing progress, speed and time remaining for a three-part map archive alongside completed, paused and queued files.">
</picture>

## Get started

Choose the Windows x64 installer, Linux x64 AppImage or Debian/Ubuntu amd64 package from the [latest app release](../../releases/latest).

- **Download a file** by pasting a direct link into the search bar and pressing **Enter**. Check the destination and select **Download**.
- **Search by title** with any enabled download source. Press **Ctrl+K**, type a name, press **Enter** and choose **Search sources**. Game metadata is optional.
- **Group a split archive** with **Add links** (**Ctrl+L**). Paste one link per line and give the package a name. You can add a space and a SHA-256 checksum after each link. Select **Download**.
- **Track each part** by expanding the package in **Downloads** (**Ctrl+2**). Once all parts finish, open the package menu and choose **Extract to…**.

In **Settings → Downloads**, set a speed limit, schedule transfers or enable automatic extraction. Under **Privacy**, you can clear completed history and recent searches separately. Your files stay in place.

## Requirements

- **Windows:** Windows 10 or 11 x64. The embedded browser needs the WebView2 Runtime.
- **Linux:** Linux x64 with glibc 2.35 or newer, such as Ubuntu 22.04 or later or a compatible Debian release. The Debian package also needs `libseccomp2`; install `libsecret-tools` and unlock your keyring to keep plugin credentials across sessions. The AppImage may need FUSE or `--appimage-extract-and-run`.

Daunloader checks for updates at startup. On Windows, it asks before installing by default. **Settings → Updates** lets you enable automatic installation for the app alone or with installed plugins. On Linux, Daunloader verifies the package and opens its folder so you can install it.

## Published plugins

Plugins are optional. They can add game search and download sources. In **Plugins**, select **?** for setup help or a version to see what changed. Review site access and dependencies before installing. New permissions require your approval even with automatic updates enabled.

<!-- published-plugins:start -->
| Plugin | Version | Description |
| --- | --- | --- |
| FitGirl Repacks | 1.9.4 | Review available mirrors, archive parts and optional game files. |
| IGDB | 1.5.3 | Find games, release dates, ratings and cover art on IGDB, with links to PC stores. |
| Site Verification | 1.4.2 | Clears site verification pages automatically and shares the session with supported sources. |
| Steam | 1.0.0 | Look up games by title or Steam App ID, including games missing from other catalogs. |
| SteamRIP | 1.8.3 | Find game listings and compare available file hosts. |
| The Pirate Bay | 1.4.0 | Find torrent listings from the uploaders you choose. |
<!-- published-plugins:end -->

## Development

Build the Avalonia desktop app with the .NET 10 SDK on Windows or Linux. Linux workers require `libseccomp.so.2` (`libseccomp2` on Ubuntu). Install `libsecret-tools` and use an unlocked desktop keyring to save plugin credentials across Linux sessions.

```sh
dotnet restore Daunloader.slnx
dotnet build Daunloader.slnx -c Release --no-restore
dotnet test Daunloader.slnx -c Release --no-build
dotnet format Daunloader.slnx --verify-no-changes --no-restore
dotnet run --project src/Daunloader.Desktop
```

[Contributing](CONTRIBUTING.md) · [Security](SECURITY.md) · [Architecture](docs/architecture.md) · [Writing a plugin](docs/plugins.md) · [Local plugins](docs/local-plugins.md) · [Builds and releases](build/README.md)

Copyright © 2026 Rustic · [GPL-3.0-only](LICENSE) · [Notices](NOTICE.md)
