# Try a local plugin

The verified catalog is the default. To run a third-party ZIP or your own build, open **Plugins → Developer mode → Enable**. Local plugins run privileged code in a worker. Daunloader cannot verify the publisher of an unsigned package. Only approve code you trust.

1. Select **Import ZIP** for a package or **Add folder** for a compiled build. The host reads the manifest and checks the managed assemblies before running anything.
2. Review the ID, version, unverified publisher, site access, permissions, services and SHA-256 fingerprint. Install required services first. Developer mode also shows shared services in the verified catalog.
3. Choose **Trust and run** to save that exact copy and enable it. **Esc** cancels. Use **Configure** or **Set up** for plugin settings.
4. After a rebuild, select **Reload** to compare the files with the approved copy and review the replacement, even at the same version. If you moved the source, import it again. Cancelling or failing validation leaves the previous copy in place.

Developer mode and enabled copies survive restart. Startup uses the approved snapshot in your profile, even if the original files changed or disappeared. Catalog updates skip local plugins. **Turn off** stops local workers and disables every local plugin. After turning the mode back on, enable each copy you want to use. **Remove** deletes the approved copy and its local settings and credentials. It leaves the original ZIP or build folder untouched.

## Try the offline example

From the repository root, run `dotnet build plugins/examples/Demo -c Release`. Choose **Add folder** and select `plugins/examples/Demo/bin/Release/net10.0`. After approval, open **Configure** to select a platform. The example uses placeholder links.

## Prepare a build or ZIP

Follow the [plugin guide](plugins.md) for API 5 or later. Use an ID distinct from installed plugins and the verified catalog. Put `manifest.json`, the entry DLL and all declared managed DLLs at the root. A folder may contain other build output, which the host ignores. A ZIP must contain only the declared files and manifest, with no directories. Keep both the ZIP and the uncompressed package within 16 MiB and the file count at 32 or fewer. The host supplies the contracts assembly.

For development, copy the manifest to your build output with `<None Update="manifest.json" CopyToOutputDirectory="PreserveNewest" />` in an MSBuild item group. If another plugin needs your service, import the service first and disable its consumers before removing it.
