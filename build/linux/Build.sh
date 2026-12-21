#!/usr/bin/env bash
# Publish once and package the same self-contained desktop and worker for both formats.
set -euo pipefail
umask 022

fail() { echo "$*" >&2; exit 1; }
root=$(cd "$(dirname "$0")/../.." && pwd)
project="$root/src/Daunloader.Desktop"
version='' output='' repository='' key=''
while (( $# )); do
  [[ -n ${2:-} ]] || fail "Missing value for $1"
  case "$1" in
    --version) version=$2 ;;
    --output) output=$2 ;;
    --repository) repository=$2 ;;
    --public-key) key=$2 ;;
    *) fail "Unknown option $1" ;;
  esac
  shift 2
done

[[ $(uname -sm) == 'Linux x86_64' ]] || fail 'Build the Linux packages on Linux x64.'
if [[ -z $version ]]; then
  version=$(dotnet msbuild "$project/Daunloader.Desktop.csproj" -getProperty:Version)
fi
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || fail 'Expected a three-part app version.'
output=${output:-"$root/artifacts/linux-$version"}
[[ ! -e $output && ! -L $output ]] || fail "Choose a new output directory. Already exists: $output"

work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
if [[ -n $repository || -n $key ]]; then
  [[ $repository =~ ^https://github\.com/[A-Za-z0-9-]+/[A-Za-z0-9_.-]+$ &&
     ! $repository =~ /\.{1,2}$ && -n $key ]] || fail 'Supply a GitHub repository URL and release verification key together.'
  # Require canonical base64 SPKI. Reject trailing data and keys for other curves.
  printf '%s' "$key" | base64 -d > "$work/public.der"
  public=(openssl pkey -pubin -inform DER -in "$work/public.der")
  if [[ $("${public[@]}" -outform DER | base64 -w0) != "$key" ]] ||
      ! "${public[@]}" -pubcheck -text -noout | grep -Fx 'ASN1 OID: prime256v1' > /dev/null; then
    fail 'Expected a base64 ECDSA P-256 verification key.'
  fi
fi

# Use a versioned, statically linked AppImage runtime. Also verify offline copies.
runtime="$work/runtime-x86_64"
if [[ -n ${APPIMAGE_RUNTIME:-} ]]; then
  cp -- "$APPIMAGE_RUNTIME" "$runtime"
else
  curl -fsSL --retry 3 --proto '=https' -o "$runtime" \
    https://github.com/AppImage/type2-runtime/releases/download/20251108/runtime-x86_64
fi
echo "2fca8b443c92510f1483a883f60061ad09b46b978b2631c807cd873a47ec260d  $runtime" | sha256sum --check

tree="$work/AppDir"
app="$tree/usr/lib/daunloader"
worker="$app/PluginHost"
dotnet publish "$project" -c Release -r linux-x64 --self-contained true -o "$app" \
  "-p:DesktopVersion=$version" "-p:GitHubUrl=$repository" "-p:UpdatePublicKey=$key" -p:TestChannelKey=
# The project reference also copies redundant worker launch files to the app root.
rm -f -- "$app"/Daunloader.PluginHost* "$app"/Avalonia.Win32*.dll
python3 "$root/build/linux/CheckPublish.py" "$app" "$version" "$repository" "$key"
find "$app" -type f -exec chmod 0644 {} +
find "$app" -name createdump -type f -exec chmod 0755 {} +
chmod 0755 "$app/Daunloader" "$worker/Daunloader.PluginHost"

share="$tree/usr/share"
icon=usr/share/icons/hicolor/256x256/apps/daunloader.png
install -d "$tree/usr/bin" "$(dirname "$tree/$icon")"
ln -s ../lib/daunloader/Daunloader "$tree/usr/bin/daunloader"
install -Dm644 "$root/LICENSE" "$share/doc/daunloader/copyright"
install -Dm644 "$root/NOTICE.md" "$share/doc/daunloader/NOTICE.md"
install -Dm644 "$root/build/Apache-2.0.txt" "$share/doc/daunloader/Apache-2.0.txt"
packages=$(dotnet msbuild "$project/Daunloader.Desktop.csproj" -getProperty:NuGetPackageRoot)
python3 "$root/build/linux/CollectNotices.py" "$app/Daunloader.deps.json" "$packages" "$share/doc/daunloader"
install -Dm644 "$root/build/linux/daunloader.desktop" "$share/applications/daunloader.desktop"
desktop-file-validate "$share/applications/daunloader.desktop"
rsvg-convert -w 256 -h 256 "$project/Assets/Daunloader.svg" -o "$tree/$icon"

deb="daunloader_${version}_amd64.deb"
mkdir "$tree/DEBIAN"
cat > "$tree/DEBIAN/control" <<EOF
Package: daunloader
Version: $version
Section: net
Priority: optional
Architecture: amd64
Maintainer: Rustic <18624826+DevRustic@users.noreply.github.com>
Installed-Size: $(du -sk "$tree/usr" | cut -f1)
Depends: ca-certificates, tzdata, libc6 (>= 2.35), libgcc-s1, libstdc++6, libgssapi-krb5-2, zlib1g,
 libssl3 | libssl3t64, libicu70 | libicu72 | libicu74 | libicu76 | libicu78,
 libseccomp2, libfontconfig1, libice6, libsm6, libx11-6, libxcursor1, libxext6, libxfixes3, libxi6, libxrandr2, libxrender1
Recommends: xdg-utils, fonts-dejavu-core, libsecret-tools
Description: Desktop download manager
 Queue files, resume interrupted downloads and unpack split archives.
EOF
dpkg-deb --root-owner-group -Zxz -z4 --build "$tree" "$work/$deb"

image="Daunloader-$version-x86_64.AppImage"
mv "$tree/DEBIAN" "$work/"
ln -s usr/bin/daunloader "$tree/AppRun"
ln -s usr/share/applications/daunloader.desktop "$tree/daunloader.desktop"
ln -s "$icon" "$tree/daunloader.png"
ln -s daunloader.png "$tree/.DirIcon"
mksquashfs "$tree" "$work/app.squashfs" -noappend -all-root -no-xattrs -no-progress -comp zstd -b 1M
cat "$runtime" "$work/app.squashfs" > "$work/$image"
chmod 0755 "$work/$image"
mkdir -p -- "$(dirname -- "$output")"
mkdir -- "$output"
mv -- "$work/$image" "$work/$deb" "$output/"
sha256sum -- "$output/$image" "$output/$deb"
