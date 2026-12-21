#!/usr/bin/env bash
# Verify trusted local build outputs without installing either package.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
output=$(realpath "${1:?Pass the Linux output directory and version}")
version=${2:?Pass the app version}
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || exit 1
deb="$output/daunloader_${version}_amd64.deb"
image="$output/Daunloader-$version-x86_64.AppImage"
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT

[[ $(dpkg-deb -f "$deb" Package) == daunloader ]]
[[ $(dpkg-deb -f "$deb" Architecture) == amd64 ]]
[[ $(dpkg-deb -f "$deb" Version) == "$version" ]]
[[ $(dpkg-deb -f "$deb" Maintainer) == 'Rustic <'*'@users.noreply.github.com>' ]]
[[ $(dpkg-deb -f "$deb" Depends) == *libseccomp2* ]]
dpkg-deb -x "$deb" "$work/deb"
(cd "$work" && "$image" --appimage-extract > /dev/null)
appdir="$work/squashfs-root"
[[ -x $appdir/AppRun && -s $appdir/.DirIcon && ! -e $appdir/DEBIAN ]]
[[ -s $appdir/usr/share/doc/daunloader/Microsoft.NETCore.App.Runtime.linux-x64.THIRD-PARTY-NOTICES.TXT ]]
for notice in NOTICE.md copyright Apache-2.0.txt; do
  [[ -s $appdir/usr/share/doc/daunloader/$notice ]]
done
desktop-file-validate "$appdir/daunloader.desktop"
diff -qr --no-dereference "$work/deb/usr" "$appdir/usr"
python3 "$root/build/linux/CheckPublish.py" "$appdir/usr/lib/daunloader" "$version" '' ''

dotnet build "$root/tests/WorkflowFixture" -c Release -o "$work/fixture"
# Isolate profiles and desktop session. Route HTTP checks to a closed loopback port.
for package in deb squashfs-root; do
  home="$work/$package-home"
  mkdir -m700 "$home"
  worker="$work/$package/usr/lib/daunloader/PluginHost/Daunloader.PluginHost"
  launch=("$work/$package/usr/bin/daunloader")
  if [[ $package == squashfs-root ]]; then launch=("$image" --appimage-extract-and-run); fi
  echo "Testing $package"
  env -i PATH="$PATH" LD_LIBRARY_PATH="${LD_LIBRARY_PATH:-}" LANG=C.UTF-8 HOME="$home" XDG_RUNTIME_DIR="$home" \
    TMPDIR="$home" DBUS_SESSION_BUS_ADDRESS="unix:path=$home/bus" GSETTINGS_BACKEND=memory DOTNET_EnableDiagnostics=0 \
    HTTP_PROXY=http://127.0.0.1:1 HTTPS_PROXY=http://127.0.0.1:1 \
    xvfb-run -a python3 "$root/build/linux/Smoke.py" "$worker" "$work/fixture/WorkflowFixture.dll" "${launch[@]}"
done
