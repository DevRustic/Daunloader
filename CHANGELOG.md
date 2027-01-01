# Daunloader changes

## Unreleased

## 1.1.1

Local review builds now keep their own settings, queue, plugins and credentials. The first launch starts with a clean review profile. Your existing files and production profile stay in place.

- See why a plugin failed verification and choose Repair installation to restore it from the signed catalog. Other plugins can still install and update.
- Track how many titles Steam has indexed, see the last successful sync and choose Refresh now to check for changes.
- Steam catalog refreshes remove delisted titles and keep searches current while syncing.
- Plugin setup windows, menus, text fields and control states follow the selected theme.

## 1.1.0

Search by title even without a metadata plugin. Enter a game name, press Enter and choose Search sources. A slow catalog or a missing game no longer blocks that choice.

The optional Steam plugin adds local title and App ID lookup. Save your Steam Web API key in Plugins to start the first sync. Daunloader checks for changes daily.

Set metadata priority in Settings. Games with the same store ID share a result. If a Steam App ID has no match, you can enter a title yourself. Removing that recent search also forgets the title.

## 1.0.0

Daunloader is now available for Windows x64 and Linux x64. Choose the Windows installer, an AppImage or a Debian/Ubuntu package.

This first public release brings the privacy controls, local plugin tools, plugin isolation, signed plugin catalog, update checks and archive support introduced across 0.25 to 0.28. The initial catalog offers IGDB, The Pirate Bay, Site Verification, FitGirl Repacks and SteamRIP.

On Linux, Daunloader tells you when a plugin credential can only be kept for this session. You can still use the plugin if your desktop keyring is unavailable.

The Windows and Linux packages include updated credits and license notices.

## 0.27.0

Daunloader now ships for Windows x64 and Linux x64. Choose the Windows installer, an AppImage or a Debian package.

This update also includes the privacy controls and local plugin tools introduced in 0.25 and 0.26. Select the version in Settings to see what changed.

## 0.26.0

Import a plugin ZIP or reload a local build folder in developer mode. Review each package before enabling it. The signed catalog remains the default.

## 0.25.0

Clear completed history, recent searches, logs and browser data separately in Settings. Downloads in progress and saved files stay in place. Browse older searches six at a time. Logs expire after seven days, and the embedded browser clears its data on exit.

Large queues recover in a single transaction after an interruption.

## 0.24.3

Delete multipart downloads and remove history entries faster. Daunloader checks up to three files at a time and saves queue changes in batches. Expandable sections now use your theme colors when you hover, press or focus the header.
