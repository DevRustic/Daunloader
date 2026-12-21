# Building Daunloader

Use the .NET 10 SDK and fresh output directories. Run commands from the repository root. The desktop project sets the version. Add a matching `## X.Y.Z` section to [CHANGELOG.md](../CHANGELOG.md) for each release. The app shows the published history, and the build uses that section for the signed update and draft.

## Windows x64

Run `./build/windows/Build.ps1` in PowerShell 7. The per-user Inno Setup installer bundles the .NET runtime and a separate PluginHost. Embedded views require the WebView2 runtime.

## Linux x64

On Ubuntu 22.04, install the .NET SDK, curl, OpenSSL, dpkg, Python 3, squashfs-tools, desktop-file-utils and librsvg2-bin. For the isolated desktop and worker checks, install Xvfb, xauth, x11-utils, libxtst6, libgtk-3-0 and the runtime libraries listed in [CI](../.github/workflows/ci.yml). The build verifies a pinned AppImage runtime. Set `APPIMAGE_RUNTIME` to an offline copy if needed.

```sh
version=$(dotnet msbuild src/Daunloader.Desktop/Daunloader.Desktop.csproj -getProperty:Version)
bash build/linux/Build.sh --version "$version" --output "artifacts/linux-$version"
bash build/linux/Test.sh "artifacts/linux-$version" "$version"
```

Use the AppImage or Debian package. The Linux updater verifies the matching package and opens its folder for installation. Test desktop integration on clean machines before publishing. See [Linux desktop checks](linux/README.md) for test coverage and manual checks.

## Release drafts

1. Configure `DAUNLOADER_UPDATE_PUBLIC_KEY` as a repository variable (base64 SPKI) and `DAUNLOADER_UPDATE_PRIVATE_KEY` as an Actions secret (base64 PKCS#8). Keep the dedicated ECDSA P-256 key separate from review keys. Give build scripts the repository URL and public key together, or omit both for offline builds.
2. A push to main runs both platforms’ checks. If the version is taken, CI increments the patch and uses the matching changelog section or **Unreleased** notes. Sign Windows binaries before calculating checksums when Authenticode is available.
3. Check the `app-vX.Y.Z` draft against the intended commit. Expect three packages, three signed manifests, three signatures and a checksum list. The Windows manifest stays `app.json`. Each Linux manifest identifies its package format. Rehearse installation, upgrades and profile retention before publishing.
4. Plugin changes produce a separate `plugins-vX.Y.Z` draft. Verify the catalog, signature and each ZIP. Publish a compatible app first. Keep the app as the latest release. The published plugin list workflow verifies the newest stable catalog and updates the README.

Drafts require manual publication. The app ignores drafts and prereleases. The anonymous GitHub updater needs a publicly readable repository.
