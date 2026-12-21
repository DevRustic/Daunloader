"""Copy license and notice files from the exact NuGet packages in this release."""

import json
from pathlib import Path
import shutil
import sys


manifest, packages, output = map(Path, sys.argv[1:])
for dependency, metadata in json.loads(manifest.read_text())["libraries"].items():
    if metadata["type"] not in ("runtimepack", "package"):
        continue
    name, version = dependency.removeprefix("runtimepack.").split("/")
    package = packages / name.lower() / version
    for file in package.glob("*"):
        if file.name.lower() in {"license", "license.txt", "license.md", "notice.txt", "third-party-notices.txt"}:
            shutil.copyfile(file, output / f"{name}.{file.name}")

for name in ("LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT"):
    if not (output / f"Microsoft.NETCore.App.Runtime.linux-x64.{name}").is_file():
        sys.exit(f"Missing .NET runtime {name}")
