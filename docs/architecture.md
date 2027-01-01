# Architecture

| Project | Responsibility |
| --- | --- |
| Core | Portable models and policy |
| Desktop | Avalonia views, view models and app lifetime |
| Infrastructure | Storage, transfers and platform services |
| PluginContracts | Versioned interfaces shared with plugins |
| PluginHost | Isolated worker for one provider or shared service |

The host owns consent, the queue and local state. Keep provider logic behind typed contracts. Use SQLite for job state and JSON for preferences. Keep writable data separate from installed binaries.

Search queries enabled metadata providers in parallel. The host combines matches by store and ID in priority order. Opening a result or choosing **Search sources** sends the title to download sources. A manual title for a Steam App ID is saved with its recent search and removed with it.

Catalog plugins supply pages of public titles and IDs. After configuration the host refreshes a separate SQLite cache for each catalog, then requests changes daily. A failed sync leaves previous pages searchable and retries after an hour. The host advances the sync timestamp only after the last page.

Each plugin runs in its own Windows AppContainer or a Linux process with a seccomp filter. Catalog plugins require signed receipts. Developer mode accepts a separately approved snapshot of a ZIP or build folder. The app sends verified assemblies over private pipes and handles network requests for declared domains. A worker can see its own configured secrets. Review plugins before signing them.

SQLite stores resume links protected with Windows DPAPI or authenticated encryption using a separate owner-only key on Linux. Anyone with the Linux profile and key can recover those links. Completed transfers keep their checksum and drop the link.

HTTP transfers share a persistent queue. Resume only with a matching validator and range response. Preserve partial files on interruption.

History cleanup requires every file in a package to be complete. Search history keeps successful game queries until cleared. Diagnostic logs rotate by size and discard events older than seven days. Closing the Windows app releases its embedded views and clears their profiles. Startup retries cleanup after a crash.

Keep the transfer outcome separate from the current file condition. A completed transfer stays in history when its file changes, goes missing or is cleaned up after extraction. Refresh compares size and modification time. Explicit verification reads the entire file and checks its saved SHA-256 digest.

## Archive handling

Group local filenames within one package and directory. Sort numbered parts, reject gaps and duplicates, and check stream signatures and volume markers. Each part needs a recorded SHA-256. Never discover additional files by scanning a directory or inferring relationships from URLs.

Read `.zip.001` and `.7z.001` as byte splits. Give the RAR decoder separate `.part01.rar` volumes or a `.rar` and its `.r00` companions. ZIP uses .NET with SharpCompress for protected entries. SharpCompress also reads RAR and 7z. TAR uses the .NET reader after optional gzip, bzip2 or XZ decompression.

All formats share a staging directory per set, path checks, a 10,000-entry limit and a 32 GiB output limit per archive. Manual extraction can use more space. Check available bytes at the destination before decoding and during writes, keeping 1 GiB free. Publish by renaming into a new folder. Clean up originals only after success and a fresh hash check.

Checkpoint a retry message before starting. On a normal failure or cancellation, remove staging and keep the source. A crash may leave a hidden staging directory. Never trust or delete leftover directories on startup. Retry starts from the original archive. Passwords stay out of the database, backups and logs.
